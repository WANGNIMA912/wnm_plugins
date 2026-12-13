using System;
using System.IO;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// IMGUI 主窗口。所有文案走 L10n，行为全部委托给插件。
    /// </summary>
    internal sealed class BakerWindow
    {
        const int WindowId = 0x53544231;
        const float MinWidth = 520f;

        readonly SoundTimelineBakerPlugin _plugin;

        Rect _rect;
        bool _initialized;
        bool _guiFailed;
        Font _font;
        static GUIStyle _centered;

        string _directoryText;
        string _startText;
        string _endText;
        bool _rangeDirty = true;

        // OnGUI 每帧都会跑：把标签数组缓存成静态/惰性字段，避免每帧 new string[]。
        static readonly string[] SourceKeys = { "source.keyframes", "source.capture" };
        static readonly string[] ChannelKeys = { "channel.stereo", "channel.surround51", "channel.surround71" };
        static readonly string[] RateLabels = { "44.1 kHz", "48 kHz", "96 kHz" };
        static readonly string[] AttenuationKeys = { "atten.none", "atten.component", "atten.linear", "atten.logarithmic" };

        string[] _sourceLabels;
        string[] _channelLabels;
        string[] _attenuationLabels;

        public bool Visible { get; set; }

        public BakerWindow(SoundTimelineBakerPlugin plugin)
        {
            _plugin = plugin;
        }

        public void Draw()
        {
            if (!Visible)
            {
                InputBlocker.Release();
                return;
            }

            if (!_initialized)
            {
                _initialized = true;
                _rect = new Rect(
                    Mathf.Max(20f, Screen.width * 0.5f - MinWidth * 0.5f),
                    Mathf.Max(20f, Screen.height * 0.5f - 300f),
                    MinWidth,
                    200f);
            }

            try
            {
                EnsureFont();
                _rect = GUILayout.Window(WindowId, _rect, DrawWindow, L10n.T("window.title"), GUILayout.MinWidth(MinWidth));
                InputBlocker.SetRect(_rect, true);
            }
            catch (Exception e)
            {
                if (!_guiFailed)
                {
                    _guiFailed = true;
                    SoundTimelineBakerPlugin.Log.LogError("Baker window failed to draw: " + e);
                }
            }
        }

        void DrawWindow(int id)
        {
            BakeSession session = _plugin.Session;

            DrawStatus(session);
            GUILayout.Space(6f);

            DrawSource(session);
            GUILayout.Space(6f);

            DrawRange();
            GUILayout.Space(6f);

            DrawFormat();
            GUILayout.Space(6f);

            DrawOptions();
            GUILayout.Space(6f);

            DrawOutput();
            GUILayout.Space(8f);

            DrawActions(session);
            GUILayout.Space(6f);

            DrawStats(session);

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 20f));
        }

        void DrawStatus(BakeSession session)
        {
            GUILayout.Label(L10n.T("label.status") + ": " + L10n.StateName(session.State));

            Rect bar = GUILayoutUtility.GetRect(1f, 18f, GUILayout.ExpandWidth(true));
            DrawProgress(bar, session.Progress);

            if (!string.IsNullOrEmpty(session.Status))
            {
                GUILayout.Label(session.Status);
            }

            if (session.State == BakeState.Failed && !string.IsNullOrEmpty(session.LastError))
            {
                GUILayout.Label(session.LastError);
            }
        }

        void DrawProgress(Rect rect, float progress)
        {
            Color previous = GUI.color;

            GUI.color = new Color(0.16f, 0.16f, 0.16f, 0.95f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);

            GUI.color = new Color(0.26f, 0.62f, 1f, 0.95f);
            GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width * Mathf.Clamp01(progress), rect.height), Texture2D.whiteTexture);

            GUI.color = Color.white;
            string label = (Mathf.Clamp01(progress) * 100f).ToString("0") + "%";
            if (Centered != null)
            {
                GUI.Label(rect, label, Centered);
            }
            else
            {
                GUI.Label(rect, label);
            }

            GUI.color = previous;
        }

        void DrawSource(BakeSession session)
        {
            GUILayout.Label(L10n.T("label.source"));

            if (!TimelineBridge.Available)
            {
                GUILayout.Label(L10n.T("warn.noTimeline"));
            }

            int index = _plugin.SourceIndex;
            int next = GUILayout.Toolbar(index, LocLabels(ref _sourceLabels, SourceKeys));
            if (next != index && !session.IsRunning)
            {
                _plugin.SourceIndex = next;
            }

            if (_plugin.SourceIndex == (int)BakeSource.TimelineCapture)
            {
                GUILayout.Label(L10n.T("hint.capture"));
                GUILayout.Label(L10n.T("hint.captureRestore"));
                GUILayout.Label(L10n.T("hint.captureStartActive"));

                if (session.ManualMode)
                {
                    GUILayout.Label(L10n.T("hint.manual"));
                }

                DrawCaptureOptions();
            }
            else
            {
                GUILayout.Label(L10n.T("hint.keyframes"));
            }
        }

        void DrawCaptureOptions()
        {
            bool running = _plugin.Session.IsRunning;

            bool silence = GUILayout.Toggle(
                SoundTimelineBakerPlugin.SilenceDuringCapture,
                L10n.T("option.silenceCapture"));

            if (silence != SoundTimelineBakerPlugin.SilenceDuringCapture && !running)
            {
                SoundTimelineBakerPlugin.SilenceDuringCapture = silence;
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(L10n.T("label.sampleHz"), GUILayout.Width(210f));

            float hz = SoundTimelineBakerPlugin.CaptureSampleHz;
            float next = Mathf.Round(GUILayout.HorizontalSlider(hz, 0f, 120f));

            GUILayout.Label(
                next <= 0f ? L10n.T("label.sampleEvery") : next.ToString("0") + " Hz",
                GUILayout.Width(90f));
            GUILayout.EndHorizontal();

            if (Mathf.Abs(next - hz) > 0.001f && !running)
            {
                SoundTimelineBakerPlugin.CaptureSampleHz = next;
            }
        }

        void DrawRange()
        {
            GUILayout.Label(L10n.T("label.range"));

            bool running = _plugin.Session.IsRunning;
            float duration = TimelineBridge.Available ? TimelineBridge.GetDuration() : 0f;

            if (_rangeDirty)
            {
                _rangeDirty = false;
                _startText = _plugin.RangeStart.ToString("0.###");
                _endText = _plugin.RangeEnd.ToString("0.###");
            }

            float start = DrawTimeRow("label.start", ref _startText, _plugin.RangeStart, duration);
            float end = DrawTimeRow("label.end", ref _endText, _plugin.RangeEnd, duration);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(L10n.T("btn.fullRange"), GUILayout.Width(180f)) && !running)
            {
                _plugin.UseFullRange();
                _rangeDirty = true;

                // 按钮生效的这一帧，下面的 SetRange 会用上面解析出来的旧值覆盖掉，
                // 所以这里必须把局部变量也同步成新值。
                start = _plugin.RangeStart;
                end = _plugin.RangeEnd;
            }

            GUILayout.Label(string.Format("0 .. {0:0.###}", duration));
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            if (!running)
            {
                _plugin.SetRange(start, end);
            }

            double realSeconds;
            if (SoundTimelineBakerPlugin.TryGetRealDuration(_plugin.RangeStart, _plugin.RangeEnd, out realSeconds))
            {
                GUILayout.Label(L10n.Format("stats.rangeReal", realSeconds));
            }
        }

        float DrawTimeRow(string labelKey, ref string text, float current, float duration)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(L10n.T(labelKey), GUILayout.Width(70f));

            string edited = GUILayout.TextField(text ?? current.ToString("0.###"), GUILayout.Width(80f));
            if (edited != text)
            {
                text = edited;
            }

            float value = ParseTime(text, current);

            if (duration > 0f)
            {
                float slid = GUILayout.HorizontalSlider(value, 0f, duration);
                if (Mathf.Abs(slid - value) > 0.0001f)
                {
                    value = slid;
                    text = slid.ToString("0.###");
                }
            }
            else
            {
                GUILayout.FlexibleSpace();
            }

            GUILayout.EndHorizontal();
            return value;
        }

        static float ParseTime(string text, float fallback)
        {
            float value;
            if (!string.IsNullOrEmpty(text) && float.TryParse(text, out value) && !float.IsNaN(value) && !float.IsInfinity(value))
            {
                return value;
            }

            return fallback;
        }

        void DrawFormat()
        {
            GUILayout.Label(L10n.T("label.format"));

            bool running = _plugin.Session.IsRunning;

            GUILayout.BeginHorizontal();
            GUILayout.Label(L10n.T("label.channels"), GUILayout.Width(90f));
            int channelIndex = _plugin.ChannelsIndex;
            int nextChannel = GUILayout.Toolbar(channelIndex, LocLabels(ref _channelLabels, ChannelKeys));
            if (nextChannel != channelIndex && !running)
            {
                _plugin.ChannelsIndex = nextChannel;
            }

            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label(L10n.T("label.sampleRate"), GUILayout.Width(90f));
            int rateIndex = _plugin.SampleRateIndex;
            int nextRate = GUILayout.Toolbar(rateIndex, RateLabels);
            if (nextRate != rateIndex && !running)
            {
                _plugin.SampleRateIndex = nextRate;
            }

            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label(L10n.T("label.attenuation"), GUILayout.Width(90f));
            int attIndex = _plugin.AttenuationIndex;
            int nextAtt = GUILayout.Toolbar(attIndex, LocLabels(ref _attenuationLabels, AttenuationKeys));
            if (nextAtt != attIndex && !running)
            {
                _plugin.AttenuationIndex = nextAtt;
            }

            GUILayout.EndHorizontal();

            if (attIndex == (int)AttenuationMode.None)
            {
                GUILayout.Label(L10n.T("hint.attenNone"));
            }
        }

        void DrawOptions()
        {
            GUILayout.Label(L10n.T("label.options"));

            _plugin.MuteGame = GUILayout.Toggle(_plugin.MuteGame, L10n.T("option.mute"));

            bool includeUncontrolled = GUILayout.Toggle(
                _plugin.IncludeUncontrolled,
                L10n.T("option.uncontrolled"));

            if (includeUncontrolled != _plugin.IncludeUncontrolled)
            {
                _plugin.IncludeUncontrolled = includeUncontrolled;
            }

            // 2.0 的 pan 开关：默认关闭，正前方 1.0/1.0 与 ① 的既有输出一致。
            if (_plugin.ChannelsIndex == 0)
            {
                SoundTimelineBakerPlugin.StereoPan = GUILayout.Toggle(
                    SoundTimelineBakerPlugin.StereoPan,
                    L10n.T("option.stereoPan"));

                if (SoundTimelineBakerPlugin.StereoPan)
                {
                    GUILayout.Label(L10n.T("hint.stereoPan"));
                }
            }

            // 环绕展开只对 5.1 / 7.1 有意义，立体声时整个区块隐藏，免得误导。
            if (_plugin.ChannelsIndex > 0)
            {
                SoundTimelineBakerPlugin.SurroundSpread = GUILayout.Toggle(
                    SoundTimelineBakerPlugin.SurroundSpread,
                    L10n.T("option.surround"));

                if (SoundTimelineBakerPlugin.SurroundSpread)
                {
                    SoundTimelineBakerPlugin.SurroundMatchFov = GUILayout.Toggle(
                        SoundTimelineBakerPlugin.SurroundMatchFov,
                        L10n.T("option.surroundFov"));

                    GUILayout.Label(L10n.T("hint.surround"));
                }
            }
        }

        void DrawOutput()
        {
            GUILayout.Label(L10n.T("label.output"));

            if (string.IsNullOrEmpty(_directoryText))
            {
                _directoryText = SoundTimelineBakerPlugin.DefaultOutputDirectory;
            }

            GUILayout.BeginHorizontal();
            _directoryText = GUILayout.TextField(_directoryText);
            if (GUILayout.Button(L10n.T("btn.openFolder"), GUILayout.Width(110f)))
            {
                OpenFolder();
            }

            GUILayout.EndHorizontal();

            // 文件名在导出那一刻才生成，这里不能显示真实时间戳（每帧都会变）。
            GUILayout.Label(L10n.T("label.filename") + ": " + L10n.T("label.filenameRule"));
        }

        void DrawActions(BakeSession session)
        {
            GUILayout.BeginHorizontal();

            bool running = session.IsRunning;
            GUI.enabled = !running;

            if (GUILayout.Button(L10n.T("btn.start"), GUILayout.Height(26f)))
            {
                BakeRequest request = BuildRequest();
                _plugin.BeginBake(request);
            }

            GUI.enabled = running;

            if (GUILayout.Button(L10n.T("btn.stop"), GUILayout.Height(26f)))
            {
                _plugin.StopBake();
            }

            GUI.enabled = true;
            GUILayout.EndHorizontal();
        }

        void DrawStats(BakeSession session)
        {
            GUILayout.Label(L10n.Format("stats.targets", session.TargetCount));
            GUILayout.Label(L10n.Format("stats.controlled", session.ControlledCount));
            GUILayout.Label(L10n.Format("stats.instances", session.InstanceCount));

            if (session.CaptureFrameCount > 0)
            {
                GUILayout.Label(L10n.Format("stats.captureFrames", session.CaptureFrameCount));
            }

            GUILayout.Label(L10n.Format("stats.duration", session.TotalSeconds));

            if (session.ClockClamped)
            {
                GUILayout.Label(L10n.T("warn.clockClamped"));
            }
        }

        BakeRequest BuildRequest()
        {
            BakeRequest request = new BakeRequest();
            request.StartTime = _plugin.RangeStart;
            request.EndTime = _plugin.RangeEnd;
            request.Channels = ChannelFromIndex(_plugin.ChannelsIndex);
            request.SampleRate = SampleRateFromIndex(_plugin.SampleRateIndex);
            request.MuteGame = _plugin.MuteGame;
            request.IncludeUncontrolled = _plugin.IncludeUncontrolled;
            request.Attenuation = (AttenuationMode)_plugin.AttenuationIndex;
            request.Source = (BakeSource)_plugin.SourceIndex;
            request.OutputDirectory = string.IsNullOrEmpty(_directoryText)
                ? SoundTimelineBakerPlugin.DefaultOutputDirectory
                : _directoryText;
            request.SilenceDuringCapture = SoundTimelineBakerPlugin.SilenceDuringCapture;
            request.CaptureSampleHz = SoundTimelineBakerPlugin.CaptureSampleHz;
            request.StereoPan = SoundTimelineBakerPlugin.StereoPan;
            request.SurroundSpread = SoundTimelineBakerPlugin.SurroundSpread && _plugin.ChannelsIndex > 0;
            request.SurroundMatchFov = SoundTimelineBakerPlugin.SurroundMatchFov;
            request.SurroundFocus = SoundTimelineBakerPlugin.SurroundFocus;
            request.MaxCacheBytes = _plugin.MaxCacheBytes;
            return request;
        }

        public static ChannelMode ChannelFromIndex(int index)
        {
            switch (index)
            {
                case 1: return ChannelMode.Surround51;
                case 2: return ChannelMode.Surround71;
                default: return ChannelMode.Stereo;
            }
        }

        public static int IndexFromChannel(ChannelMode channels)
        {
            switch (channels)
            {
                case ChannelMode.Surround51: return 1;
                case ChannelMode.Surround71: return 2;
                default: return 0;
            }
        }

        public static int SampleRateFromIndex(int index)
        {
            switch (index)
            {
                case 0: return 44100;
                case 2: return 96000;
                default: return 48000;
            }
        }

        public static int IndexFromSampleRate(int rate)
        {
            switch (rate)
            {
                case 44100: return 0;
                case 96000: return 2;
                default: return 1;
            }
        }

        void OpenFolder()
        {
            try
            {
                string folder = string.IsNullOrEmpty(_directoryText)
                    ? SoundTimelineBakerPlugin.DefaultOutputDirectory
                    : _directoryText;

                if (string.IsNullOrEmpty(folder))
                {
                    return;
                }

                if (!Directory.Exists(folder))
                {
                    Directory.CreateDirectory(folder);
                }

                Application.OpenURL(new Uri(folder).AbsoluteUri);
            }
            catch (Exception e)
            {
                SoundTimelineBakerPlugin.Log.LogWarning("Could not open the output folder: " + e.Message);
            }
        }

        /// <summary>惰性构建一次标签数组（语言在 Init 之后固定，不会中途切换）。</summary>
        string[] LocLabels(ref string[] cache, string[] keys)
        {
            if (cache == null)
            {
                string[] built = new string[keys.Length];
                for (int i = 0; i < keys.Length; i++)
                {
                    built[i] = L10n.T(keys[i]);
                }

                cache = built;
            }

            return cache;
        }

        void EnsureFont()
        {
            if (_font != null)
            {
                if (GUI.skin.font != _font)
                {
                    GUI.skin.font = _font;
                }

                return;
            }

            try
            {
                _font = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Microsoft JhengHei", "Arial Unicode MS", "Arial" },
                    14);
            }
            catch (Exception)
            {
                _font = null;
            }

            if (_font != null)
            {
                GUI.skin.font = _font;
            }

            _centered = new GUIStyle(GUI.skin.label);
            _centered.alignment = TextAnchor.MiddleCenter;
            if (_font != null)
            {
                _centered.font = _font;
            }
        }

        static GUIStyle Centered
        {
            get { return _centered; }
        }
    }
}