# KKS.SoundTimelineBaker

把 Timeline 里由 `objectEnabled` 控制的声音物品（`Studio.Sound.SEComponent`）按时间轴导出成
一个多声道 **32-bit float WAV**。目标进程是 `CharaStudio.exe`，BepInEx 5。

## 安装

把 `KKS.SoundTimelineBaker.dll` 放到 `BepInEx\plugins\KKS_SoundTimelineBaker\`。

Timeline 是**软依赖**：没装也能加载，只是只能用「实际播放」来源；装了会自动使用
「关键帧解算」来源。

## 用法

1. 进 Studio，按 **F7** 打开窗口。
2. 选区间（时间轴秒）。点「用整条时间轴」会填 `0 .. Timeline.duration`。
3. 选声道（2.0 / 5.1 / 7.1）、采样率（44.1 / 48 / 96 kHz）。
4. 需要的话打开「3D 距离衰减」（默认关闭，与原始设计一致）。
5. 点「开始烘培」。完成后状态栏会显示输出路径，点「打开目录」直接定位。

**输出目录**由你在窗口里设置（配置项 `General/OutputDirectory`），默认是
`BepInEx\plugins\KKS_SoundTimelineBaker\Output`。
**文件名不使用输入框里的名字**：每次导出都在**导出那一刻**生成
`KKS_Sound_<yyyyMMdd_HHmmss>.wav`，所以连续烘多次不会互相覆盖。

## 两种数据来源

| 来源 | 行为 | 建议 |
|---|---|---|
| **Timeline 关键帧（离线解算）** | 直接读 `objectEnabled` / `timeScale` 关键帧，算出每个声音的真实起止秒数再混音。**不播放、不改场景、不动 Time.timeScale**。 | 默认，日常都用这个 |
| **Timeline 实际播放（实时轮询）** | 真的播放一遍 Timeline，每帧读 `SEComponent.enabled`。会强制隐藏场景里的声音物品，结束后恢复（恢复时可能重播一次）。 | 只在需要「手动点眼睛触发」时用 |
| **实时捕获（DSP）** | 边播边抓每个 `AudioSource` 的真实 DSP 输出（`OnAudioFilterRead`），距离衰减和左右声像由插件按**更新率**重算。**不改场景可见性**，可以静音录制。 | 想要「真实听感」或需要抓到重采样/pitch 效果时用 |

离线解算的耗时只跟区间长度和声道数有关，与时间轴上的对象数量无关：8 秒区间基本是瞬间完成，
不需要真的等 8 秒。

## 规则（和游戏内行为一致）

- 物品 active（`SEComponent.enabled`，由 `treeNodeObject.visible` 驱动）时开始刻录。
- **重复 active 不会重启、不会叠加**；`False → True` 才是从头开始。
- 一次性音效（`_isLoop = 0`）播完即止，active 仍为 true 也不会重播，直到下一次 `False → True`。
- 循环音（`_isLoop = 1`）一直刻到 active 变 false 或区间结束。
- 音频永远按 **原速** 播放：Timeline 变速只改变 active 切换的时间点，不改变音频速度。
- 音量取 `SEComponent.Volume`。默认立体声源 L→L、R→R，单声道源等幅写 L/R，
  5.1 / 7.1 的其余声道（含 LFE）保持静音 —— 打开「环绕展开」后改见下一节。
- 32f 直接累加，**不做削波也不做归一化**，多源叠加超过 1.0 是预期的。

## 环绕展开（默认关闭）

5.1 / 7.1 下打开 `Surround/Spread` 后，单声道声源不再堆在 L/R，而是按**相对相机的方位角**
铺到对应声道：

| 布局 | 声道顺序（WAV 约定） | 声道中心角 |
|---|---|---|
| 5.1 | FL FR FC LFE BL BR | ∓30° / 0° / — / ∓110° |
| 7.1 | FL FR FC LFE BL BR SL SR | ∓30° / 0° / — / ∓150° / ∓90° |

- 每个声道取 `cos(Δ角)^Focus` 权重，再按等功率归一化，扫过时会平滑滑动而不是跳变。
- **LFE 恒为 0**，它是效果声道，不该被自动塞人声。
- **立体声素材仍然只走 L/R** —— 它本身已经带左右信息，拆开反而错。

### 相机 FOV 参与方位映射

`Surround/MatchCameraFov`（默认开）会把真实方位重映射成「**画面左右边缘 = ±30°（FL/FR）**」：

```
halfH = atan(tan(verticalFov/2) * aspect)
映射方位 = 真实方位 / halfH * 30°
```

这样画面里的东西一定落在前场（FC / FL / FR），画面外的声音才继续往 SL/SR、BL/BR 走，
导出的环绕声和构图是对得上的。关掉就是物理正确的方位（不管相机怎么构图）。

垂直 FOV 60° + 16:9 时水平半角是 45.75°，所以 45.75° 的声源正好落在 FR；
Studio 默认的窄焦 35° 时水平半角 29.27°，画面边缘之外很快就进环绕了。

实时捕获模式下 FOV 和相机位置是**每帧重算**的，所以烘培途中转相机、改焦距都会立刻反映；
离线解算在开始烘培时采一次。

## 配置

`BepInEx\config\com.wangnima912.kks.soundtimelinebaker.cfg`

| 段 | 键 | 默认 | 说明 |
|---|---|---|---|
| General | OpenWindowKey | F7 | 窗口热键 |
| General | DefaultChannels | Stereo | 默认声道 |
| General | DefaultSampleRate | 48000 | 默认采样率 |
| General | DefaultMute | false | 烘培时静音游戏 |
| General | DefaultAttenuation | None | 3D 衰减 |
| General | IncludeUncontrolled | false | 是否把没有 `objectEnabled` 轨道的物品也算进来 |
| General | OutputDirectory | `BepInEx/plugins/KKS_SoundTimelineBaker/Output` | 输出目录（文件名由导出时刻生成） |
| Capture | UpdateRateHz | 60 | 实时捕获时重算距离衰减/声像的频率，与音频采样率无关 |
| Debug | VerboseLog | false | 详细日志 |
| Debug | MaxClipCacheMb | 512 | 解码后的 PCM 内存上限，超过直接拒绝烘培 |

## 实时捕获的特别说明

实时捕获用的是**两条独立时钟**：

- **音频**：严格按你选的采样率（44.1 / 48 / 96 kHz）连续采集；
  如果系统输出采样率和它不同，探针会做一次相位累加抽取。
- **3D 处理**：距离衰减、左右声像按 `Capture/UpdateRateHz`（默认 60 Hz，可在窗口里 15–240 调）
  重算一次，两次之间零阶保持。

为了不双重衰减，捕获期间会把 `AudioSource.spatialBlend` 临时设为 0（Unity 不再做空间化），
结束后逐个还原。**过程中不会碰 `treeNodeObject.visible`**，所以画面完全正常，也不会出现
「烘完所有声音一起重播」的问题。

另外实时捕获读的是 DSP 输出，而 `AudioListener.volume` 在它之后才应用 —— 所以
**可以放心打开静音开关录制**。

## 已知限制

- WAV 的 `data` 是 uint32，4 GB 上限；超了会直接拒绝，不会写出坏文件。取消或写盘失败时，
  离线混音产出的半成品会被删掉（头里写的是 `dataSize = 0`，留着也播不了）；实时捕获半成品则保留
  —— 它的头是合法的，能直接播。
- 5.1 / 7.1 用的是普通 `fmt ` 块（`audioFormat = 3`），没有 `WAVE_FORMAT_EXTENSIBLE` 的
  channel mask。因为只有 L/R 有内容，播起来没问题，但部分播放器会对声道顺序做猜测。
- 实际播放模式会隐藏场景物品，画面会变空；离线解算没有这个副作用。
- 烘培期间换场景会中止并恢复现场。
- **实时捕获的采样率转换不做抗混叠**：目标采样率低于 `AudioSettings.outputSampleRate` 时是抽取，
  高于时是零阶保持。要最干净的信号就把采样率设成和系统输出一致。
- **实时捕获会丢尾巴**：`Utils.Sound` 在音效播完时直接 `Destroy` 那个 AudioSource，探针跟着一起没，
  环形缓冲里最后不到 1 帧的数据来不及取。
- **离线解算的"从 active 区间中间开始"语义**：区间起点落在某个 active 区间内部时，实例一律从头播放。
  真实播放里如果 Seek 前后 `visible` 都是 true，`objectEnabled` 不会触发 `OnEnable`，
  一次性音效其实不会响 —— 所以这种场景下导出的文件会比游戏里多出那一段。
- **离线解算的 3D 参数是静态的**：距离衰减和方位在开始烘培时采一次，物品位移动画（`guideObjectPos`）
  不会被跟随。要跟随就用实时捕获。

## 日志

插件日志是英文。窗口文案按系统语言显示英文 / 简体 / 繁体。