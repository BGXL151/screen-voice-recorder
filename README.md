# ScreenVoiceRecorder · 录屏语音记录器

边玩游戏边用嘴说问题 → 自动把「画面 + 语音分段 + 时间戳」对齐记下来 → 交给 AI 或同事生成问题清单与改造方案。

Windows 10 / 11 · 只用系统自带的 .NET Framework 4 + `csc.exe` 编译 · 零第三方依赖 · 单 exe 绿色版 · 完全不联网。

## 为什么有这个东西

测游戏、玩游戏的时候，「这里穿模了」「这个按钮点不动」「这段引导太绕」这类问题嘴上说得最清楚，但一截图一打字就散了，还容易忘了是哪一刻。

这个工具让「说」就是记录：F9 开始 → 边玩边说 → 想强调的地方按 F10 打点 → F9 停止 → 得到一个带时间轴的记录包。画面和语音靠同一条时间轴对齐，谁说的、说的是哪一帧，一目了然。

## 功能

- **按窗口抓画面**：可选择目标窗口，只录那个窗口的客户区；别的窗口盖在它上面也照样抓（`PrintWindow`），不选窗口则录整屏。
- **语音自动分段（VAD）**：声音一响起段，停嘴约 0.8 秒收段，单段最长 60 秒强制切分；自适应噪声底，不用调参。
- **说话前后自动加密采样**：平时 2 秒一帧，说话前后 1.2 秒内加密到 0.5 秒一帧（文件名带 `_k`）。
- **全局热键**：`F9` 开始/停止，`F10` 手动打点（立刻抓图 + 时间轴标记，文件名带 `_m`）。
- **录制时不挡画面**：窗口自动收进系统托盘，托盘菜单可停止、打点、换窗口。
- **自诊断**：黑帧、丢窗口、没有麦克风，都会直接写进 `记录.md` 的 ⚠ 行里。

## 快速开始

需要 Windows + .NET Framework 4.x（Win10/11 自带，不用装 SDK）。

```powershell
# 编译：用系统自带的 csc.exe，一条命令出 exe
pwsh -File build.ps1
# 手动等价命令（注意 /codepage:65001，否则中文乱码）：
# csc /target:winexe /codepage:65001 /optimize /out:ScreenVoiceRecorder.exe Recorder.cs /r:System.Windows.Forms.dll /r:System.Drawing.dll
```

运行 `ScreenVoiceRecorder.exe` →

1. 点 **「选择窗口…」** 选中游戏窗口（选「【整屏】」则录整屏）；
2. 点 **「开始记录 (F9)」**，窗口缩到托盘；
3. 进游戏边玩边说，要强调的时刻按 **F10**；
4. 按 **F9** 停止，点 **「打开记录目录」**。

## 输出结构

默认输出到 exe 同级的 `录屏记录\<yyyyMMdd-HHmmss>\`，可在界面上用「输出目录…」改（记到 `config.ini`）。

```
录屏记录/20261229-003520/
├─ frames/
│   ├─ 000001.jpg        常速帧（2s/帧）
│   ├─ 000007_k.jpg      关键帧（说话前后 1.2s 内，0.5s/帧）
│   └─ 000012_m.jpg      手动打点帧（F10）
├─ voice/
│   └─ seg-003-01m12s.wav   16kHz / 单声道 / 16bit
├─ timeline.jsonl        每行一条事件 {t_ms, type, dur_ms|file, key}
├─ 记录.md               人看的汇总：时长、帧数、语音段数、打点数、抓取目标、语音时间轴表
└─ meta.json             机器看的元信息
```

`timeline.jsonl` 示例：

```json
{"t_ms":331,"type":"frame","file":"frames/000001.jpg","key":false}
{"t_ms":4397,"type":"mark","file":"frames/000003_m.jpg","key":false}
{"t_ms":8120,"type":"voice","dur_ms":2600,"file":"voice/seg-001-00m08s.wav"}
```

## 交给 AI 出方案

把记录目录给支持语音转写的模型（或先自己转写），让它读 `记录.md` 的时间轴 + 逐段转写 `voice/*.wav` + 对照 `frames` 里的关键帧和打点图，就能输出「问题清单（带时间码）+ 每条改造方案（改哪里、怎么改、验收标准）」。

## 已知限制

- **独占全屏抓不到**：无论选窗口还是整屏，独占全屏（Exclusive Fullscreen）都会得到黑帧，请把游戏设成「无边框窗口 / 窗口化全屏」。出现黑帧时 `记录.md` 会自动告警。
- **窗口最小化抓不到**：这些时刻计入 `window_fail_frames`，不会静默丢帧。
- **必须有麦克风**：界面左下显示「录音设备 N 个」，`0 个` 时语音段一定为 0（系统里没有启用的输入设备），工具会给出明确提示。
- **整屏模式只抓主显示器**。
- **不做转写**：工具只负责记录，转写/分析交给外部模型或人。
- 录制中不能换目标窗口或输出目录（先停止）。

## 实现要点

- C# 5 语法（系统自带 `csc.exe` 只支持 C# 5）：不要用字符串插值、`?.`、`nameof`。
- 源码是 UTF-8（无 BOM），编译必须带 `/codepage:65001`。
- 画面采集：优先 `PrintWindow(hwnd, hdc, PW_CLIENTONLY | PW_RENDERFULLCONTENT)`，失败或黑图再退回 `Graphics.CopyFromScreen` 按窗口客户区位置抓。
- 语音：`winmm` 的 `waveIn` + 100ms 缓冲环；VAD 用自适应噪声底（EMA）算阈值 `max(380, noiseFloor*2.6)`，连续 2 个 100ms 块超阈值起段，8 块静音收段，<400ms 丢弃，60s 强制切分；WAV 头手写。
- 帧存储：缩到 1280 宽 JPEG（q=72），体积可控；用采样亮度判断黑帧。
- 无人值守自测：`ScreenVoiceRecorder.exe --selftest 6 "窗口标题关键字"`，结果写进 `selftest.log`。

## 许可

MIT，见 [LICENSE](LICENSE)。
