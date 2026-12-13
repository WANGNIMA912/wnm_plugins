using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 一次烘培的全过程。
    ///
    /// 两种数据来源共用一个混音器：
    ///  - TimelineKeyframes（①，离线解算）：直接读 objectEnabled / timeScale 关键帧，
    ///    把 active 区间解算成真实秒，全程不播放、不改场景、不动 Time.timeScale。
    ///  - TimelineCapture（②，两段式）：真播一遍，采集段每帧记录相机与 active 状态/位置，
    ///    合成段再离线把 PCM 与逐帧增益混出来。不隐藏物品、不抓 DSP。
    ///
    /// 两条路共用 SpatialMixer（方位 / FOV / pan / 环绕 / 距离），所以「起点一帧」与
    /// 「逐帧序列」的规则不会分叉。Timeline 不可用时，②退化成 ManualMode（手动播放采样）。
    /// </summary>
    internal sealed partial class BakeSession
    {
        public BakeState State { get; private set; }
        public string Status { get; private set; }
        public string LastError { get; private set; }
        public float Progress { get; private set; }
        public string OutputPath { get; private set; }
        public int TargetCount { get; private set; }
        public int ControlledCount { get; private set; }
        public int SkippedNoClip { get; private set; }
        public int InstanceCount { get; private set; }
        public double TotalSeconds { get; private set; }
        public bool ManualMode { get; private set; }
        public bool ClockClamped { get; private set; }

        readonly List<BakeTarget> _targets = new List<BakeTarget>();
        readonly List<BakeInstance> _instances = new List<BakeInstance>();
        readonly ClipBank _bank = new ClipBank();

        BakeRequest _request;
        TimelineClock _clock;
        float _rangeStart;
        float _rangeEnd;
        float _duration;

        // 采集（真播采样）专用状态；TimelineKeyframes 不碰这些字段。
        readonly Dictionary<int, bool> _lastActive = new Dictionary<int, bool>();
        readonly Dictionary<int, BakeInstance> _current = new Dictionary<int, BakeInstance>();
        double _bakeStartDsp;
        float _lastPlaybackTime;
        float _savedTimeScale = 1f;
        float _savedPlaybackTime;
        bool _savedIsPlaying;
        bool _playbackSaved;
        float _savedListenerVolume = 1f;
        bool _sceneTouched;
        bool _timeScaleSaved;
        bool _muteApplied;
        bool _cancelRequested;
        bool _rendering;

        public bool IsRunning
        {
            get
            {
                return State == BakeState.Preparing
                    || State == BakeState.Recording
                    || State == BakeState.Rendering
                    || State == BakeState.Finalizing;
            }
        }

        // ---------------------------------------------------------------
        // 入口
        // ---------------------------------------------------------------

        public bool Start(BakeRequest request, out IEnumerator routine, out string error)
        {
            routine = null;
            error = null;

            if (IsRunning)
            {
                error = "A bake is already running.";
                return false;
            }

            State = BakeState.Preparing;
            Status = null;
            LastError = null;
            Progress = 0f;
            InstanceCount = 0;
            TotalSeconds = 0.0;
            TargetCount = 0;
            ControlledCount = 0;
            SkippedNoClip = 0;
            ClockClamped = false;
            ManualMode = false;
            _cancelRequested = false;
            _rendering = false;
            _muteApplied = false;
            _sceneTouched = false;
            _timeScaleSaved = false;

            _targets.Clear();
            _instances.Clear();
            _lastActive.Clear();
            _current.Clear();
            ResetCaptureState();

            _request = request.Clone();
            OutputPath = string.IsNullOrEmpty(_request.OutputPath) ? BuildOutputPath() : _request.OutputPath;
            _request.OutputPath = OutputPath;

            try
            {
                TimelineBridge.Probe();

                if (_request.Source == BakeSource.TimelineKeyframes && !TimelineBridge.Available)
                {
                    return Fail("Timeline is not available (" + (TimelineBridge.UnavailableReason ?? "unknown") +
                                "). Switch the source to Timeline capture or use a scene with Timeline installed.", out error);
                }

                ManualMode = !TimelineBridge.Available && _request.Source == BakeSource.TimelineCapture;

                // --- 区间 ---
                if (!ResolveRange(out error))
                {
                    return Fail(error, out error);
                }

                // 游戏音量全流程**只采一次**。DefaultMute 与 Capture/SilenceDuringCapture 共用这一次
                // 保存的值来恢复；任何静音路径都不得再采第二次（否则存到 0，游戏永久静音）。
                _savedListenerVolume = AudioListener.volume;

                if (_request.MuteGame)
                {
                    AudioListener.volume = 0f;
                    _muteApplied = true;
                }

                // --- 收集 ---
                int controlled;
                int skipped;
                string scanError;
                bool includeUncontrolled = _request.IncludeUncontrolled
                    || _request.Source == BakeSource.TimelineCapture;
                List<BakeTarget> targets = SceneScanner.Collect(includeUncontrolled, out controlled, out skipped, out scanError);
                if (targets == null)
                {
                    return Fail(scanError, out error);
                }

                _targets.AddRange(targets);
                TargetCount = _targets.Count;
                ControlledCount = controlled;
                SkippedNoClip = skipped;

                if (TargetCount == 0)
                {
                    return Fail("No sound items with a Studio.Sound.SEComponent were found in the scene.", out error);
                }

                // --- 时间轴 → 真实时间 ---
                _clock = BuildClock(out error);
                if (_clock == null)
                {
                    return Fail(error, out error);
                }

                ClockClamped = _clock.Clamped;
                _estimatedSeconds = _clock.DurationBetween(_rangeStart, _rangeEnd);
                if (_estimatedSeconds < 0.001)
                {
                    return Fail("The selected range has zero real duration (timeScale is 0).", out error);
                }

                _rangeBaseRealTime = _clock.RealTimeAt(_rangeStart);
                TotalSeconds = _estimatedSeconds;

                if (_request.Source == BakeSource.TimelineKeyframes)
                {
                    if (!SolveInstances(out error))
                    {
                        return Fail(error, out error);
                    }

                    State = BakeState.Preparing;
                    routine = Run();
                    return true;
                }

                // TimelineCapture：只做准备，采集由 Tick() 每帧推进（插件 LateUpdate 驱动）。
                if (!PrepareCapture(out error))
                {
                    return Fail(error, out error);
                }

                return true;
            }
            catch (Exception e)
            {
                return Fail("Bake could not start: " + e.Message, out error);
            }
        }

        /// <summary>
        /// 失败路径。除了记错误，还必须把现场还回去：只暂停「本会话真正接管过的」时间轴，
        /// 播放头 / timeScale / 音量各自独立恢复（一步抛异常不影响后面），最后释放缓冲。
        /// Preload 半途失败会残留在 ClipBank 里的已解码样本，也在这里一起清掉。
        /// </summary>
        bool Fail(string message, out string error)
        {
            error = message;
            LastError = message;
            Status = message;
            State = BakeState.Failed;

            if (_captureStarted && !ManualMode && TimelineBridge.Available)
            {
                try
                {
                    TimelineBridge.Pause();
                }
                catch (Exception)
                {
                    // 暂停失败不该掩盖真正的错误。
                }
            }

            RestoreTimeScale();
            RestorePlayhead();
            EndSilence();
            RestoreScene();
            ReleaseBuffers();
            return false;
        }

        bool ResolveRange(out string error)
        {
            error = null;

            if (TimelineBridge.Available)
            {
                _duration = TimelineBridge.GetDuration();
                if (_duration <= 0f)
                {
                    error = "Timeline duration is 0, there is nothing to bake.";
                    return false;
                }

                _rangeStart = Mathf.Clamp(_request.StartTime, 0f, _duration);
                _rangeEnd = Mathf.Clamp(_request.EndTime, 0f, _duration);
            }
            else
            {
                _rangeStart = Mathf.Max(0f, _request.StartTime);
                _rangeEnd = Mathf.Max(_rangeStart, _request.EndTime);
                _duration = _rangeEnd;
            }

            if (_rangeEnd - _rangeStart < 0.001f)
            {
                error = "The end time must be greater than the start time.";
                return false;
            }

            return true;
        }

        TimelineClock BuildClock(out string error)
        {
            error = null;

            // 没有 timeScale 轨道时播放速度就是全局 Time.timeScale（Timeline 的 Speed 框写它）。
            float globalScale = Time.timeScale;

            if (!TimelineBridge.Available)
            {
                bool clamped;
                TimelineClock manual = TimelineClock.CreateConstant(_rangeEnd - _rangeStart, 1f, out clamped);
                return manual;
            }

            List<ScaleKey> scaleKeys = TimelineBridge.ReadTimeScaleTrack();
            return TimelineClock.Create(_duration, scaleKeys, globalScale);
        }

        // ---------------------------------------------------------------
        // A1：关键帧解算
        // ---------------------------------------------------------------

        bool SolveInstances(out string error)
        {
            error = null;

            double baseTime = _rangeBaseRealTime;
            int outChannels = _request.ChannelCount;

            // ① 的 3D = 「区间起点那一帧」：相机取当时的渲染相机，规则与 ② 完全相同。
            CameraState camera = CaptureCameraState();

            for (int i = 0; i < _targets.Count; i++)
            {
                BakeTarget target = _targets[i];

                if (!target.Controlled && !_request.IncludeUncontrolled)
                {
                    continue;
                }

                List<Vector2> spans = SolveSpans(target, _rangeStart, _rangeEnd);
                for (int s = 0; s < spans.Count; s++)
                {
                    double start = _clock.RealTimeAt(spans[s].x) - baseTime;
                    double end = _clock.RealTimeAt(spans[s].y) - baseTime;

                    if (start < 0.0)
                    {
                        start = 0.0;
                    }

                    if (!target.IsLoop)
                    {
                        double clipEnd = start + target.Clip.length;
                        if (clipEnd < end)
                        {
                            end = clipEnd;
                        }
                    }

                    if (end - start <= 0.0001)
                    {
                        continue;
                    }

                    BakeInstance instance = new BakeInstance();
                    instance.Target = target;
                    instance.Clip = target.Clip;
                    instance.Loop = target.IsLoop;
                    instance.StartSec = start;
                    instance.EndSec = end;
                    instance.DicKey = target.DicKey;
                    instance.Spatial = BuildSpatialSource(target, target.Position);
                    instance.Amplitude = instance.Spatial.Volume * SpatialMixer.AttenuationFactor(
                        instance.Spatial,
                        camera.Valid ? Vector3.Distance(camera.Position, target.Position) : 0f,
                        _request.Attenuation);
                    instance.Gains = new float[outChannels];
                    SpatialMixer.Evaluate(camera, target.Position, instance.Spatial, _request, instance.Gains);
                    _instances.Add(instance);

                    SoundTimelineBakerPlugin.VerboseLog(string.Format(
                        "solved '{0}' key={1}: {2:0.###}s..{3:0.###}s loop={4} amp={5:0.###}",
                        target.Name, target.DicKey, start, end, instance.Loop, instance.Amplitude));
                }
            }

            // 只为真正产生实例的 clip 解码：大场景里绝大多数目标在选定区间内根本没响过。
            List<AudioClip> clips = new List<AudioClip>(_instances.Count);
            for (int i = 0; i < _instances.Count; i++)
            {
                clips.Add(_instances[i].Clip);
            }

            string bankError;
            if (!_bank.Preload(clips, _request.MaxCacheBytes, out bankError))
            {
                error = bankError;
                return false;
            }

            InstanceCount = _instances.Count;
            return true;
        }

        /// <summary>
        /// 复刻 Timeline.Interpolate 的取帧语义：
        /// 用 t 之前最后一个关键帧的值；t 早于第一个关键帧时用第一个关键帧的值。
        /// </summary>
        static bool StateAt(BakeTarget target, float time)
        {
            List<BoolKey> keys = target.Keys;
            if (keys == null || keys.Count == 0)
            {
                return target.InitialVisible;
            }

            bool value = keys[0].Value;
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i].Time > time)
                {
                    break;
                }

                value = keys[i].Value;
            }

            return value;
        }

        static List<Vector2> SolveSpans(BakeTarget target, float start, float end)
        {
            List<Vector2> spans = new List<Vector2>();
            bool state = StateAt(target, start);
            float spanStart = start;
            List<BoolKey> keys = target.Keys;

            if (keys != null)
            {
                for (int i = 0; i < keys.Count; i++)
                {
                    float time = keys[i].Time;
                    if (time <= start || time >= end)
                    {
                        continue;
                    }

                    bool value = keys[i].Value;
                    if (value == state)
                    {
                        continue;
                    }

                    if (state)
                    {
                        spans.Add(new Vector2(spanStart, time));
                    }
                    else
                    {
                        spanStart = time;
                    }

                    state = value;
                }
            }

            if (state)
            {
                spans.Add(new Vector2(spanStart, end));
            }

            return spans;
        }

        // ---------------------------------------------------------------
        // 采集段的每帧推进
        // ---------------------------------------------------------------

        /// <summary>
        /// 插件在 LateUpdate 里调用（每帧一次）。返回非 null 表示该启动混音协程了。
        ///
        /// ★ 硬约束（施工文档 §7.4）：State 变成 Finalizing 之后，插件的 LateUpdate
        /// 门（State != Recording 就 return）再也不会调到这里，所以 **必须在同一次调用里
        /// return Run()**，否则混音永远不会启动、UI 卡死在 Finalizing。
        /// </summary>
        public IEnumerator Tick()
        {
            if (State != BakeState.Recording)
            {
                return null;
            }

            try
            {
                if (_request.Source == BakeSource.TimelineCapture)
                {
                    TickCapture();
                }

                // 只有采集模式会走 Tick；TimelineKeyframes 在 Start() 里直接启动 Run()。
                // 这里不能提前 return：下面的 Finalizing 分支是唯一的收尾入口。
            }
            catch (Exception e)
            {
                LastError = "Capture failed: " + e.Message;
                Status = LastError;
                State = BakeState.Failed;
                Abort();
                return null;
            }

            if (State == BakeState.Finalizing)
            {
                return Run();
            }

            return null;
        }

        // ---------------------------------------------------------------
        // 场景恢复
        // ---------------------------------------------------------------

        /// <summary>
        /// 只负责「场景物品可见性 / SEComponent.enabled」的恢复。
        /// timeScale 已经移进 RestoreTimeScale()（施工文档 §11.2 / F11），避免两处重复写入。
        /// 采集模式从不修改可见性，所以 _sceneTouched 保持 false，这里直接返回。
        /// </summary>
        void RestoreScene()
        {
            if (!_sceneTouched)
            {
                return;
            }

            _sceneTouched = false;

            for (int i = 0; i < _targets.Count; i++)
            {
                BakeTarget target = _targets[i];
                if (target.Oci == null || target.Oci.treeNodeObject == null)
                {
                    continue;
                }

                try
                {
                    // 只在真的变了的时候写回：TreeNodeObject.visible 的 setter 会连带
                    // 重启粒子并重新启用 SEComponent，值没变就不该碰它。
                    if (target.Oci.treeNodeObject.visible != target.InitialVisible)
                    {
                        target.Oci.treeNodeObject.visible = target.InitialVisible;
                    }

                    // 父节点隐藏子节点时 SetVisibleChild 只回调 onVisible、不改子节点的 visible，
                    // 所以嵌套物品的 enabled 可能和 visible 不同步，这里单独对齐一次。
                    if (target.Se != null && target.Se.enabled != target.InitialEnabled)
                    {
                        target.Se.enabled = target.InitialEnabled;
                    }
                }
                catch (Exception e)
                {
                    // 物品可能在烘培期间被删掉了；但如果 setter 真抛异常导致物品留在隐藏状态，
                    // 至少要留下线索，否则用户只会看到场景莫名其妙空了。
                    SoundTimelineBakerPlugin.VerboseLog(
                        "could not restore '" + target.Name + "': " + e.Message);
                }
            }
        }

        // ---------------------------------------------------------------
        // 混音
        // ---------------------------------------------------------------

        /// <summary>导出文件名一律用导出时刻的时间戳，目录由用户设置。</summary>
        public static string BuildOutputPath(string directory)
        {
            if (string.IsNullOrEmpty(directory))
            {
                directory = Path.Combine(Paths.PluginPath, "KKS_SoundTimelineBaker", "Output");
            }

            return Path.Combine(directory, "KKS_Sound_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".wav");
        }

        string BuildOutputPath()
        {
            return BuildOutputPath(_request.OutputDirectory);
        }

        public void RequestStop()
        {
            _cancelRequested = true;
        }

        /// <summary>
        /// 中止（取消 / 切场景 / 插件卸载 / Tick 内异常）。恢复顺序按 §11.2 一次定死：
        /// Pause → RestoreTimeScale → RestorePlayhead → EndSilence → 释放缓冲。
        /// 每一步各自 try：一步抛异常不能跳过后面（旧 Abort 的单个 try 就是这个坑）。
        /// </summary>
        public void Abort()
        {
            _cancelRequested = true;

            // 只暂停本会话接管过的时间轴，避免把用户正在播的时间轴停掉。
            if (_captureStarted && !ManualMode && TimelineBridge.Available)
            {
                try
                {
                    TimelineBridge.Pause();
                }
                catch (Exception)
                {
                    // 暂停失败不该掩盖真正的错误。
                }
            }

            RestoreTimeScale();
            RestorePlayhead();
            EndSilence();
            RestoreScene();
            ReleaseBuffers();

            if (State != BakeState.Done && State != BakeState.Failed)
            {
                State = BakeState.Cancelled;
                Status = "Cancelled";
            }
        }

        void DiscardOutput()
        {
            try
            {
                if (!string.IsNullOrEmpty(OutputPath) && System.IO.File.Exists(OutputPath))
                {
                    System.IO.File.Delete(OutputPath);
                }
            }
            catch (Exception e)
            {
                if (SoundTimelineBakerPlugin.Log != null)
                {
                    SoundTimelineBakerPlugin.Log.LogWarning("Could not delete the partial output: " + e.Message);
                }
            }
        }

        IEnumerator Run()
        {
            if (_rendering)
            {
                yield break;
            }

            _rendering = true;

            if (_bank.Count == 0)
            {
                List<AudioClip> clips = new List<AudioClip>(_instances.Count);
                for (int i = 0; i < _instances.Count; i++)
                {
                    clips.Add(_instances[i].Clip);
                }

                string bankError;
                if (!_bank.Preload(clips, _request.MaxCacheBytes, out bankError))
                {
                    LastError = bankError;
                    Status = bankError;
                    State = BakeState.Failed;
                    EndSilence();

                    // Preload 半途失败会残留已解码的样本；采集轨迹也一起放掉。
                    ReleaseBuffers();
                    yield break;
                }
            }

            State = BakeState.Rendering;
            Status = "Mixing " + _instances.Count + " instance(s)";

            // 先让 UI 刷新一帧，避免进度条卡在 0 看着像没反应。
            yield return null;

            bool completed = false;
            string failure = null;

            yield return BakeMixer.WriteWav(
                _request,
                _instances,
                TotalSeconds,
                _bank,
                () => _cancelRequested,
                (value, _) => { Progress = value; },
                path => { completed = true; },
                message => { failure = message; });

            // 成功路径的释放点在 WriteWav 之后（§8.5）。_track 的所有权在混音完成前
            // 不得释放：BakeInstance.Track 是共享引用，提前清掉会「导出成功但完全没有 3D」。
            EndSilence();
            ReleaseBuffers();

            if (failure != null)
            {
                DiscardOutput();
                LastError = failure;
                Status = failure;
                State = BakeState.Failed;
                yield break;
            }

            if (!completed || _cancelRequested)
            {
                // 头里写的是 dataSize = 0，留着只会变成不可播的垃圾文件。
                DiscardOutput();
                Status = "Cancelled";
                State = BakeState.Cancelled;
                yield break;
            }

            Progress = 1f;
            State = BakeState.Done;
            Status = "Wrote " + OutputPath;
        }
    }
}