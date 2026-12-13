using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 「时间轴秒」→「真实秒」的映射。
    ///
    /// Timeline 播放时，timeScale 插值器每帧把 Time.timeScale 写成曲线值，
    /// 而 playbackTime 是 (Time.time - _startTime) % duration，所以
    ///     dt_real = dt_timeline / timeScale(t)
    ///     F(t)    = ∫0..t dt' / timeScale(t')
    ///
    /// 分段规则严格照抄 Timeline.Interpolate 的取帧语义：
    ///   - t 早于第一个关键帧 → 用第一个关键帧的值（常数外推）
    ///   - 段内 → 用左关键帧的 AnimationCurve 做缓动
    ///   - 最后一个关键帧之后 → 仍然朝「下一个关键帧」插值，哪怕它落在 duration 外面
    ///     （Timeline 的 duration 可以随时改小，残留在外面的关键帧依然影响区间内的曲线）
    ///
    /// 没有 timeScale 轨道时，播放速度就是全局 Time.timeScale（Timeline 的 Speed 框写的就是它），
    /// 所以常量模式也要除以这个值，否则 Speed=0.5 时导出时长会差一倍。
    /// </summary>
    internal sealed class TimelineClock
    {
        /// <summary>timeScale 低于这个值就按这个值算，避免 1/0 把时长算成无穷。</summary>
        const float MinTimeScale = 0.01f;

        const int SamplesPerSecond = 64;
        const int MinSamples = 8;
        const int MaxSamples = 4096;

        struct Segment
        {
            public float T0;
            public float T1;
            public float V0;
            public float V1;
            public AnimationCurve Curve;
            public bool Constant;
        }

        readonly List<Segment> _segments;
        readonly float _duration;
        readonly float _constantScale;

        TimelineClock(List<Segment> segments, float duration, bool clamped, float constantScale)
        {
            _segments = segments;
            _duration = duration;
            _constantScale = constantScale > 0f ? constantScale : 1f;
            Clamped = clamped;
        }

        /// <summary>曾经把低于 MinTimeScale 的值钳上来过，导出的时长会偏短。</summary>
        public bool Clamped { get; private set; }

        /// <summary>恒定速率的时钟（没有 timeScale 轨道时）。</summary>
        public static TimelineClock CreateConstant(float duration, float timeScale, out bool clamped)
        {
            clamped = false;
            float scale = timeScale;

            if (scale < MinTimeScale)
            {
                scale = MinTimeScale;
                clamped = true;
            }

            if (duration <= 0f)
            {
                duration = 0.0001f;
            }

            return new TimelineClock(null, duration, clamped, scale);
        }

        public static TimelineClock Create(float duration, List<ScaleKey> keys, float fallbackScale)
        {
            if (duration <= 0f)
            {
                duration = 0.0001f;
            }

            if (keys == null || keys.Count == 0)
            {
                bool clampedConstant;
                return CreateConstant(duration, fallbackScale, out clampedConstant);
            }

            // usable = duration 以内的关键帧；boundary = 其后第一个关键帧（可能不存在）。
            List<ScaleKey> usable = new List<ScaleKey>(keys.Count);
            ScaleKey? boundary = null;

            for (int i = 0; i < keys.Count; i++)
            {
                ScaleKey key = keys[i];
                if (key.Time < 0f)
                {
                    continue;
                }

                if (key.Time <= duration)
                {
                    usable.Add(key);
                }
                else if (boundary == null)
                {
                    boundary = key;
                }
            }

            if (usable.Count == 0)
            {
                // 所有关键帧都在 duration 之后：Timeline 会用第一个关键帧做常数外推。
                bool clampedHead = false;
                float headValue = keys[0].Value;
                if (headValue < MinTimeScale)
                {
                    headValue = MinTimeScale;
                    clampedHead = true;
                }

                List<Segment> headOnly = new List<Segment>();
                Segment only = new Segment();
                only.T0 = 0f;
                only.T1 = duration;
                only.V0 = headValue;
                only.V1 = headValue;
                only.Curve = null;
                only.Constant = true;
                headOnly.Add(only);

                return new TimelineClock(headOnly, duration, clampedHead, 1f);
            }

            List<Segment> segments = new List<Segment>();
            bool clamped = false;

            // 首段：t < k0 时 Timeline 把第一个关键帧的值当常数写进 Time.timeScale。
            Segment head = new Segment();
            head.T0 = 0f;
            head.T1 = usable[0].Time;
            head.V0 = usable[0].Value;
            head.V1 = usable[0].Value;
            head.Curve = null;
            head.Constant = true;

            if (head.T1 > head.T0)
            {
                if (head.V0 < MinTimeScale)
                {
                    head.V0 = MinTimeScale;
                    head.V1 = MinTimeScale;
                    clamped = true;
                }

                segments.Add(head);
            }

            for (int i = 0; i < usable.Count - 1; i++)
            {
                Segment seg = new Segment();
                seg.T0 = usable[i].Time;
                seg.T1 = usable[i + 1].Time;
                seg.V0 = usable[i].Value;
                seg.V1 = usable[i + 1].Value;
                seg.Curve = usable[i].Curve;
                // 注意不要因为 Curve 为 null 就当常数：ValueAt 里 null 曲线走线性插值，
                // 判成常数会让 timeScale 完全不动。
                seg.Constant = Math.Abs(seg.V1 - seg.V0) < 1e-6f;

                if (seg.T1 - seg.T0 < 1e-6f)
                {
                    continue;
                }

                if (seg.V0 < MinTimeScale)
                {
                    seg.V0 = MinTimeScale;
                    clamped = true;
                }

                if (seg.V1 < MinTimeScale)
                {
                    seg.V1 = MinTimeScale;
                    clamped = true;
                }

                segments.Add(seg);
            }

            ScaleKey last = usable[usable.Count - 1];

            if (boundary.HasValue && boundary.Value.Time > last.Time + 1e-6f)
            {
                // 尾段仍然朝 duration 之外的那个关键帧插值——Timeline 就是这么播的。
                Segment tail = new Segment();
                tail.T0 = last.Time;
                tail.T1 = boundary.Value.Time;
                tail.V0 = last.Value;
                tail.V1 = boundary.Value.Value;
                tail.Curve = last.Curve;
                tail.Constant = Math.Abs(tail.V1 - tail.V0) < 1e-6f;

                if (tail.V0 < MinTimeScale)
                {
                    tail.V0 = MinTimeScale;
                    clamped = true;
                }

                if (tail.V1 < MinTimeScale)
                {
                    tail.V1 = MinTimeScale;
                    clamped = true;
                }

                segments.Add(tail);
            }
            else
            {
                Segment tail = new Segment();
                tail.T0 = last.Time;
                tail.T1 = duration;
                tail.V0 = last.Value;
                tail.V1 = last.Value;
                tail.Curve = null;
                tail.Constant = true;

                if (tail.T1 - tail.T0 > 1e-6f)
                {
                    if (tail.V0 < MinTimeScale)
                    {
                        tail.V0 = MinTimeScale;
                        tail.V1 = MinTimeScale;
                        clamped = true;
                    }

                    segments.Add(tail);
                }
            }

            if (segments.Count == 0)
            {
                bool clampedEmpty;
                return CreateConstant(duration, fallbackScale, out clampedEmpty);
            }

            return new TimelineClock(segments, duration, clamped, 1f);
        }

        /// <summary>时间轴时间 → 从 0 开始累计的真实秒。</summary>
        public double RealTimeAt(float timelineSeconds)
        {
            float t = timelineSeconds;
            if (t <= 0f)
            {
                return 0.0;
            }

            if (t > _duration)
            {
                t = _duration;
            }

            if (_segments == null)
            {
                return t / (double)_constantScale;
            }

            double total = 0.0;
            for (int i = 0; i < _segments.Count; i++)
            {
                Segment seg = _segments[i];
                if (seg.T0 >= t)
                {
                    break;
                }

                float a = seg.T0;
                float b = seg.T1 < t ? seg.T1 : t;
                if (b <= a)
                {
                    continue;
                }

                total += Integrate(seg, a, b);
            }

            return total;
        }

        /// <summary>区间 [from, to] 的真实时长。</summary>
        public double DurationBetween(float from, float to)
        {
            double span = RealTimeAt(to) - RealTimeAt(from);
            return span > 0.0 ? span : 0.0;
        }

        double Integrate(Segment seg, float a, float b)
        {
            float len = b - a;
            if (len <= 0f)
            {
                return 0.0;
            }

            if (seg.Constant)
            {
                float constant = seg.V0;
                if (constant < MinTimeScale)
                {
                    constant = MinTimeScale;
                }

                return len / (double)constant;
            }

            int samples = Mathf.Clamp(Mathf.CeilToInt(len * SamplesPerSecond), MinSamples, MaxSamples);
            if ((samples & 1) == 1)
            {
                samples = Mathf.Min(MaxSamples, samples + 1);
            }

            double h = len / (double)samples;
            double sum = 0.0;

            for (int i = 0; i <= samples; i++)
            {
                float tau = a + (float)(i * h);
                double value = ValueAt(seg, tau);
                if (value < MinTimeScale)
                {
                    value = MinTimeScale;
                }

                double weight = 1.0;
                if (i != 0 && i != samples)
                {
                    weight = (i & 1) == 0 ? 2.0 : 4.0;
                }

                sum += weight / value;
            }

            return sum * h / 3.0;
        }

        float ValueAt(Segment seg, float t)
        {
            if (seg.Constant || seg.T1 <= seg.T0)
            {
                return seg.V0;
            }

            float normalized = (t - seg.T0) / (seg.T1 - seg.T0);
            if (normalized < 0f)
            {
                normalized = 0f;
            }
            else if (normalized > 1f)
            {
                normalized = 1f;
            }

            float eased = seg.Curve != null ? seg.Curve.Evaluate(normalized) : normalized;
            return seg.V0 + eased * (seg.V1 - seg.V0);
        }
    }
}