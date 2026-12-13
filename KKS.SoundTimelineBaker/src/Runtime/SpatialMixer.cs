using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 3D 声像与距离衰减的唯一实现。① 关键帧解算与 ② 采集合成**共用**这一份规则，
    /// 这样「起点一帧」与「逐帧序列」不会分叉出两种听感。
    ///
    /// 规则：
    ///  - 方位：Quaternion.Inverse(camera.Rotation) * (source - camera.Position)，az = atan2(x, z)；
    ///  - FOV 映射（SurroundMatchFov）：画面水平边缘落在 ±30°，按半水平角线性压缩并钳到 ±180°；
    ///  - 2.0：mono 且 StereoPan 开启时按平衡式 gL = sqrt(1-pan)、gR = sqrt(1+pan)，pan = sin(az)，
    ///    正前方 1.0/1.0；stereo 源不 pan（它自带左右信息）；StereoPan 关闭时等幅 L/R；
    ///  - 5.1/7.1：SurroundSpread 开启且 mono 时按 SurroundPanner 的等功率权重摊开，其余情况只写前两个声道；
    ///  - LFE 恒 0；
    ///  - 距离：按 AttenuationMode 每帧重算（None 时恒 1）。
    ///
    /// 热路径（混音块的每一段）不允许分配：结果写进调用方给的 gains 数组。
    /// </summary>
    internal static class SpatialMixer
    {
        const float TwoPiOver360 = Mathf.Deg2Rad;

        /// <summary>距离衰减系数，不含音量。None 时恒 1。</summary>
        public static float AttenuationFactor(SpatialSource source, float distance, AttenuationMode mode)
        {
            if (mode == AttenuationMode.None)
            {
                return 1f;
            }

            bool linear;
            if (mode == AttenuationMode.Linear)
            {
                linear = true;
            }
            else if (mode == AttenuationMode.Logarithmic)
            {
                linear = false;
            }
            else
            {
                // Component：按目标自己的 DecayType。
                linear = source.LinearRolloff;
            }

            float min = Mathf.Max(0.0001f, source.MinDistance);
            float max = source.MaxDistance;

            if (distance <= min)
            {
                return 1f;
            }

            if (linear)
            {
                if (max <= min)
                {
                    return 1f;
                }

                if (distance >= max)
                {
                    return 0f;
                }

                return (max - distance) / (max - min);
            }

            return Mathf.Clamp01(min / Mathf.Max(distance, 0.0001f));
        }

        /// <summary>目标方位角（度，正前方 0、右为正，-180..180）。相机无效时返回 0。</summary>
        public static float AzimuthDegrees(CameraState camera, Vector3 sourcePosition)
        {
            if (!camera.Valid)
            {
                return 0f;
            }

            Vector3 direction = sourcePosition - camera.Position;
            if (direction.sqrMagnitude < 1e-8f)
            {
                return 0f;
            }

            Vector3 local = Quaternion.Inverse(camera.Rotation) * direction;

            // local.x = 右，local.z = 前；俯仰不参与水平分布。
            return Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
        }

        /// <summary>FOV 映射。相机无效或 FOV/aspect 不合法时原样返回。</summary>
        public static float MapAzimuthToFov(CameraState camera, float azimuthDegrees)
        {
            if (!camera.Valid || camera.VerticalFov <= 0f || camera.Aspect <= 0f)
            {
                return azimuthDegrees;
            }

            float halfVertical = camera.VerticalFov * 0.5f * TwoPiOver360;
            float halfHorizontal = Mathf.Atan(Mathf.Tan(halfVertical) * camera.Aspect) * Mathf.Rad2Deg;
            if (halfHorizontal <= 0.01f)
            {
                return azimuthDegrees;
            }

            return Mathf.Clamp(azimuthDegrees / halfHorizontal * 30f, -180f, 180f);
        }

        /// <summary>
        /// 把某个声源在某个相机状态下的各声道增益写进 gains。
        /// gains 长度必须 &gt;= 输出声道数；不分配。
        /// </summary>
        public static void Evaluate(
            CameraState camera,
            Vector3 sourcePosition,
            SpatialSource source,
            BakeRequest request,
            float[] gains)
        {
            if (gains == null)
            {
                return;
            }

            int channels = request.ChannelCount;
            if (channels <= 0 || gains.Length < channels)
            {
                return;
            }

            for (int i = 0; i < channels; i++)
            {
                gains[i] = 0f;
            }

            // 没有相机就没有距离信息：不衰减，方位按 0°。
            float distance = camera.Valid ? Vector3.Distance(camera.Position, sourcePosition) : 0f;
            float amplitude = source.Volume * AttenuationFactor(source, distance, request.Attenuation);

            float azimuth = AzimuthDegrees(camera, sourcePosition);
            if (request.SurroundMatchFov)
            {
                azimuth = MapAzimuthToFov(camera, azimuth);
            }

            if (channels <= 2)
            {
                if (source.StereoClip || !request.StereoPan)
                {
                    // 单声道也不 pan：等幅写 L/R（1.0 行为，① 的既有输出）。
                    gains[0] = amplitude;
                    if (channels > 1)
                    {
                        gains[1] = amplitude;
                    }

                    return;
                }

                // 平衡式 pan：正前方 pan = 0 → 1.0 / 1.0，与既有输出逐样本一致。
                float pan = Mathf.Clamp(Mathf.Sin(azimuth * Mathf.Deg2Rad), -1f, 1f);
                gains[0] = Mathf.Sqrt(1f - pan) * amplitude;
                if (channels > 1)
                {
                    gains[1] = Mathf.Sqrt(1f + pan) * amplitude;
                }

                return;
            }

            if (!request.SurroundSpread || source.StereoClip)
            {
                // 立体声素材自带左右信息；未开启环绕展开时也只写 L/R。
                gains[0] = amplitude;
                gains[1] = amplitude;
                return;
            }

            if (!SurroundPanner.ComputeInto(channels, azimuth, request.SurroundFocus, gains))
            {
                gains[0] = amplitude;
                gains[1] = amplitude;
                return;
            }

            for (int i = 0; i < channels; i++)
            {
                gains[i] *= amplitude;
            }
        }
    }
}
