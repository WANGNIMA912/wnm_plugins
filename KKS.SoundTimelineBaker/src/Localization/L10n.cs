using System.Collections.Generic;
using UnityEngine;

namespace KKS.SoundTimelineBaker
{
    /// <summary>
    /// 三语字符串表。日志一律英文（见插件各处的 Log 调用），
    /// 这里只负责游戏内可见的 UI 文案。
    /// 索引：0 = English，1 = 简体中文，2 = 繁體中文。
    /// </summary>
    internal static class L10n
    {
        static readonly Dictionary<string, string[]> Table = new Dictionary<string, string[]>();

        static int _lang = 0;

        static L10n()
        {
            Add("window.title", "Sound Timeline Baker", "声音时间轴烘培", "聲音時間軸烘焙");

            Add("state.idle", "Idle", "空闲", "閒置");
            Add("state.preparing", "Preparing", "准备中", "準備中");
            Add("state.recording", "Recording", "录制中", "錄製中");
            Add("state.rendering", "Mixing", "混音中", "混音中");
            Add("state.finalizing", "Finalizing", "收尾中", "收尾中");
            Add("state.done", "Done", "完成", "完成");
            Add("state.failed", "Failed", "失败", "失敗");
            Add("state.cancelled", "Cancelled", "已取消", "已取消");

            Add("label.source", "Source", "数据来源", "資料來源");
            Add("source.keyframes", "Timeline keyframes (offline)", "Timeline 关键帧（离线解算）", "Timeline 關鍵影格（離線解算）");
            Add("source.capture", "Timeline capture (playback + offline mix)", "Timeline 采集（真播采样 + 离线合成）", "Timeline 擷取（真播取樣 + 離線合成）");

            Add("hint.keyframes", "Offline solve: reads the objectEnabled and timeScale keyframes without playing the timeline. The 3D image is sampled once at the range start.",
                "离线解算：不播放时间轴，直接读 objectEnabled 与 timeScale 关键帧。3D 声像只在区间起点采样一次。",
                "離線解算：不播放時間軸，直接讀 objectEnabled 與 timeScale 關鍵影格。3D 聲像只在區間起點取樣一次。");
            Add("hint.capture", "Plays the timeline once to sample the camera and every item's active state; the mix happens offline, so game audio and the system output settings do not affect the file.",
                "真播一遍时间轴，逐帧采样相机与各物品的开启状态；合成在离线完成，因此游戏音量与系统输出设置都不影响导出。",
                "真播一遍時間軸，逐格取樣相機與各物品的開啟狀態；合成在離線完成，因此遊戲音量與系統輸出設定都不影響匯出。");
            Add("hint.captureRestore", "When baking ends the playhead is restored, which may replay a sound once and overwrite the visibility you toggled by hand.",
                "烘培结束时会把播放头还回原位，可能因此重播一次音效，并覆盖你手动开关的可见性。",
                "烘焙結束時會把播放頭還回原位，可能因此重播一次音效，並覆蓋你手動開關的可見性。");
            Add("hint.captureStartActive", "Items already playing at the range start get no instance (the export has no trace of them).",
                "区间起点时已经处于开启状态的物品不会建实例（导出里没有它）。",
                "區間起點時已經處於開啟狀態的物品不會建實例（匯出裡沒有它）。");

            Add("label.range", "Range (timeline seconds)", "区间（时间轴秒）", "區間（時間軸秒）");
            Add("label.start", "Start", "起点", "起點");
            Add("label.end", "End", "终点", "終點");
            Add("btn.fullRange", "Use full timeline", "用整条时间轴", "用整條時間軸");

            Add("label.format", "Output format", "输出格式", "輸出格式");
            Add("label.channels", "Channels", "声道", "聲道");
            Add("channel.stereo", "Stereo 2.0", "立体声 2.0", "立體聲 2.0");
            Add("channel.surround51", "Surround 5.1", "环绕 5.1", "環繞 5.1");
            Add("channel.surround71", "Surround 7.1", "环绕 7.1", "環繞 7.1");
            Add("label.sampleRate", "Sample rate", "采样率", "取樣率");

            Add("label.attenuation", "3D distance attenuation", "3D 距离衰减", "3D 距離衰減");
            Add("atten.none", "Off (flat)", "关闭（平直）", "關閉（平直）");
            Add("atten.component", "Follow each item", "按物品设置", "按物品設定");
            Add("atten.linear", "Force linear", "强制线性", "強制線性");
            Add("atten.logarithmic", "Force logarithmic", "强制对数", "強制對數");

            Add("label.options", "Options", "选项", "選項");
            Add("option.mute", "Mute game audio while baking", "烘培时静音游戏", "烘焙時靜音遊戲");
            Add("option.uncontrolled", "Include items not driven by Timeline", "包含不受 Timeline 控制的物品", "包含不受 Timeline 控制的物品");
            Add("option.surround", "Spread mono sources across the surround channels", "把单声道声源展开到环绕声道", "把單聲道聲源展開到環繞聲道");
            Add("option.surroundFov", "Match camera FOV (screen edge = ±30°)", "按相机 FOV 归一化（画面边缘 = ±30°）", "按相機 FOV 歸一化（畫面邊緣 = ±30°）");
            Add("hint.surround", "Stereo clips stay in L/R; LFE is always silent.", "立体声素材仍只走 L/R；LFE 恒为 0。", "立體聲素材仍只走 L/R；LFE 恆為 0。");
            Add("option.stereoPan", "Pan mono sources by camera azimuth (2.0 only)", "单声道声源按相机方位 pan（仅 2.0）", "單聲道聲源按相機方位 pan（僅 2.0）");
            Add("hint.stereoPan", "Straight ahead stays 1.0/1.0; stereo clips are never panned.", "正前方仍是 1.0/1.0；立体声素材不参与 pan。", "正前方仍是 1.0/1.0；立體聲素材不參與 pan。");
            Add("hint.attenNone", "Distance attenuation is off: only the direction follows the camera, not the volume.", "距离衰减关闭：只有方位跟随相机，音量不随距离变化。", "距離衰減關閉：只有方位跟隨相機，音量不隨距離變化。");
            Add("option.silenceCapture", "Mute the game while sampling", "采样时静音游戏", "取樣時靜音遊戲");
            Add("label.sampleHz", "Camera sample rate:", "相机采样率：", "相機取樣率：");
            Add("label.sampleEvery", "every frame", "每帧", "每格");

            Add("label.output", "Output folder", "输出目录", "輸出目錄");
            Add("label.filenameRule", "KKS_Sound_<timestamp>.wav, generated at export", "KKS_Sound_<时间戳>.wav，导出时生成", "KKS_Sound_<時間戳>.wav，匯出時生成");
            Add("label.filename", "File name (generated when baking)", "文件名（导出时生成）", "檔案名稱（匯出時產生）");
            Add("btn.openFolder", "Open folder", "打开目录", "開啟目錄");

            Add("btn.start", "Bake", "开始烘培", "開始烘焙");
            Add("btn.stop", "Cancel", "取消", "取消");

            Add("stats.targets", "Sound items: {0}", "声音物品：{0}", "聲音物品：{0}");
            Add("stats.controlled", "Controlled by Timeline: {0}", "受 Timeline 控制：{0}", "受 Timeline 控制：{0}");
            Add("stats.instances", "Mix instances: {0}", "混音实例：{0}", "混音實例：{0}");
            Add("stats.rangeReal", "Real length: {0:0.000} s (timeScale adjusted)", "真实时长：{0:0.000} 秒（已按 timeScale 换算）", "真實時長：{0:0.000} 秒（已按 timeScale 換算）");
            Add("stats.duration", "Output length: {0:0.000} s", "输出时长：{0:0.000} 秒", "輸出時長：{0:0.000} 秒");
            Add("stats.captureFrames", "Capture frames: {0}", "采集帧数：{0}", "擷取影格數：{0}");

            Add("warn.noTimeline", "Timeline is not loaded; capture falls back to manual mode.", "Timeline 未加载，采集将退化为手动模式。", "Timeline 未載入，擷取將退化為手動模式。");
            Add("warn.clockClamped", "timeScale drops to 0 inside the range; the exported length is shortened.", "区间内 timeScale 降到 0，导出时长被压缩。", "區間內 timeScale 降到 0，匯出時長被壓縮。");
            Add("warn.noInstances", "No sound is active in this range; the file will be silent.", "该区间内没有声音激活，文件将是静音。", "該區間內沒有聲音啟動，檔案將是靜音。");
            Add("hint.manual", "Manual mode: press Play and toggle items yourself; sampling stops when the range length elapses.", "手动模式：请自行播放并开关物品，到达区间长度后自动结束。", "手動模式：請自行播放並開關物品，到達區間長度後自動結束。");

            Add("label.status", "Status", "状态", "狀態");
            Add("label.progress", "Progress", "进度", "進度");
            Add("unit.mb", "MB", "MB", "MB");
        }

        public static void Init()
        {
            switch (Application.systemLanguage)
            {
                case SystemLanguage.ChineseSimplified:
                    _lang = 1;
                    break;
                case SystemLanguage.ChineseTraditional:
                case SystemLanguage.Chinese:
                    _lang = 2;
                    break;
                default:
                    _lang = 0;
                    break;
            }
        }

        static void Add(string key, string en, string cn, string tw)
        {
            Table[key] = new[] { en, cn, tw };
        }

        public static string T(string key)
        {
            string[] row;
            if (Table.TryGetValue(key, out row))
            {
                return row[_lang];
            }

            return key;
        }

        public static string Format(string key, params object[] args)
        {
            string pattern = T(key);
            try
            {
                return string.Format(pattern, args);
            }
            catch (System.FormatException)
            {
                return pattern;
            }
        }

        public static string StateName(BakeState state)
        {
            switch (state)
            {
                case BakeState.Preparing: return T("state.preparing");
                case BakeState.Recording: return T("state.recording");
                case BakeState.Rendering: return T("state.rendering");
                case BakeState.Finalizing: return T("state.finalizing");
                case BakeState.Done: return T("state.done");
                case BakeState.Failed: return T("state.failed");
                case BakeState.Cancelled: return T("state.cancelled");
                default: return T("state.idle");
            }
        }
    }
}