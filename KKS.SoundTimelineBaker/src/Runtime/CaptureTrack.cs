using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 一个采集帧上的相机状态。合成的 3D 完全靠它，导出与游戏音频输出无关。
    /// </summary>
    internal struct CameraState
    {
        public Vector3 Position;
        public Quaternion Rotation;

        /// <summary>垂直 FOV（度），Camera.fieldOfView 的原值。</summary>
        public float VerticalFov;

        /// <summary>宽高比，width / height。</summary>
        public float Aspect;

        /// <summary>false 表示这一帧没解析到相机；SpatialMixer 会按方位 0°、跳过 FOV 映射处理。</summary>
        public bool Valid;

        public static CameraState FromCamera(Camera camera)
        {
            CameraState state = new CameraState();
            state.Rotation = Quaternion.identity;
            state.Aspect = 1f;

            if (camera == null)
            {
                return state;
            }

            Transform transform = camera.transform;
            state.Position = transform.position;
            state.Rotation = transform.rotation;
            state.VerticalFov = camera.fieldOfView;
            state.Aspect = camera.aspect;
            state.Valid = true;
            return state;
        }

        public static CameraState Lerp(CameraState a, CameraState b, float t)
        {
            // 一侧无效时不要和 0 位置做插值，直接用有效的那一侧。
            if (!a.Valid)
            {
                return b;
            }

            if (!b.Valid)
            {
                return a;
            }

            if (t < 0f)
            {
                t = 0f;
            }
            else if (t > 1f)
            {
                t = 1f;
            }

            CameraState state = new CameraState();
            state.Position = Vector3.Lerp(a.Position, b.Position, t);
            state.Rotation = Quaternion.Slerp(a.Rotation, b.Rotation, t);
            state.VerticalFov = Mathf.Lerp(a.VerticalFov, b.VerticalFov, t);
            state.Aspect = a.Aspect > 0f && b.Aspect > 0f ? Mathf.Lerp(a.Aspect, b.Aspect, t) : a.Aspect;
            state.Valid = true;
            return state;
        }
    }

    /// <summary>
    /// 采集段的产物：相机帧序列 + 每个目标的声源位置样本序列。
    ///
    /// 求值契约（施工文档 §6.2，与 BakeMixer 的段内插值配套）：
    ///  - FrameTime / IndexAtOrBefore 允许时间戳相等（dspTime 按音频缓冲量化），相等时取最后一条；
    ///  - CameraAt 在相邻两帧之间 Lerp，越界钳到首/尾；
    ///  - TrySourceAt 在相邻两条位置样本之间**线性插值**，不外推；
    ///  - AddPosition 与「上一条已存样本」比较（不是上一帧），避免慢速漂移累积误差。
    /// </summary>
    internal sealed class CaptureTrack
    {
        /// <summary>位置去重阈值：1 mm。</summary>
        const float PositionEpsilonMeters = 0.001f;

        /// <summary>位置去重的最长间隔：即使完全没动，也至少每 0.5 秒落一条，
        /// 这样「静止很久后瞬移」最多只会被摊到 0.5 秒内。</summary>
        const double PositionMaxGapSeconds = 0.5;

        sealed class PositionTrack
        {
            public readonly List<double> Times = new List<double>(64);
            public readonly List<Vector3> Positions = new List<Vector3>(64);
        }

        readonly List<double> _frameTimes = new List<double>(256);
        readonly List<CameraState> _frames = new List<CameraState>(256);
        readonly Dictionary<int, PositionTrack> _positions = new Dictionary<int, PositionTrack>();

        public int FrameCount
        {
            get { return _frames.Count; }
        }

        public double FirstTime
        {
            get { return _frameTimes.Count > 0 ? _frameTimes[0] : 0.0; }
        }

        public double LastTime
        {
            get { return _frameTimes.Count > 0 ? _frameTimes[_frameTimes.Count - 1] : 0.0; }
        }

        public void Clear()
        {
            _frameTimes.Clear();
            _frames.Clear();
            _positions.Clear();
        }

        /// <summary>每帧一条（或按 SampleHz 抽帧），**不做去重**，允许时间相等。</summary>
        public void AddFrame(double time, CameraState camera)
        {
            if (time < 0.0)
            {
                time = 0.0;
            }

            // dspTime 单调，这里只是防御：二分查找要求时间戳非降。
            if (_frameTimes.Count > 0)
            {
                double last = _frameTimes[_frameTimes.Count - 1];
                if (time < last)
                {
                    time = last;
                }
            }

            _frameTimes.Add(time);
            _frames.Add(camera);
        }

        /// <summary>
        /// 追加一条位置样本。与**上一条已存样本**比较：位移 &gt; 1 mm 或时间差 &gt; 0.5 s 才追加。
        /// 严禁改成「与上一帧比较」——慢速漂移每帧 0.9 mm 时永远不落样本。
        /// </summary>
        public void AddPosition(double time, int dicKey, Vector3 position)
        {
            if (time < 0.0)
            {
                time = 0.0;
            }

            PositionTrack track;
            if (!_positions.TryGetValue(dicKey, out track))
            {
                track = new PositionTrack();
                _positions[dicKey] = track;
            }

            int count = track.Times.Count;
            if (count > 0)
            {
                double lastTime = track.Times[count - 1];

                // 时间倒退（理论上不会发生）时直接忽略，保证序列非降。
                if (time < lastTime)
                {
                    return;
                }

                Vector3 lastPosition = track.Positions[count - 1];
                float moved = (position - lastPosition).sqrMagnitude;
                if (moved <= PositionEpsilonMeters * PositionEpsilonMeters
                    && time - lastTime <= PositionMaxGapSeconds)
                {
                    return;
                }
            }

            track.Times.Add(time);
            track.Positions.Add(position);
        }

        /// <summary>第 i 条相机帧的时间戳；i 先钳到 [0, FrameCount-1]，空轨道返回 0.0。</summary>
        public double FrameTime(int index)
        {
            int count = _frameTimes.Count;
            if (count == 0)
            {
                return 0.0;
            }

            if (index < 0)
            {
                index = 0;
            }
            else if (index >= count)
            {
                index = count - 1;
            }

            return _frameTimes[index];
        }

        /// <summary>
        /// 最后一个满足 FrameTime(i) &lt;= time 的 i。
        /// 空轨道返回 -1（调用方必须处理）；time 早于第一帧时返回 0；时间戳相等取最后一条。
        /// </summary>
        public int IndexAtOrBefore(double time)
        {
            int count = _frameTimes.Count;
            if (count == 0)
            {
                return -1;
            }

            if (time < _frameTimes[0])
            {
                return 0;
            }

            int low = 0;
            int high = count - 1;
            int result = 0;

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                if (_frameTimes[mid] <= time)
                {
                    result = mid;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }

            return result;
        }

        public CameraState CameraAtFrame(int index)
        {
            int count = _frames.Count;
            if (count == 0)
            {
                CameraState empty = new CameraState();
                empty.Rotation = Quaternion.identity;
                empty.Aspect = 1f;
                return empty;
            }

            if (index < 0)
            {
                index = 0;
            }
            else if (index >= count)
            {
                index = count - 1;
            }

            return _frames[index];
        }

        public CameraState CameraAt(double time)
        {
            int index = IndexAtOrBefore(time);
            if (index < 0)
            {
                CameraState empty = new CameraState();
                empty.Rotation = Quaternion.identity;
                empty.Aspect = 1f;
                return empty;
            }

            int next = index + 1 < _frames.Count ? index + 1 : index;
            double t0 = _frameTimes[index];
            double t1 = _frameTimes[next];
            float k = t1 > t0 ? (float)((time - t0) / (t1 - t0)) : 0f;
            return CameraState.Lerp(_frames[index], _frames[next], k);
        }

        /// <summary>
        /// 目标在 time 时刻的声源位置。
        /// 没有样本 → false；早于第一条 / 晚于最后一条 → 钳到端点（不外推）；否则相邻两条线性插值。
        /// </summary>
        public bool TrySourceAt(int dicKey, double time, out Vector3 position)
        {
            position = Vector3.zero;

            PositionTrack track;
            if (!_positions.TryGetValue(dicKey, out track))
            {
                return false;
            }

            int count = track.Times.Count;
            if (count == 0)
            {
                return false;
            }

            if (time <= track.Times[0])
            {
                position = track.Positions[0];
                return true;
            }

            if (time >= track.Times[count - 1])
            {
                position = track.Positions[count - 1];
                return true;
            }

            int low = 0;
            int high = count - 1;
            int index = 0;

            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                if (track.Times[mid] <= time)
                {
                    index = mid;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }

            int next = index + 1 <= count - 1 ? index + 1 : index;
            double t0 = track.Times[index];
            double t1 = track.Times[next];
            float k = t1 > t0 ? (float)((time - t0) / (t1 - t0)) : 0f;
            position = Vector3.Lerp(track.Positions[index], track.Positions[next], k);
            return true;
        }
    }
}
