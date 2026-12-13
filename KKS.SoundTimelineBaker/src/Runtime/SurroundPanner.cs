using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 环绕展开的声道权重表：把单声道声源按「相对听者的方位角」分配到 5.1 / 7.1 的对应声道。
    ///
    /// 声道顺序按 Microsoft 的 WAV 约定：
    ///   5.1 = FL FR FC LFE BL BR
    ///   7.1 = FL FR FC LFE BL BR SL SR
    ///
    /// 每个声道按 cos(Δ)^focus 取权重，再按等功率归一化，
    /// 所以移动声源扫过时会平滑滑动而不是跳变。|Δ| &gt;= 90° 归零。
    /// LFE 恒为 0：它是效果声道，不该被自动塞人声/环境音。
    ///
    /// 本类只负责「方位角 → 声道权重」；方位怎么算、要不要 pan、
    /// 距离衰减怎么叠加，全部在 SpatialMixer 里统一处理。
    /// 2.0 的 pan **不**走这里（旧 Compute 的 channels &lt;= 2 分支是等功率 0.7071，会整体掉 3 dB）。
    /// </summary>
    internal static class SurroundPanner
    {
        // 5.1 各声道中心角（NaN = LFE，不参与分配）
        static readonly float[] Angles51 = { -30f, 30f, 0f, float.NaN, -110f, 110f };

        // 7.1 各声道中心角
        static readonly float[] Angles71 = { -30f, 30f, 0f, float.NaN, -150f, 150f, -90f, 90f };

        /// <summary>
        /// 把等功率权重写进 destination 的前 channels 个槽位（不分配）。
        /// 布局不认识（channels &lt; 3 或不是 6/8）时返回 false，destination 保持原样。
        /// </summary>
        public static bool ComputeInto(int channels, float azimuthDegrees, float focus, float[] destination)
        {
            if (destination == null || channels < 3 || destination.Length < channels)
            {
                return false;
            }

            float[] angles = channels == 6 ? Angles51 : (channels == 8 ? Angles71 : null);
            if (angles == null)
            {
                return false;
            }

            if (focus < 1f)
            {
                focus = 1f;
            }

            for (int i = 0; i < channels; i++)
            {
                destination[i] = 0f;
            }

            double sumSquares = 0.0;

            for (int i = 0; i < channels; i++)
            {
                float center = angles[i];
                if (float.IsNaN(center))
                {
                    continue;
                }

                float delta = Mathf.Abs(Mathf.DeltaAngle(azimuthDegrees, center));
                if (delta >= 90f)
                {
                    continue;
                }

                float weight = Mathf.Cos(delta * Mathf.Deg2Rad);
                if (weight <= 0f)
                {
                    continue;
                }

                weight = Mathf.Pow(weight, focus);
                destination[i] = weight;
                sumSquares += (double)weight * weight;
            }

            if (sumSquares > 1e-9)
            {
                float inverse = 1f / Mathf.Sqrt((float)sumSquares);
                for (int i = 0; i < channels; i++)
                {
                    destination[i] *= inverse;
                }
            }

            return true;
        }
    }
}
