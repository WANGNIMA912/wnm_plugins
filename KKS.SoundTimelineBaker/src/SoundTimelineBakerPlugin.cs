using System;
using System.Collections;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInProcess("CharaStudio.exe")]
    [BepInDependency(TimelineBridge.PluginGuid, BepInDependency.DependencyFlags.SoftDependency)]
    public partial class SoundTimelineBakerPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.wangnima912.kks.soundtimelinebaker";
        public const string PluginName = "KKS Sound Timeline Baker";

        internal static SoundTimelineBakerPlugin Instance { get; private set; }

        internal static ManualLogSource Log { get; private set; }

        static ConfigEntry<KeyboardShortcut> _openWindowKey;
        static ConfigEntry<ChannelMode> _defaultChannels;
        static ConfigEntry<int> _defaultSampleRate;
        static ConfigEntry<bool> _defaultMute;
        static ConfigEntry<AttenuationMode> _defaultAttenuation;
        static ConfigEntry<bool> _includeUncontrolled;
        static ConfigEntry<string> _outputDirectory;
        static ConfigEntry<bool> _verboseLog;
        static ConfigEntry<int> _maxClipCacheMb;
        static ConfigEntry<bool> _silenceDuringCapture;
        static ConfigEntry<float> _captureSampleHz;
        static ConfigEntry<bool> _stereoPan;
        static ConfigEntry<bool> _surroundSpread;
        static ConfigEntry<bool> _surroundMatchFov;
        static ConfigEntry<float> _surroundFocus;

        BakerWindow _window;

        internal BakeSession Session { get; private set; }

        internal int SourceIndex { get; set; }

        internal int ChannelsIndex { get; set; }

        internal int SampleRateIndex { get; set; }

        internal int AttenuationIndex { get; set; }

        internal float RangeStart { get; set; }

        internal float RangeEnd { get; set; }

        internal bool MuteGame
        {
            get { return _defaultMute != null && _defaultMute.Value; }
            set
            {
                if (_defaultMute != null)
                {
                    _defaultMute.Value = value;
                }
            }
        }

        internal bool IncludeUncontrolled
        {
            get { return _includeUncontrolled != null && _includeUncontrolled.Value; }
            set
            {
                if (_includeUncontrolled != null)
                {
                    _includeUncontrolled.Value = value;
                }
            }
        }

        internal static string DefaultOutputDirectory
        {
            get
            {
                string directory = _outputDirectory != null ? _outputDirectory.Value : null;
                if (string.IsNullOrEmpty(directory))
                {
                    directory = Path.Combine(Paths.PluginPath, "KKS_SoundTimelineBaker", "Output");
                }

                return directory;
            }
        }

        /// <summary>采集期静音游戏（导出无关，纯为耳朵）。</summary>
        internal static bool SilenceDuringCapture
        {
            get { return _silenceDuringCapture == null || _silenceDuringCapture.Value; }
            set
            {
                if (_silenceDuringCapture != null)
                {
                    _silenceDuringCapture.Value = value;
                }
            }
        }

        /// <summary>相机采样率（Hz）。0 = 每帧一条；位置样本不受它影响。</summary>
        internal static float CaptureSampleHz
        {
            get { return _captureSampleHz != null ? _captureSampleHz.Value : 0f; }
            set
            {
                if (_captureSampleHz != null)
                {
                    _captureSampleHz.Value = value;
                }
            }
        }

        /// <summary>2.0 下把单声道源按方位 pan。默认关闭：正前方 1.0/1.0 与既有 ① 输出一致。</summary>
        internal static bool StereoPan
        {
            get { return _stereoPan != null && _stereoPan.Value; }
            set
            {
                if (_stereoPan != null)
                {
                    _stereoPan.Value = value;
                }
            }
        }

        /// <summary>5.1/7.1 时把单声道源按方位铺到各声道。</summary>
        internal static bool SurroundSpread
        {
            get { return _surroundSpread != null && _surroundSpread.Value; }
            set
            {
                if (_surroundSpread != null)
                {
                    _surroundSpread.Value = value;
                }
            }
        }

        /// <summary>方位按相机水平 FOV 归一化，让画面边缘落在 ±30°。</summary>
        internal static bool SurroundMatchFov
        {
            get { return _surroundMatchFov == null || _surroundMatchFov.Value; }
            set
            {
                if (_surroundMatchFov != null)
                {
                    _surroundMatchFov.Value = value;
                }
            }
        }

        internal static float SurroundFocus
        {
            get { return _surroundFocus != null ? _surroundFocus.Value : 2f; }
            set
            {
                if (_surroundFocus != null)
                {
                    _surroundFocus.Value = value;
                }
            }
        }

        internal long MaxCacheBytes
        {
            get
            {
                int mb = _maxClipCacheMb != null ? _maxClipCacheMb.Value : 512;
                if (mb < 16)
                {
                    mb = 16;
                }

                return mb * 1024L * 1024L;
            }
        }

        internal static bool Verbose
        {
            get { return _verboseLog != null && _verboseLog.Value; }
        }

        void Awake()
        {
            Instance = this;
            Log = Logger;

            L10n.Init();

            _openWindowKey = Config.Bind(
                "General",
                "OpenWindowKey",
                new KeyboardShortcut(KeyCode.F7),
                "Hotkey that opens or closes the baker window.");

            _defaultChannels = Config.Bind(
                "General",
                "DefaultChannels",
                ChannelMode.Stereo,
                "Default output channel layout.");

            _defaultSampleRate = Config.Bind(
                "General",
                "DefaultSampleRate",
                48000,
                new ConfigDescription(
                    "Default output sample rate. 44100, 48000 and 96000 are supported.",
                    new AcceptableValueList<int>(44100, 48000, 96000)));

            _defaultMute = Config.Bind(
                "General",
                "DefaultMute",
                false,
                "Mute game audio while baking. The exported file is not affected.");

            _defaultAttenuation = Config.Bind(
                "General",
                "DefaultAttenuation",
                AttenuationMode.None,
                "3D distance attenuation. Off matches the original plan (no attenuation); " +
                "Follow each item uses SEComponent.DecayType and its rolloff distances.");

            _includeUncontrolled = Config.Bind(
                "General",
                "IncludeUncontrolled",
                false,
                "Keyframe source only: also bake sound items that have no objectEnabled track in the timeline. " +
                "They are treated as active for the whole range if they are currently visible. " +
                "Timeline capture always samples every sound item, because their state comes from the scene.");

            _outputDirectory = Config.Bind(
                "General",
                "OutputDirectory",
                Path.Combine(Paths.PluginPath, "KKS_SoundTimelineBaker", "Output"),
                "Directory the WAV files are written to.");

            _verboseLog = Config.Bind(
                "Debug",
                "VerboseLog",
                false,
                "Log every solved instance and every skipped item.");

            _silenceDuringCapture = Config.Bind(
                "Capture",
                "SilenceDuringCapture",
                true,
                "Mute the game while the timeline is sampled. The exported file is not affected; " +
                "this only spares your ears. Shares the single volume snapshot taken when the bake starts.");

            _captureSampleHz = Config.Bind(
                "Capture",
                "SampleHz",
                0f,
                new ConfigDescription(
                    "How often the camera is sampled during capture. 0 samples every frame. " +
                    "Source positions are still sampled every frame; the output length is unaffected.",
                    new AcceptableValueRange<float>(0f, 240f)));

            _stereoPan = Config.Bind(
                "Surround",
                "StereoPan",
                false,
                "2.0 output only: pan mono sources by their azimuth using the balance law " +
                "gL = sqrt(1 - pan), gR = sqrt(1 + pan). A source straight ahead stays 1.0/1.0. " +
                "Stereo clips are never panned. Off keeps equal L/R, matching the previous behaviour.");

            _surroundSpread = Config.Bind(
                "Surround",
                "SurroundSpread",
                false,
                "5.1/7.1 output only: pan mono sources across FL/FC/FR/BL/BR (and SL/SR for 7.1) " +
                "by their azimuth instead of dumping them into L/R. Stereo clips always stay in L/R.");

            _surroundMatchFov = Config.Bind(
                "Surround",
                "MatchCameraFov",
                true,
                "Map the real azimuth so that the camera's horizontal FOV edges land on FL/FR (+-30 deg). " +
                "Sounds inside the frame stay in the front stage; sounds outside continue towards the surrounds. " +
                "Turn this off for physically accurate azimuths.");

            _surroundFocus = Config.Bind(
                "Surround",
                "Focus",
                2f,
                new ConfigDescription(
                    "Beam width of the surround panning. 1 is very wide and diffuse, 4+ is tightly directional.",
                    new AcceptableValueRange<float>(1f, 8f)));

            _maxClipCacheMb = Config.Bind(
                "Debug",
                "MaxClipCacheMb",
                512,
                new ConfigDescription(
                    "Upper bound for decoded PCM held in RAM. Baking is refused above this limit " +
                    "instead of running out of memory halfway through.",
                    new AcceptableValueRange<int>(16, 8192)));

            Session = new BakeSession();
            _window = new BakerWindow(this);

            TimelineBridge.Probe();
            if (TimelineBridge.Available)
            {
                Logger.LogInfo("Timeline detected via " + TimelineBridge.PluginGuid + ".");
            }
            else
            {
                Logger.LogWarning("Timeline is not available: " + (TimelineBridge.UnavailableReason ?? "unknown") +
                                  ". Timeline capture falls back to manual mode.");
            }

            ChannelsIndex = BakerWindow.IndexFromChannel(_defaultChannels.Value);
            SampleRateIndex = BakerWindow.IndexFromSampleRate(_defaultSampleRate.Value);
            AttenuationIndex = (int)_defaultAttenuation.Value;

            ResetRange();

            Logger.LogInfo(PluginName + " " + PluginVersion + " loaded. Press " +
                           _openWindowKey.Value + " to open the baker window.");
        }

        void OnDestroy()
        {
            if (Session != null)
            {
                Session.Abort();
                Session = null;
            }

            InputBlocker.Destroy();

            Instance = null;
            Log = null;
        }

        void Update()
        {
            try
            {
                KeyboardShortcut shortcut = _openWindowKey.Value;

                // 正在输入框里打字时不要抢热键。
                if (GUIUtility.keyboardControl == 0
                    && shortcut.MainKey != KeyCode.None
                    && Input.GetKeyDown(shortcut.MainKey)
                    && shortcut.IsDown())
                {
                    _window.Visible = !_window.Visible;
                    return;
                }

                // 场景被卸载 / 切走时中止，避免留下隐藏物品或改过的 timeScale。
                if (Session != null && Session.IsRunning && Studio.Studio.Instance == null)
                {
                    Logger.LogWarning("Studio went away during a bake, aborting.");
                    Session.Abort();
                }
            }
            catch (Exception e)
            {
                Logger.LogError("Update failed: " + e);
            }
        }

        void LateUpdate()
        {
            if (Session == null || Session.State != BakeState.Recording)
            {
                return;
            }

            try
            {
                IEnumerator routine = Session.Tick();
                if (routine != null)
                {
                    StartCoroutine(routine);
                    Logger.LogInfo("Baking finished recording " + Session.InstanceCount + " instance(s), mixing now.");
                }
            }
            catch (Exception e)
            {
                Logger.LogError("Bake tick failed: " + e);
                Session.Abort();
            }
        }

        void OnGUI()
        {
            if (_window == null)
            {
                return;
            }

            _window.Draw();
        }

        // ---- 供 UI 调用 ----------------------------------------------------

        internal void UseFullRange()
        {
            InvalidateRangePreview();
            if (!TimelineBridge.Available)
            {
                return;
            }

            RangeStart = 0f;
            RangeEnd = TimelineBridge.GetDuration();
        }

        internal void SetRange(float start, float end)
        {
            RangeStart = Mathf.Max(0f, start);
            RangeEnd = Mathf.Max(RangeStart, end);
        }

        internal void ResetRange()
        {
            if (TimelineBridge.Available)
            {
                float duration = TimelineBridge.GetDuration();
                if (duration > 0f)
                {
                    RangeStart = 0f;
                    RangeEnd = duration;
                    return;
                }
            }

            RangeStart = 0f;
            RangeEnd = 10f;
        }

        /// <summary>导出时才会真正生成；UI 用它做预览。</summary>
        internal string PreviewOutputPath()
        {
            return BakeSession.BuildOutputPath(DefaultOutputDirectory);
        }

        internal void BeginBake(BakeRequest request)
        {
            if (Session == null)
            {
                return;
            }

            if (Session.IsRunning)
            {
                return;
            }

            request.OutputDirectory = string.IsNullOrEmpty(request.OutputDirectory)
                ? DefaultOutputDirectory
                : request.OutputDirectory;

            IEnumerator routine;
            string error;

            try
            {
                if (!Session.Start(request, out routine, out error))
                {
                    Logger.LogWarning("Bake could not start: " + (error ?? "unknown"));
                    return;
                }
            }
            catch (Exception e)
            {
                Logger.LogError("Bake could not start: " + e);
                return;
            }

            Logger.LogInfo(string.Format(
                "Bake started: source={0}, range={1:0.###}-{2:0.###}, {3} ch @ {4} Hz, " +
                "{5} item(s) ({6} controlled), {7} instance(s), {8:0.###} s of audio -> {9}",
                request.Source,
                request.StartTime,
                request.EndTime,
                request.ChannelCount,
                request.SampleRate,
                Session.TargetCount,
                Session.ControlledCount,
                Session.InstanceCount,
                Session.TotalSeconds,
                Session.OutputPath));

            if (Session.ClockClamped)
            {
                Logger.LogWarning("timeScale reaches 0 inside the range; the exported length was clamped.");
            }

            if (Session.InstanceCount == 0)
            {
                Logger.LogWarning("No sound is active in this range; the file will be silent.");
            }

            if (routine != null)
            {
                StartCoroutine(routine);
            }
        }

        internal void StopBake()
        {
            if (Session == null)
            {
                return;
            }

            Session.RequestStop();
            Logger.LogInfo("Bake cancellation requested.");
        }

        static TimelineClock _previewClock;
        static float _previewClockDuration = -1f;
        static float _previewClockAt = -999f;
        static bool _previewClockValid;

        /// <summary>
        /// 预估区间对应的真实播放时长。timeScale 变化时 21 秒的时间轴可能是 34 秒的真实时间，
        /// 用户在选择区间时就应该看到这个数字。0.5 秒节流，避免 OnGUI 每帧重算。
        /// </summary>
        internal static bool TryGetRealDuration(float start, float end, out double seconds)
        {
            seconds = 0.0;

            if (!TimelineBridge.Available)
            {
                return false;
            }

            float duration = TimelineBridge.GetDuration();
            if (duration <= 0f)
            {
                return false;
            }

            if (!_previewClockValid
                || Mathf.Abs(_previewClockDuration - duration) > 1e-4f
                || Time.realtimeSinceStartup - _previewClockAt > 0.5f)
            {
                _previewClockAt = Time.realtimeSinceStartup;
                _previewClockDuration = duration;
                _previewClock = TimelineClock.Create(duration, TimelineBridge.ReadTimeScaleTrack(), Time.timeScale);
                _previewClockValid = true;
            }

            seconds = _previewClock.DurationBetween(
                Mathf.Clamp(start, 0f, duration),
                Mathf.Clamp(end, 0f, duration));
            return true;
        }

        internal static void InvalidateRangePreview()
        {
            _previewClockValid = false;
        }

        internal static void VerboseLog(string message)
        {
            if (Verbose && Log != null)
            {
                Log.LogInfo(message);
            }
        }
    }
}