using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 采集段（TimelineCapture）的实现：真播一遍，每帧只记录**状态**，不产生任何音频。
    ///
    /// 采集段产物：
    ///  - CaptureTrack：相机帧序列（位置/朝向/FOV/aspect）+ 每个目标的声源位置样本；
    ///  - List&lt;BakeInstance&gt;：每个「false → true」边沿一条，时间都是「相对输出起点」的真实秒。
    ///
    /// 合成段（BakeMixer + SpatialMixer）再把 PCM 与逐帧增益混出来，所以导出与
    /// AudioListener.volume / spatialBlend / 系统输出采样率 / AudioSource 生命周期全部无关。
    ///
    /// 顺序与硬约束全部照施工文档 §7.2 / §7.3 / §7.6 / §11.2。
    /// </summary>
    internal sealed partial class BakeSession
    {
        readonly CaptureTrack _track = new CaptureTrack();

        /// <summary>区间起点时就已经 enabled 的目标（§7.7 情况 A）：一律不建实例。</summary>
        readonly HashSet<int> _startedBeforeRange = new HashSet<int>();

        /// <summary>本会话是否真的接管过时间轴（决定 RestorePlayhead / Pause 要不要执行）。</summary>
        bool _captureStarted;

        /// <summary>区间真实时长（进度、超时兜底、ManualMode 结束条件）。输出长度是另一个字段。</summary>
        double _estimatedSeconds;

        /// <summary>_clock.RealTimeAt(_rangeStart)，把时间轴秒换算成「相对输出起点」的真实秒用。</summary>
        double _rangeBaseRealTime;

        /// <summary>抽帧（Capture/SampleHz &gt; 0）时下一条相机帧的时间。</summary>
        double _nextCameraSampleAt;

        /// <summary>采集期每 5 秒一条 VerboseLog。</summary>
        double _nextCaptureLogAt;

        /// <summary>已记录过的「关键帧与实测边沿偏差过大」警告条数（只打前几条）。</summary>
        int _edgeWarnings;

        /// <summary>采集结束时的相机帧数（ReleaseBuffers 会清空 _track，统计要留一份）。</summary>
        int _captureFrames;

        /// <summary>采集帧数（相机帧）。采集期间实时读轨迹，混音/收尾后读快照。</summary>
        public int CaptureFrameCount
        {
            get { return _track.FrameCount > 0 ? _track.FrameCount : _captureFrames; }
        }

        /// <summary>区间真实时长的估算值（进度与超时用，不是输出长度）。</summary>
        public double EstimatedSeconds
        {
            get { return _estimatedSeconds; }
        }

        /// <summary>Start() 里调用：把上一轮的采集状态全部清干净（S5：连烘两次不能沿用旧播放头）。</summary>
        void ResetCaptureState()
        {
            _track.Clear();
            _startedBeforeRange.Clear();
            _captureStarted = false;
            _estimatedSeconds = 0.0;
            _rangeBaseRealTime = 0.0;
            _nextCameraSampleAt = 0.0;
            _nextCaptureLogAt = 0.0;
            _edgeWarnings = 0;
            _captureFrames = 0;
        }

        // ---------------------------------------------------------------
        // 准备（施工文档 §7.2，顺序不可调换）
        // ---------------------------------------------------------------

        bool PrepareCapture(out string error)
        {
            error = null;

            // 0. 清空采集轨迹（相机帧 + 位置样本）。
            _track.Clear();

            // 1. 重置采集状态。
            _lastPlaybackTime = 0f;
            _savedPlaybackTime = TimelineBridge.Available ? TimelineBridge.GetPlaybackTime() : 0f;
            _savedIsPlaying = TimelineBridge.Available && TimelineBridge.GetIsPlaying();
            _playbackSaved = !ManualMode;
            _bakeStartDsp = 0.0;
            _nextCameraSampleAt = 0.0;
            _nextCaptureLogAt = 0.0;
            _current.Clear();
            _startedBeforeRange.Clear();
            _captureStarted = false;
            _edgeWarnings = 0;

            // 2. 静音。必须在任何 Seek / Stop 之前：Seek 会重应用 objectEnabled 插值，
            //    触发 SEComponent.OnEnable 而漏出声音。
            //    ★ _savedListenerVolume 只在 Start() 采一次，这里绝不能再存（否则存到 0 → 游戏永久静音）。
            if (_request.SilenceDuringCapture && !_muteApplied)
            {
                AudioListener.volume = 0f;
                _muteApplied = true;
            }

            // 3. 解码准备：预筛 + 可解码性探测。真正的 GetData 留到 Run()（= ① 的口径）。
            if (!ProbeClips(out error))
            {
                return false;
            }

            // 4. 把时间轴摆到区间起点。SetPlaying(false) 只是防御：Stop() 自己就以
            //    set_isPlaying(false) 收尾；而且 Timeline.Play() 是 toggle，绝不能用它起播。
            if (!ManualMode)
            {
                _savedTimeScale = Time.timeScale;
                _timeScaleSaved = true;
                _captureStarted = true;

                TimelineBridge.SetPlaying(false);
                TimelineBridge.Stop();
                TimelineBridge.SeekAndApply(_rangeStart);

                // Seek 之后才是真正的起点。放在 Seek 之前会让「回绕」误判成立
                // （旧播放头 15 s、区间起点 0 s 时首帧就被判成回绕）。
                _lastPlaybackTime = TimelineBridge.GetPlaybackTime();
            }

            // 5. 取「Seek 之后」的 enabled 快照：所有目标都写 _lastActive，
            //    已 enabled 的记进 _startedBeforeRange（情况 A）并落第一条位置样本。
            for (int i = 0; i < _targets.Count; i++)
            {
                BakeTarget target = _targets[i];
                if (target.Se == null)
                {
                    continue;
                }

                bool active = target.Se.enabled;
                _lastActive[target.DicKey] = active;

                if (!active)
                {
                    continue;
                }

                if (!ManualMode)
                {
                    // 情况 A：区间起点已 enabled → 一律不建实例（用户裁定，见 docs 的偏离清单）。
                    _startedBeforeRange.Add(target.DicKey);
                }

                _track.AddPosition(0.0, target.DicKey, target.Se.transform.position);
            }

            // 6. ManualMode：没有「区间起点」概念，点击时已 enabled 的物品以 StartSec = 0 建实例。
            if (ManualMode)
            {
                for (int i = 0; i < _targets.Count; i++)
                {
                    BakeTarget target = _targets[i];
                    if (target.Se == null || !target.Se.enabled)
                    {
                        continue;
                    }

                    BakeInstance instance = CreateCaptureInstance(target, 0.0);
                    _current[target.DicKey] = instance;
                    _instances.Add(instance);
                }
            }

            // 7. 真实起点 + 第一条相机帧。这里**不能**再 _track.Clear()：
            //    第 5 / 6 步已经写进位置样本，清掉会让所有声源丢掉起点位置。
            _bakeStartDsp = AudioSettings.dspTime;
            _track.AddFrame(0.0, CaptureCameraState());
            _nextCameraSampleAt = NextCameraInterval();

            // 8. 起播。
            if (!ManualMode)
            {
                TimelineBridge.SetPlaying(true);
            }

            // 9. 进入采集状态。
            InstanceCount = _instances.Count;
            State = BakeState.Recording;
            Status = ManualMode ? "Sampling (manual mode)" : "Sampling timeline playback";

            SoundTimelineBakerPlugin.Log.LogInfo(string.Format(
                "Capture started: {0:0.###} s of real time, {1} item(s) ({2} active at range start kept silent), " +
                "{3} instance(s), {4} ch @ {5} Hz, silence={6}, sampleHz={7}",
                _estimatedSeconds,
                _targets.Count,
                _startedBeforeRange.Count,
                _instances.Count,
                _request.ChannelCount,
                _request.SampleRate,
                _request.SilenceDuringCapture,
                _request.CaptureSampleHz));

            return true;
        }

        /// <summary>
        /// 采集前的可解码性探测（§12 / S8）。
        /// 预筛只用于控制探测成本：有 objectEnabled 轨道的目标先判「区间内是否可能 true」，
        /// 无轨道的保留。**不解码 PCM**——真正的 GetData 留到 Run()，按实例实际用到的 clip 执行。
        /// </summary>
        bool ProbeClips(out string error)
        {
            error = null;

            List<AudioClip> clips = new List<AudioClip>();
            HashSet<AudioClip> seen = new HashSet<AudioClip>();

            for (int i = 0; i < _targets.Count; i++)
            {
                BakeTarget target = _targets[i];
                if (target.Clip == null)
                {
                    continue;
                }

                if (target.Keys != null && target.Keys.Count > 0)
                {
                    // 区间内不可能 active 的目标不必探测（也省得把它的 clip 拉进内存）。
                    if (SolveSpans(target, _rangeStart, _rangeEnd).Count == 0)
                    {
                        continue;
                    }
                }

                if (seen.Add(target.Clip))
                {
                    clips.Add(target.Clip);
                }
            }

            for (int i = 0; i < clips.Count; i++)
            {
                AudioClip clip = clips[i];

                if (clip.loadType == AudioClipLoadType.Streaming)
                {
                    error = string.Format(
                        "Audio clip '{0}' is a streaming clip, which cannot be read with AudioClip.GetData. " +
                        "Switch it to DecompressOnLoad / CompressedInMemory, or bake it outside this session.",
                        clip.name);
                    return false;
                }

                if (clip.loadState == AudioDataLoadState.Unloaded)
                {
                    clip.LoadAudioData();
                }

                if (clip.loadState == AudioDataLoadState.Failed
                    || clip.loadState == AudioDataLoadState.Unloaded)
                {
                    error = string.Format(
                        "Audio clip '{0}' could not be loaded ({1}); it would fail at the mix stage. " +
                        "Check that the sound item still exists and its clip is readable.",
                        clip.name, clip.loadState);
                    return false;
                }

                if (clip.loadState == AudioDataLoadState.Loading)
                {
                    // 同帧还没加载完：不在这里判死，ClipBank.Decode 会在混音阶段再校验一次。
                    SoundTimelineBakerPlugin.VerboseLog(
                        "clip '" + clip.name + "' is still loading; decode is deferred to the mix stage");
                }
            }

            SoundTimelineBakerPlugin.VerboseLog(string.Format(
                "probed {0} clip(s) out of {1} target(s)", clips.Count, _targets.Count));
            return true;
        }

        // ---------------------------------------------------------------
        // 每帧采样（施工文档 §7.3）
        // ---------------------------------------------------------------

        void TickCapture()
        {
            double now = AudioSettings.dspTime - _bakeStartDsp;
            if (now < 0.0)
            {
                now = 0.0;
            }

            // 1. 相机帧（抽帧见 §10.2）。
            if (ShouldSampleCamera(now))
            {
                _track.AddFrame(now, CaptureCameraState());
            }

            // 2. 目标状态。
            for (int i = 0; i < _targets.Count; i++)
            {
                BakeTarget target = _targets[i];
                if (target.Se == null)
                {
                    continue;
                }

                // G10：物品被删 / Undo 时也要收尾状态，不能直接 continue。
                if (target.Oci == null)
                {
                    CloseInstance(target.DicKey, now);
                    _lastActive[target.DicKey] = false;
                    continue;
                }

                bool active = target.Se.enabled;
                bool last;
                if (!_lastActive.TryGetValue(target.DicKey, out last))
                {
                    last = false;
                }

                // 位置样本不受抽帧影响：每帧写，去重后成本极低，精度也不该被抽帧拖累。
                if (active)
                {
                    _track.AddPosition(now, target.DicKey, target.Se.transform.position);
                }

                if (active && !last)
                {
                    BakeInstance existing;
                    if (!_current.TryGetValue(target.DicKey, out existing))
                    {
                        if (CanStartHere(target))
                        {
                            double start = ResolveInstanceStart(target, now);
                            BakeInstance instance = CreateCaptureInstance(target, start);
                            _current[target.DicKey] = instance;   // G11：必须入表，否则一次性音效不会自然结束
                            _instances.Add(instance);

                            SoundTimelineBakerPlugin.VerboseLog(string.Format(
                                "capture edge '{0}' key={1}: start={2:0.###}s loop={3}",
                                target.Name, target.DicKey, start, instance.Loop));
                        }
                    }

                    // 已有实例时不重启、不叠加（§7.7：已 active 一律不再 active 处理）。
                }
                else if (!active && last)
                {
                    CloseInstance(target.DicKey, now);
                }

                BakeInstance current;
                if (_current.TryGetValue(target.DicKey, out current) && !current.Loop)
                {
                    double natural = current.StartSec + target.Clip.length;
                    if (now >= natural)
                    {
                        current.EndSec = natural;
                        _current.Remove(target.DicKey);
                    }
                }

                _lastActive[target.DicKey] = active;
            }

            Progress = _estimatedSeconds > 0.001
                ? (float)Math.Min(1.0, now / _estimatedSeconds)
                : 0f;

            if (now >= _nextCaptureLogAt)
            {
                _nextCaptureLogAt = now + 5.0;
                SoundTimelineBakerPlugin.VerboseLog(string.Format(
                    "capturing: {0:0.0}/{1:0.0} s, frames={2}, instances={3}, active={4}",
                    now, _estimatedSeconds, _track.FrameCount, _instances.Count, CountActiveTargets()));
            }

            if (_cancelRequested)
            {
                FinishCapture(now, true);
                return;
            }

            if (ShouldFinishCapture(now))
            {
                FinishCapture(now, false);
            }
        }

        int CountActiveTargets()
        {
            int count = 0;
            for (int i = 0; i < _targets.Count; i++)
            {
                BakeTarget target = _targets[i];
                if (target.Se != null && target.Se.enabled)
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// 相机抽帧（D17 / §10.2）。SampleHz &lt;= 0 时每帧一条。
        /// 用「上一帧时间 + 1/hz」而不是固定网格，避免卡顿时一次补好几帧。
        /// </summary>
        bool ShouldSampleCamera(double now)
        {
            float hz = _request.CaptureSampleHz;
            if (hz <= 0f)
            {
                return true;
            }

            if (now + 1e-6 < _nextCameraSampleAt)
            {
                return false;
            }

            _nextCameraSampleAt = now + 1.0 / hz;
            return true;
        }

        double NextCameraInterval()
        {
            float hz = _request.CaptureSampleHz;
            return hz > 0f ? 1.0 / hz : 0.0;
        }

        /// <summary>
        /// 结束条件（§7.5）。顺序按文档：先判 !isPlaying 再判 playbackTime，
        /// 否则暂停瞬间要等到兜底超时才结束，白白多等 1 秒。
        /// </summary>
        bool ShouldFinishCapture(double now)
        {
            if (ManualMode)
            {
                return now >= _estimatedSeconds - 0.001;
            }

            if (!TimelineBridge.GetIsPlaying())
            {
                return true;
            }

            float playback = TimelineBridge.GetPlaybackTime();

            if (playback >= _rangeEnd)
            {
                return true;
            }

            // 一次性音效在区间末尾仍 active 时，playbackTime 会回绕到 0。
            if (playback < _lastPlaybackTime - 0.5f)
            {
                return true;
            }

            // 兜底：timeScale 变 0 / 游戏被暂停时，真实时间继续走但时间轴不动。
            if (now >= _estimatedSeconds + 1.0)
            {
                return true;
            }

            _lastPlaybackTime = playback;
            return false;
        }

        // ---------------------------------------------------------------
        // 实例
        // ---------------------------------------------------------------

        /// <summary>
        /// §7.7 情况 A：区间起点已 enabled 的物品一律不建实例（用户裁定：导出里没有它）。
        /// 这样「循环音在游戏里响、导出里没有」是预期行为，不是 bug（L3）。
        /// </summary>
        bool CanStartHere(BakeTarget target)
        {
            return !_startedBeforeRange.Contains(target.DicKey);
        }

        BakeInstance CreateCaptureInstance(BakeTarget target, double startSec)
        {
            if (startSec < 0.0)
            {
                startSec = 0.0;
            }

            BakeInstance instance = new BakeInstance();
            instance.Target = target;
            instance.Clip = target.Clip;
            instance.Loop = target.IsLoop;
            instance.DicKey = target.DicKey;
            instance.Track = _track;          // 共享引用，不是拷贝
            instance.StartSec = startSec;
            instance.EndSec = -1.0;

            Vector3 position = target.Se != null ? target.Se.transform.position : target.Position;
            instance.Spatial = BuildSpatialSource(target, position);
            instance.Amplitude = instance.Spatial.Volume;

            // 兜底增益：只有 Track 缺失时静态路径才会用到它，正常路径逐帧重算。
            instance.Gains = new float[_request.ChannelCount];
            SpatialMixer.Evaluate(CaptureCameraState(), position, instance.Spatial, _request, instance.Gains);
            return instance;
        }

        void CloseInstance(int dicKey, double now)
        {
            BakeInstance instance;
            if (!_current.TryGetValue(dicKey, out instance))
            {
                return;
            }

            _current.Remove(dicKey);
            instance.EndSec = Math.Max(instance.StartSec, now);
        }

        /// <summary>
        /// 实例起点：帧级采样 ≤1 帧误差（L2）。有 objectEnabled 轨道时用关键帧时间校正，
        /// 把误差压到关键帧精度（D15 / G3）。
        /// </summary>
        double ResolveInstanceStart(BakeTarget target, double now)
        {
            if (now <= 0.0)
            {
                return 0.0;
            }

            if (ManualMode || _clock == null || target.Keys == null || target.Keys.Count == 0)
            {
                return now;
            }

            try
            {
                float playback = TimelineBridge.GetPlaybackTime();
                float keyTime = -1f;

                for (int i = 0; i < target.Keys.Count; i++)
                {
                    if (target.Keys[i].Time > playback)
                    {
                        break;
                    }

                    keyTime = target.Keys[i].Time;
                }

                if (keyTime < 0f)
                {
                    return now;
                }

                double realStart = _clock.RealTimeAt(keyTime) - _rangeBaseRealTime;
                if (realStart < 0.0)
                {
                    return 0.0;
                }

                // 校正值落在观测之后，或偏得太远（> 2 帧量级），都退回实测时间。
                double delta = now - realStart;
                if (delta < -0.005 || delta > 0.05)
                {
                    if (_edgeWarnings < 5)
                    {
                        _edgeWarnings++;
                        SoundTimelineBakerPlugin.VerboseLog(string.Format(
                            "edge '{0}' key={1}: measured {2:0.###}s vs keyframe {3:0.###}s (delta {4:0.###}s), using measured",
                            target.Name, target.DicKey, now, realStart, delta));
                    }

                    return now;
                }

                return realStart;
            }
            catch (Exception)
            {
                // 关键帧校正只是精度优化，失败就用实测时间。
                return now;
            }
        }

        // ---------------------------------------------------------------
        // 相机 / 静态参数
        // ---------------------------------------------------------------

        /// <summary>
        /// 相机解析链。Studio 的视口相机放在 `Studio.Studio.Instance.cameraCtrl.mainCmaera`
        /// （反编译确认：`Studio.CameraControl.Awake()` 里 `mainCmaera = GetComponent<Camera>()`，
        /// 同一份相机被用于清屏与太阳光方向），比依赖 "MainCamera" 标签的 `Camera.main` 可靠。
        /// 其余两级是兜底：Camera.main → AudioListener 上的 Camera → null（Valid = false）。
        /// </summary>
        Camera CaptureCamera()
        {
            Camera studio = ResolveStudioCamera();
            if (studio != null)
            {
                return studio;
            }

            Camera main = Camera.main;
            if (main != null)
            {
                return main;
            }

            AudioListener listener = UnityEngine.Object.FindObjectOfType<AudioListener>();
            if (listener != null)
            {
                Camera attached = listener.GetComponent<Camera>();
                if (attached != null)
                {
                    return attached;
                }
            }

            return null;
        }

        /// <summary>
        /// `Studio.Studio.Instance.cameraCtrl` 是 `Studio.CameraControl`（与 H 侧的
        /// `CameraControl_Ver2` 同名不同类），这里不写类型名，用 var 避免歧义。
        /// Studio 未就绪时返回 null，交给后面的兜底。
        /// </summary>
        static Camera ResolveStudioCamera()
        {
            try
            {
                Studio.Studio studio = Studio.Studio.Instance;
                if (studio == null)
                {
                    return null;
                }

                var control = studio.cameraCtrl;
                if (control == null)
                {
                    return null;
                }

                return control.mainCmaera;
            }
            catch (Exception)
            {
                // Studio 正在切换场景时单例可能处于半初始化状态，退回兜底链。
                return null;
            }
        }

        CameraState CaptureCameraState()
        {
            return CameraState.FromCamera(CaptureCamera());
        }

        static SpatialSource BuildSpatialSource(BakeTarget target, Vector3 position)
        {
            SpatialSource source = new SpatialSource();
            source.FallbackPosition = position;
            source.Volume = target.Volume;
            source.MinDistance = target.MinDistance;
            source.MaxDistance = target.MaxDistance;
            source.LinearRolloff = target.LinearRolloff;
            source.StereoClip = target.Clip != null && target.Clip.channels >= 2;
            source.Valid = target.Clip != null;
            return source;
        }

        // ---------------------------------------------------------------
        // 收尾（施工文档 §7.6）
        // ---------------------------------------------------------------

        void FinishCapture(double now, bool cancelled)
        {
            foreach (KeyValuePair<int, BakeInstance> pair in _current)
            {
                pair.Value.EndSec = Math.Max(pair.Value.StartSec, now);
            }

            _current.Clear();

            if (!ManualMode)
            {
                TimelineBridge.Pause();
            }

            // §11.2 的恢复顺序，一次定死：Pause → RestoreTimeScale → RestorePlayhead → EndSilence。
            RestoreTimeScale();
            RestorePlayhead();
            EndSilence();

            InstanceCount = _instances.Count;
            _captureFrames = _track.FrameCount;

            // G6：采集帧 < 2 时 LastTime 可能为 0，会直接被混音器判成空文件。
            // 用估算值保底，并把「输出长度」与「进度」两个字段分开。
            if (_track.FrameCount < 2)
            {
                SoundTimelineBakerPlugin.Log.LogWarning(string.Format(
                    "Only {0} capture frame(s) were recorded; using the estimated {1:0.###} s as the output length.",
                    _track.FrameCount, _estimatedSeconds));
            }

            TotalSeconds = Math.Max(_track.LastTime, _estimatedSeconds);
            if (TotalSeconds <= 0.0)
            {
                TotalSeconds = _estimatedSeconds;
            }

            Progress = 1f;

            SoundTimelineBakerPlugin.Log.LogInfo(string.Format(
                "Capture finished: frames={0}, last={1:0.###}s, estimated={2:0.###}s, instances={3}, " +
                "activeAtStart={4}, cancelled={5}",
                _track.FrameCount, _track.LastTime, _estimatedSeconds, _instances.Count,
                _startedBeforeRange.Count, cancelled));

            if (cancelled)
            {
                // 取消路径不会走到 Run()，必须在这里放掉轨迹与解码缓存（S6 / §8.5）。
                ReleaseBuffers();
                State = BakeState.Cancelled;
                Status = "Cancelled";
                return;
            }

            State = BakeState.Finalizing;   // 由本次 Tick 的返回值启动 Run()（§7.4）
            Status = "Mixing " + _instances.Count + " instance(s)";
        }

        // ---------------------------------------------------------------
        // 恢复（施工文档 §11.2，每步独立 try）
        // ---------------------------------------------------------------

        /// <summary>
        /// 播放头回到采集前的位置，并按原状态恢复 isPlaying。
        /// 注意：SeekAndApply 会重应用一遍插值，Timeline 的 objectEnabled setter 会把
        /// visible 写成播放头处的关键帧值 → 可能重播一次音效、覆盖手动可见性（L4 / G2）。
        /// 本插件不写 visible。
        /// </summary>
        void RestorePlayhead()
        {
            if (!_captureStarted || ManualMode)
            {
                return;
            }

            _captureStarted = false;

            if (!_playbackSaved || !TimelineBridge.Available)
            {
                return;
            }

            _playbackSaved = false;

            try
            {
                TimelineBridge.SeekAndApply(_savedPlaybackTime);
            }
            catch (Exception e)
            {
                SoundTimelineBakerPlugin.VerboseLog("could not restore the playhead: " + e.Message);
            }

            try
            {
                if (_savedIsPlaying)
                {
                    TimelineBridge.SetPlaying(true);
                }
            }
            catch (Exception e)
            {
                SoundTimelineBakerPlugin.VerboseLog("could not restore isPlaying: " + e.Message);
            }
        }

        /// <summary>
        /// timeScale 恢复。必须在 SetPlaying(true) 之前：时间轴一旦在播，
        /// 下一帧 Interpolate 就会把 Time.timeScale 写回曲线值（G1）。
        /// </summary>
        void RestoreTimeScale()
        {
            if (!_timeScaleSaved)
            {
                return;
            }

            _timeScaleSaved = false;

            try
            {
                Time.timeScale = _savedTimeScale;
            }
            catch (Exception e)
            {
                SoundTimelineBakerPlugin.VerboseLog("could not restore Time.timeScale: " + e.Message);
            }
        }

        /// <summary>
        /// 音量恢复。_savedListenerVolume 全流程只在 Start() 采一次；
        /// 这里只按 _muteApplied 恢复一次，保证不会二次保存到 0（S7 / F12）。
        /// </summary>
        void EndSilence()
        {
            if (!_muteApplied)
            {
                return;
            }

            _muteApplied = false;

            try
            {
                AudioListener.volume = _savedListenerVolume;
            }
            catch (Exception e)
            {
                SoundTimelineBakerPlugin.VerboseLog("could not restore AudioListener.volume: " + e.Message);
            }
        }

        /// <summary>
        /// 释放采集轨迹与解码缓存（成功路径在 WriteWav 之后、取消、失败三处调用）。
        /// 顺序错一次的症状是「导出成功但完全没有 3D」——所以混音完成前不得释放 _track。
        /// </summary>
        void ReleaseBuffers()
        {
            _track.Clear();
            _bank.Clear();

            // ClipBank.Clear() 只是丢掉字典；实例还挂着样本数组的引用，一并断开。
            for (int i = 0; i < _instances.Count; i++)
            {
                _instances[i].Samples = null;
            }
        }
    }
}