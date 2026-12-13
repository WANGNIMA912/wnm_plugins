using System.Collections.Generic;
using Studio;
using Studio.Sound;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>输出声道布局。数值就是 WAV 里的声道数。</summary>
    public enum ChannelMode
    {
        Stereo = 2,
        Surround51 = 6,
        Surround71 = 8
    }

    /// <summary>active 状态从哪里来。</summary>
    public enum BakeSource
    {
        /// <summary>直接读 Timeline 的 objectEnabled / timeScale 关键帧解算，不播放、不改场景。</summary>
        TimelineKeyframes = 0,

        /// <summary>真的播放一遍 Timeline，每帧采样相机与 seComponent.enabled/位置，再离线合成。
        /// 不隐藏物品、不抓 DSP；导出结果与游戏音频输出完全解耦。</summary>
        TimelineCapture = 1
    }

    /// <summary>3D 距离衰减。</summary>
    public enum AttenuationMode
    {
        None = 0,
        Component = 1,
        Linear = 2,
        Logarithmic = 3
    }

    public enum BakeState
    {
        Idle,
        Preparing,
        Rendering,
        Recording,
        Finalizing,
        Done,
        Failed,
        Cancelled
    }

    /// <summary>objectEnabled 关键帧：时间轴秒 → 布尔阶跃。</summary>
    internal struct BoolKey
    {
        public float Time;
        public bool Value;
    }

    /// <summary>timeScale 关键帧。Curve 是 Timeline 用来做缓动的那条 AnimationCurve。</summary>
    internal struct ScaleKey
    {
        public float Time;
        public float Value;
        public AnimationCurve Curve;
    }

    internal sealed class BakeRequest
    {
        public float StartTime;
        public float EndTime;
        public ChannelMode Channels = ChannelMode.Stereo;
        public int SampleRate = 48000;
        public bool MuteGame;
        public bool IncludeUncontrolled;
        public AttenuationMode Attenuation = AttenuationMode.None;
        public BakeSource Source = BakeSource.TimelineKeyframes;

        /// <summary>输出目录；文件名由导出时刻的时间戳生成，见 BakeSession.BuildOutputPath。</summary>
        public string OutputDirectory;

        /// <summary>采集期静音游戏（与 General/DefaultMute 共用同一次置零，导出无关）。</summary>
        public bool SilenceDuringCapture = true;

        /// <summary>相机采样率（Hz）。0 = 每帧一条；位置样本不受抽帧影响，仍然每帧写。</summary>
        public float CaptureSampleHz;

        /// <summary>2.0 下把单声道声源按方位 pan。默认关闭：正前方 1.0/1.0 与既有输出一致。</summary>
        public bool StereoPan;

        /// <summary>5.1/7.1 时把单声道声源按方位展开到各声道；关闭则只写 L/R。</summary>
        public bool SurroundSpread;

        /// <summary>环绕展开的波束聚焦度，越大越定向。2 是个折中。</summary>
        public float SurroundFocus = 2f;

        /// <summary>
        /// 用相机水平 FOV 把方位重新映射到「画面边缘 = ±30°」。
        /// 让画面内的声源集中在前场，符合「配画面」的直觉。
        /// </summary>
        public bool SurroundMatchFov = true;

        public string OutputPath;

        /// <summary>解码后的 PCM 缓存上限（字节）。超过就拒绝烘培，而不是中途 OOM。</summary>
        public long MaxCacheBytes = 512L * 1024 * 1024;

        public int ChannelCount
        {
            get { return (int)Channels; }
        }

        public BakeRequest Clone()
        {
            // 全是值类型 / string，浅拷贝就够；手写逐字段拷贝漏过 OutputDirectory、
            // SurroundSpread、CaptureSampleHz、MaxCacheBytes，导致配置全部失效。
            return (BakeRequest)MemberwiseClone();
        }
    }

    /// <summary>一个参与烘培的声音物品。</summary>
    internal sealed class BakeTarget
    {
        public int DicKey;
        public string Name;
        public OCIItem Oci;
        public SEComponent Se;
        public AudioClip Clip;
        public bool IsLoop;
        public float Volume;
        public bool Controlled;
        public bool InitialVisible;

        /// <summary>父节点隐藏时 TreeNodeObject 只回调 onVisible、不改子节点的 visible，
        /// 所以还要单独记一份 enabled 才能在恢复时对齐。</summary>
        public bool InitialEnabled;
        public Vector3 Position;
        public float MinDistance;
        public float MaxDistance;
        public bool LinearRolloff;
        public List<BoolKey> Keys;
    }

    /// <summary>
    /// 逐帧增益所需的静态参数（音量、滚降距离、是否立体声）。
    /// 位置每分钟都在变，所以不放在这里——由 CaptureTrack / 调用方给。
    /// </summary>
    internal struct SpatialSource
    {
        /// <summary>采集不到位置时（该帧没有样本）用的兜底位置。</summary>
        public Vector3 FallbackPosition;

        public float Volume;
        public float MinDistance;
        public float MaxDistance;
        public bool LinearRolloff;
        public bool StereoClip;
        public bool Valid;
    }

    /// <summary>混音器输入：一个已经定位到「输出相对时间」的播放实例。</summary>
    internal sealed class BakeInstance
    {
        public BakeTarget Target;
        public AudioClip Clip;
        public double StartSec;
        public double EndSec;
        public bool Loop;
        public float Amplitude;

        /// <summary>各输出声道的最终增益（已含音量与距离衰减）。长度 = 输出声道数。
        /// 采集模式下这是「起点那一帧」的快照，只作为 Track 缺失时的兜底。</summary>
        public float[] Gains;

        /// <summary>逐帧 3D 所需的静态参数（采集模式）。</summary>
        public SpatialSource Spatial;

        /// <summary>采集轨迹；仅采集模式非 null。与 Session 共享引用，**不是拷贝**。</summary>
        public CaptureTrack Track;

        /// <summary>采集模式下的 dicObjectCtrl 键，用来查位置样本；解算模式为 0。</summary>
        public int DicKey;

        /// <summary>混音器在开跑前绑定好的交错样本，避免每块重复查缓存。</summary>
        public float[] Samples;
    }
}