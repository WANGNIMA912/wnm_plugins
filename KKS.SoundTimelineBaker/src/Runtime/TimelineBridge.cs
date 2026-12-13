using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Studio;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// Timeline 插件桥接。
    ///
    /// 编译期引用 lib/Timeline.dll，所以下面这些强类型调用会被编译器校验——
    /// 换 Timeline 版本时 API 漂移会直接编译失败，而不是运行时静默降级。
    /// 运行时则全部走「先 Probe 再调用」：Probe 只用字符串反射去找
    /// Timeline.Timeline，找不到就把 Available 置 false，此后所有访问器都
    /// 直接返回默认值。标了 NoInlining 的方法只有在 Available 为 true 时才会
    /// 被调用，Mono 的懒 JIT 不会提前解析 Timeline 类型，因此玩家没装
    /// Timeline 时插件仍能正常加载（只是退化成「没有时间轴可用」）。
    /// </summary>
    internal static class TimelineBridge
    {
        public const string PluginGuid = "com.joan6694.illusionplugins.timeline";

        const BindingFlags StaticPublic = BindingFlags.Public | BindingFlags.Static;

        static bool _probed;
        static bool _available;

        public static string UnavailableReason { get; private set; }

        public static bool Available
        {
            get
            {
                Probe();
                return _available;
            }
        }

        public static void Probe()
        {
            if (_probed)
            {
                return;
            }

            _probed = true;

            try
            {
                Type type = ResolveType("Timeline.Timeline");
                if (type == null)
                {
                    UnavailableReason = "Timeline plugin assembly is not loaded";
                    return;
                }

                string missing = null;

                if (type.GetProperty("playbackTime", StaticPublic) == null)
                {
                    missing = "Timeline.playbackTime";
                }
                else if (type.GetProperty("duration", StaticPublic) == null)
                {
                    missing = "Timeline.duration";
                }
                else if (type.GetProperty("isPlaying", StaticPublic) == null)
                {
                    missing = "Timeline.isPlaying";
                }
                else if (type.GetMethod("Play", StaticPublic, null, Type.EmptyTypes, null) == null)
                {
                    missing = "Timeline.Play()";
                }
                else if (type.GetMethod("Pause", StaticPublic, null, Type.EmptyTypes, null) == null)
                {
                    missing = "Timeline.Pause()";
                }
                else if (type.GetMethod("Seek", StaticPublic, null, new[] { typeof(float) }, null) == null)
                {
                    missing = "Timeline.Seek(float)";
                }
                else if (type.GetMethod("GetAllInterpolables", StaticPublic, null, new[] { typeof(bool) }, null) == null)
                {
                    missing = "Timeline.GetAllInterpolables(bool)";
                }

                if (missing != null)
                {
                    UnavailableReason = "Timeline API mismatch, missing " + missing;
                    return;
                }

                if (ResolveType("Timeline.Interpolable") == null)
                {
                    UnavailableReason = "Timeline API mismatch, missing Timeline.Interpolable";
                    return;
                }

                _available = true;
            }
            catch (Exception e)
            {
                UnavailableReason = "Timeline probe failed: " + e.Message;
            }
        }

        static Type ResolveType(string fullName)
        {
            Type type = Type.GetType(fullName + ", Timeline", false);
            if (type != null)
            {
                return type;
            }

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                type = assemblies[i].GetType(fullName, false);
                if (type != null)
                {
                    return type;
                }
            }

            return null;
        }

        // ---- 状态读取 ------------------------------------------------------

        public static float GetDuration()
        {
            if (!Available)
            {
                return 0f;
            }

            try
            {
                return GetDurationCore();
            }
            catch (Exception e)
            {
                Fail("read duration", e);
                return 0f;
            }
        }

        public static float GetPlaybackTime()
        {
            if (!Available)
            {
                return 0f;
            }

            try
            {
                return GetPlaybackTimeCore();
            }
            catch (Exception e)
            {
                Fail("read playbackTime", e);
                return 0f;
            }
        }

        public static bool GetIsPlaying()
        {
            if (!Available)
            {
                return false;
            }

            try
            {
                return GetIsPlayingCore();
            }
            catch (Exception e)
            {
                Fail("read isPlaying", e);
                return false;
            }
        }

        // ---- 播放控制 ------------------------------------------------------

        public static void Play()
        {
            if (!Available)
            {
                return;
            }

            try
            {
                PlayCore();
            }
            catch (Exception e)
            {
                Fail("Play", e);
            }
        }

        public static void Pause()
        {
            if (!Available)
            {
                return;
            }

            try
            {
                PauseCore();
            }
            catch (Exception e)
            {
                Fail("Pause", e);
            }
        }

        public static void Stop()
        {
            if (!Available)
            {
                return;
            }

            try
            {
                StopCore();
            }
            catch (Exception e)
            {
                Fail("Stop", e);
            }
        }

        public static void Seek(float time)
        {
            if (!Available)
            {
                return;
            }

            try
            {
                SeekCore(time);
            }
            catch (Exception e)
            {
                Fail("Seek", e);
            }
        }

        public static void SetPlaying(bool playing)
        {
            if (!Available)
            {
                return;
            }

            try
            {
                SetPlayingCore(playing);
            }
            catch (Exception e)
            {
                Fail("set isPlaying", e);
            }
        }

        /// <summary>
        /// Seek 到指定时刻并保证真的应用了一次插值。
        /// Timeline.SeekPlaybackTime 里有 <c>if (t != _playbackTime)</c> 短路，
        /// 目标时间和当前时间恰好相同时什么都不会发生——先 Seek 到旁边再 Seek 回来。
        /// </summary>
        public static void SeekAndApply(float time)
        {
            if (!Available)
            {
                return;
            }

            float duration = GetDuration();
            float eps = 1f / 2048f;
            float target = time;
            if (duration > 0f)
            {
                if (target > duration - eps)
                {
                    target = duration - eps;
                }
            }

            if (target < 0f)
            {
                target = 0f;
            }

            float before = GetPlaybackTime();
            if (Math.Abs(before - target) > 1e-6f)
            {
                Seek(target);
                return;
            }

            float detour = target + eps;
            if (duration > 0f && detour > duration)
            {
                detour = target - eps;
            }

            Seek(detour);
            Seek(target);
        }

        // ---- 关键帧 --------------------------------------------------------

        /// <summary>
        /// 一次性把「受 objectEnabled 控制的物品」全部读出来。
        /// 返回的是中性结构，调用方不需要引用 Timeline 的任何类型。
        /// </summary>
        public static Dictionary<ObjectCtrlInfo, List<BoolKey>> ReadObjectEnabledMap()
        {
            Dictionary<ObjectCtrlInfo, List<BoolKey>> map = new Dictionary<ObjectCtrlInfo, List<BoolKey>>();
            if (!Available)
            {
                return map;
            }

            try
            {
                ReadObjectEnabledMapCore(map);
            }
            catch (Exception e)
            {
                Fail("read objectEnabled interpolables", e);
            }

            return map;
        }

        public static List<ScaleKey> ReadTimeScaleTrack()
        {
            List<ScaleKey> keys = null;
            if (!Available)
            {
                return keys;
            }

            try
            {
                keys = ReadTimeScaleTrackCore();
            }
            catch (Exception e)
            {
                Fail("read timeScale interpolable", e);
            }

            return keys;
        }

        static void Fail(string what, Exception e)
        {
            _available = false;

            // 允许下一次 Start 重新探测：一次瞬时异常（例如烘培途中换场景）不该
            // 让整个游戏会话都失去关键帧模式。
            _probed = false;
            UnavailableReason = "Timeline call failed during " + what + ": " + e.Message;
        }

        // ---- 强类型实现（只在 Available 为 true 之后才会被 JIT）-----------

        [MethodImpl(MethodImplOptions.NoInlining)]
        static float GetDurationCore()
        {
            return Timeline.Timeline.duration;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static float GetPlaybackTimeCore()
        {
            return Timeline.Timeline.playbackTime;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool GetIsPlayingCore()
        {
            return Timeline.Timeline.isPlaying;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void PlayCore()
        {
            Timeline.Timeline.Play();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void PauseCore()
        {
            Timeline.Timeline.Pause();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void StopCore()
        {
            Timeline.Timeline.Stop();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeekCore(float time)
        {
            Timeline.Timeline.Seek(time);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SetPlayingCore(bool playing)
        {
            Timeline.Timeline.isPlaying = playing;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ReadObjectEnabledMapCore(Dictionary<ObjectCtrlInfo, List<BoolKey>> map)
        {
            foreach (Timeline.Interpolable interpolable in Timeline.Timeline.GetAllInterpolables(true))
            {
                if (interpolable == null)
                {
                    continue;
                }

                if (interpolable.id != "objectEnabled" || !interpolable.canInterpolateBefore)
                {
                    continue;
                }

                ObjectCtrlInfo oci = interpolable.oci;
                if (oci == null)
                {
                    continue;
                }

                List<BoolKey> keys = new List<BoolKey>(interpolable.keyframes.Count);
                foreach (KeyValuePair<float, Timeline.Keyframe> pair in interpolable.keyframes)
                {
                    if (pair.Value == null)
                    {
                        continue;
                    }

                    object value = pair.Value.value;
                    if (!(value is bool))
                    {
                        continue;
                    }

                    BoolKey key = new BoolKey();
                    key.Time = pair.Key;
                    key.Value = (bool)value;
                    keys.Add(key);
                }

                if (keys.Count > 0)
                {
                    map[oci] = keys;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static List<ScaleKey> ReadTimeScaleTrackCore()
        {
            foreach (Timeline.Interpolable interpolable in Timeline.Timeline.GetAllInterpolables(true))
            {
                if (interpolable == null)
                {
                    continue;
                }

                if (interpolable.id != "timeScale" || !interpolable.canInterpolateBefore)
                {
                    continue;
                }

                if (interpolable.oci != null)
                {
                    continue;
                }

                List<ScaleKey> keys = new List<ScaleKey>(interpolable.keyframes.Count);
                foreach (KeyValuePair<float, Timeline.Keyframe> pair in interpolable.keyframes)
                {
                    if (pair.Value == null)
                    {
                        continue;
                    }

                    object value = pair.Value.value;
                    if (value == null)
                    {
                        continue;
                    }

                    ScaleKey key = new ScaleKey();
                    key.Time = pair.Key;
                    key.Value = Convert.ToSingle(value);
                    key.Curve = pair.Value.curve;
                    keys.Add(key);
                }

                return keys;
            }

            return null;
        }
    }
}