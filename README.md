<p align="center">
  <img src="duocast-mac/docs/icon.png" width="96" alt="DuoCast 应用图标">
</p>

<h1 align="center">DuoCast</h1>

<p align="center"><strong>一台电脑，多副耳机，同一首歌。</strong></p>

<p align="center">把同一路声音同时送到 1–3 个输出端点。每一路独立调音量、延迟和 10 段均衡，不用互相迁就。</p>

<p align="center"><a href="https://www.imagentx.top/zh/products/duocast">Meteor Store 产品页</a> · <a href="https://www.imagentx.top/zh/products/duocast/community">讨论与二创社区</a></p>

> Also from Meteor Store: [XIsland](https://www.imagentx.top/zh/products/xisland?utm_source=github&utm_medium=readme&utm_campaign=duocast) — macOS 刘海灵动岛，集中查看和审批 Claude Code / Codex / Cursor 会话（7 天试用）。

## 下载

| 平台 | 当前版本 | 架构 | 安装包 | 系统要求 |
| --- | --- | --- | --- | --- |
| **macOS** | v0.1.1 | Apple Silicon（arm64） | [DuoCast-0.1.1-macOS-arm64.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.1/DuoCast-0.1.1-macOS-arm64.zip) | macOS 14.2+ |
| **Windows** | v0.1.21 | x64 | [DuoCast-v0.1.21-win-x64-portable.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.21-windows/DuoCast-v0.1.21-win-x64-portable.zip) | Windows 10 / 11 x64 |

Windows v0.1.21 是当前的最新 Release（官方构建，含 7 天免费试用与激活码），自包含便携包，不需要另外安装 .NET 运行时。完整 Release 列表见 [Releases](https://github.com/Meteorkid/duocast/releases)。

> 按 App 采集需要 Windows 10 Build 20348+ 或 Windows 11；版本不够时入口会置灰并说明原因。

<details>
<summary>Windows 安装包 SHA256</summary>

```text
363ca9005e991d6957e4922fbc55118380bdbd24f6a0ce6d011ff98e8e68e5c2
```

</details>

## 界面

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/macos-main.png" width="100%" alt="DuoCast macOS 主界面"></td>
    <td width="50%"><img src="docs/screenshots/windows-main.png" width="100%" alt="DuoCast Windows 主界面"></td>
  </tr>
  <tr>
    <td><sub><b>macOS</b>：三路输出。A、B 已连接，C 等待设备自动接管；每路有独立音量、延迟、电平与 10 段 EQ。</sub></td>
    <td><sub><b>Windows</b>：双路输出，启动后、播放前的状态。A 耳机 78%、B 扬声器 62%，底部显示漂移与欠载，右上角是输出自检与均衡器入口。</sub></td>
  </tr>
</table>

每路的 10 段均衡是一个独立窗口，A / B / C 各自一组参数，带平直、低频、人声、高频四组预设和旁通：

<p align="center">
  <img src="docs/screenshots/windows-equalizer.png" width="520" alt="DuoCast 10 段均衡器">
</p>

## 它解决什么问题

- **两个人共用一台电脑**：各戴一副耳机听同一首歌，各自调自己的音量，不用抢一个系统音量滑杆。
- **扬声器 + 耳机并行**：桌面扬声器给外放，耳机给自己；或者直播时单独留一路给监看。
- **两副耳机频响不同**：一副低频轰、一副中频薄，同一路信号送过去听感完全两样。每路一组 EQ，各修各的。
- **排查“界面在跑、耳机没声”**：输出自检直接看端点有没有真的在拉数据，而不是只看“启动成功”。

## 核心能力

| 能力 | 说明 |
| --- | --- |
| **1–3 路输出** | 同一路声音扇出到多个已就绪的播放端点；可增删通道，空槽位自动接住新设备；运行中增删不打断其它几路（Windows v0.1.6 起） |
| **每路独立参数** | 音量 0–120%、静音、延迟 0–300 ms、10 段均衡（31 Hz–16 kHz，±12 dB） |
| **10 段均衡** | RBJ peaking biquad，Q ≈ 1.41；平直 / 低频 / 人声 / 高频四组预设，支持旁通 |
| **多种输入源** | macOS：系统声音、本地文件；Windows：系统回环、采集设备、本地文件 |
| **按 App 采集** | 只把选中的 App 分出去，微信提示音、系统音效不跟着跑；macOS 按 bundle ID 归并，Windows 按可执行文件路径归并（v0.1.5 起，不再依赖 PID） |
| **设备记忆** | 按设备 ID 记住音量、延迟和 EQ；换回同一副耳机自动恢复。Windows v0.1.6 起还支持命名 EQ 档案，绑定到设备后自动套用 |
| **设备热插拔** | 350 ms 去抖；插上自动接管空槽，拔掉只断那一路，其余继续 |
| **常驻控制** | 菜单栏 / 托盘图标、全局快捷键、关窗口不退出 |
| **锁屏自动停止** | 锁屏、系统休眠或显示器休眠时停止分发（Windows v0.1.21 补齐显示器休眠，对齐 macOS 的 `screensDidSleepNotification`），唤醒后不自动恢复，避免突然出声吓人 |
| **空闲自动停止** | Windows v0.1.6 起可选关闭 / 5 / 10 / 30 分钟；连续无音频到点自动停止，避免整夜占着输出 |
| **开机自启** | Windows v0.1.8 起可选跟随登录启动到托盘，不自动开始分发；移动便携包目录后自动修正启动项路径 |
| **自动重连** | Windows v0.1.9 对齐 macOS 0.2：1/2/5/10/30 秒 ×5；无数据流时只重开该路，不中断其它输出；v0.1.12 起起步失败也逐路重连 |
| **单路起步失败** | Windows v0.1.12 对齐 macOS 0.2：一路端点被独占/打不开时其它路继续出声，失败路显示「起步失败 · 自动重试中」并自动重连；所有路都失败才整体报错 |
| **接入/切换失败也重连** | Windows v0.1.13 对齐 macOS 0.2：运行中接入或切换输出失败时，卡片显示「接入失败/切换失败 · 自动重试中」，失败路继续按 1/2/5/10/30 秒重连；退避期间清空槽位会取消旧任务，换设备则接力到新目标 |
| **缓冲档位** | Windows v0.1.10 对齐 macOS 0.2：40 / 50 / 60 / 80 / 120 ms 五档；默认 60，50 为低延迟档 |
| **采集格式** | Windows v0.1.10 起「采集设备」菜单显示端点原生格式，如 `48000 Hz · 2 ch`；v0.1.11 起按钮旁也显示同一格式标签 |
| **采集设备行为** | Windows v0.1.11 对齐 macOS 0.2：运行中切换采集设备停止分发；已选设备丢失回退默认输入；首次启动直接选默认输入 |
| **采集权限提示** | Windows v0.1.14：采集设备打不开且返回 `E_ACCESSDENIED` 时，提示去「设置 → 隐私和安全性 → 麦克风」开权限或关掉独占该设备的程序；其它错误保留原始消息 |
| **文件播完** | Windows v0.1.15 对齐 macOS 0.2：文件自然播完（未开循环）时状态栏显示「播放结束。」，不再并入「输入源结束或设备异常」；设备异常/采集被掐断仍走通用提示 |
| **缓冲** | Windows v0.1.16 对齐 macOS 0.2：默认 50 ms（档位 40/50/60/80/120 不变），状态栏常驻「缓冲 N ms」，改档位即时刷新；老配置里已存的 60 不迁移 |
| **静音提示** | Windows v0.1.17 对齐 macOS 0.2 的 `permissionHint`：系统声音/选定 App/采集设备运行满 3 秒仍全是数字静音时，在卡片上方展开提示条并给出可操作的出路（确认真的在播放 / 点出没有音频活动的 App / 检查设备音量与麦克风权限）；采到信号或停止分发即收起，本地文件模式不提示 |
| **源码可还原** | Windows v0.1.18 修掉锁文件 RID 错配：`Directory.Build.props` 声明 `RuntimeIdentifiers=win-x64`，三份 `packages.lock.json` 同时含无 RID 与 win-x64 目标；仓库 `duocast/` 已换成当前源码（v0.1.21），从 GitHub 全新下载可直接 `restore --locked-mode` → `build` → `test 169/169` |
| **输出自检** | 界面按钮逐路 0.8 s、命令行阶段 1 逐路 0.6 s + 阶段 2 全部同时 1.2 s（v0.1.19 对齐 macOS 0.2 的 `OutputProbe.swift`），按真实渲染帧数判断端点有没有在拉数据 |
| **试用与激活** | Windows v0.1.20 官方构建：7 天免费试用 + 激活码（最多 3 台设备，可解绑本机）；Meteor Store 签发 Ed25519 签名租约（`MSL1`）离线验签、设备指纹 SHA-256(MachineGuid)、到期或撤销自动停分发并弹激活窗；源码按 GPL-3.0 开放，可自行构建去掉激活门 |
| **许可证** | GPL-3.0（仓库根 `LICENSE`）；v0.1.19 起便携包内 `LICENSE.txt`、源码包根 `LICENSE` 随包分发 |
| **安全闸门** | 输出端点与采集端点相同会形成回路，启动时直接拦下并在卡片上标红 |

## 安装

### macOS

1. 下载 [DuoCast-0.1.1-macOS-arm64.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.1/DuoCast-0.1.1-macOS-arm64.zip)。
2. 解压，把 `DuoCast.app` 拖进「应用程序」。
3. **首次打开请右键 →「打开」**。当前构建是 ad-hoc 签名、未经 Apple 公证，直接双击会被 Gatekeeper 拦下。

如果提示「已损坏」，执行：

```bash
xattr -dr com.apple.quarantine /Applications/DuoCast.app
```

首次点「开始分发」时，系统会要求「录屏与系统录音」权限——系统音频采集归在这个权限下。拒绝不会报错，只是采到的全是静音；界面会在 3 秒后给出提示。

配置存放在 `~/Library/Application Support/DuoCast/settings.json`。

### Windows

1. 下载 [DuoCast-v0.1.21-win-x64-portable.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.21-windows/DuoCast-v0.1.21-win-x64-portable.zip)。
2. 解压到任意目录，运行 `DuoCast.exe`。这是自包含便携包，**不需要安装 .NET 运行时**。
3. 当前构建未做 Authenticode 签名。SmartScreen 提示「Windows 已保护你的电脑」时，点「更多信息」→「仍要运行」。
4. 建议先核对上面的 SHA256。

Windows 版默认常驻托盘，关闭窗口不会退出。配置在 `%AppData%\DuoCast\settings.json`，日志在 `%AppData%\DuoCast\logs\`，按天滚动并保留 7 天。

## 使用

1. **选输入源**：系统声音或本地文件；Windows 还支持「采集设备」和按 App 采集。macOS 的系统声音走 CoreAudio Process Tap，不需要装虚拟声卡。
2. **选输出设备**：每一路各选一个端点。默认会按「系统默认优先、互不重复」自动填好；通道数可在标题栏切到 1 / 2 / 3。
3. **点「开始分发」**，然后用任意 App 放歌。
4. **调参数**：每路的音量、延迟、EQ 互不影响，参数会记在对应设备名下。

### 延迟怎么调

蓝牙耳机通常有 100–200 ms 的固有延迟，有线几乎为零。延迟要**加在有线 / 内置扬声器那几路上**，把它们拖到和蓝牙一致；加在蓝牙上是越调越错。判断标准：让同一个人同时听两副耳机，调到听不出先后。

### 关掉窗口之后

关窗口不退出应用——窗口只是控制面板。可以从菜单栏 / 托盘图标、Dock / 任务栏右键菜单，或全局快捷键（macOS 默认 `⌃⌥⌘D`，Windows 默认 `Ctrl+Alt+Shift+D`）重新打开或启停。

### 输出自检

标题栏的「输出自检」会先逐个打开每一路 0.8 秒，再把所有端点同时打开 1.2 秒，逐路报告实际渲染帧数。它回答的是“这个端点真的在拉数据吗”，而不是“API 有没有返回成功”。蓝牙链路被系统挂起时，单元照样能启动，然后一次回调都不来——这正是“界面在跑、耳机没声”的常见成因。

### 命令行速查（Windows）

```powershell
DuoCast.exe --system                         # 分发系统声音
DuoCast.exe --play "D:\music.wav" --channels 3
DuoCast.exe --tap-apps 1234,5678             # 只采这两个进程
DuoCast.exe --probe-outputs                  # 端点自检：先逐个，再全部同时打开
DuoCast.exe --autostart                      # 开机自启入口：只进托盘，不自动分发
DuoCast.exe --quit                           # 优雅退出，并恢复默认输出
$env:DUOCAST_DEBUG=1; DuoCast.exe --system   # 每秒输出一行 metrics
```

`DUOCAST_DEBUG=1` 的 metrics 会同时给出每路峰值、累计欠载、漂移 ppm 和缓冲水位，例如：

```text
metrics peak A 0.1560 B 0.1040 C 0.0600 | underrun A 0.0 B 0.0 C 0.0 ms |
drift A +0.0ppm B +0.0ppm C +0.0ppm | buffered A 60.0 B 60.0 C 60.0 / 60 ms | mute unavailable
```

macOS 的 `--play`、`--system`、`--channels`、`--tap-apps`、`--probe-outputs` 与 Windows 同名；`--tap-apps` 的参数格式不同：macOS 用 bundle ID，Windows 用 PID。详见 [macOS README](duocast-mac/README.md)。

## 两个平台的差异

| 项 | macOS | Windows |
| --- | --- | --- |
| 界面 | SwiftUI | WPF |
| 音频输出 | CoreAudio `AUHAL`，每路一个 AudioUnit | NAudio `WasapiOut`，每路一个渲染流 |
| 系统声音采集 | CoreAudio Process Tap，不需要虚拟声卡 | WASAPI 回环，零配置可听，但原设备仍会出声 |
| 避免原声重复 | `mutedWhenTapped`，采集期间自动静音源进程 | 需用虚拟声卡 +「采集设备」模式，或按 App 采集并正确路由 |
| 按 App 采集 | 支持，按 bundle ID 归并同一 App 的多个进程 | 支持，使用进程回环（含进程树）；要求 Windows 10 Build 20348+ 或 Windows 11 |
| 额外输入源 | 本地文件 | 采集设备、本地文件 |
| 设备热插拔 | CoreAudio 属性监听，350 ms 去抖 | `IMMNotificationClient`，350 ms 去抖 |
| 通道上限 | 3 | 3 |
| 分发方式 | `.app`（ad-hoc 签名） | 便携 zip（未签名） |

> macOS 的 `duocast-mac/README.md` 还记录了「每 App 独立音量」与「设备音量滑块」，但截至 v0.1.1 的源码与安装包中没有对应实现；本页只列已发布能力。

两个平台是**独立实现**：音频设备层本来就是平台专有的，强行共用一套 UI 框架不会带来复用，只会让两边都难调试。共享的是产品行为与参数口径，不是同一份代码。

## Windows 上必须知道的三件事

### 1. 系统回环会保留原声

Windows 没有 macOS 的 `mutedWhenTapped`。`WasapiLoopbackCapture` 只是复制一份端点混音，原设备仍会出声。要彻底避免“多出来的一遍”，有三种做法：

- **虚拟声卡 +「采集设备」模式（推荐）**：装 VB-CABLE / VoiceMeeter，把播放器输出指到 CABLE Input，DuoCast 从 CABLE Output 采集。系统默认输出可以停在一个不出声的端点，两个耳机才是唯一声源。
- **按 App 采集 + 正确路由**：只抓目标 App 的进程回环，并把该 App 的输出端点指到不会被听到的虚拟端点或中转端点。
- **进阶：中转端点**：v0.1.5 起在「高级设置 → 扬声器静默 · 中转端点」里直接选；更早的版本只能手改 `settings.json` 的 `relayDeviceId`。开始分发时把系统默认输出临时搬到不出声的中转端点，停止或退出时恢复；运行中默认被改走会自动切回，进程被强杀后下次启动也会尝试恢复。这个值不能填成你要出声的输出端点，否则会形成回路。

如果这些都不做，就接受主设备同时出声——这是 WASAPI 回环的协议行为，不是实现缺陷。

### 2. 采集端点不能同时作为输出

系统回环采的是端点混音。如果把某一路输出指到正在采集的端点，会形成回路，轻则音量叠加，重则啸叫。程序会在启动时拦下这种配置，并在卡片上标红说明。

### 3. 两副蓝牙耳机通常不能同时出声

蓝牙经典音频（A2DP）在同一个控制器上通常只维持一路活动音频流。第二副无线耳机建议配 USB 蓝牙音频发射器（系统里就是一个普通 USB 声卡），或改用有线 / USB 声卡。这不是 DuoCast 的限制，系统自带的「多输出设备」同样做不到。

## 实现原理

```mermaid
flowchart LR
  S[系统声音 / 指定 App / 本地文件] --> C[采集与解码]
  C --> F[float32 立体声]
  F --> A[通道 A<br/>重采样 → EQ → 增益 → 延迟]
  F --> B[通道 B<br/>重采样 → EQ → 增益 → 延迟]
  F --> C3[通道 C<br/>重采样 → EQ → 增益 → 延迟]
  A --> OA[输出端点 A]
  B --> OB[输出端点 B]
  C3 --> OC[输出端点 C]
```

- **每路独立时钟**：每个输出端点按自己的设备时钟拉数据。读步长同时承担重采样和漂移修正：`源采样率 / 设备采样率 × (1 + 漂移修正)`。所以 44.1 kHz 文件送到 48 kHz 耳机、96 kHz 扬声器都能同时跑，不需要共享一个重采样器。
- **环形缓冲 + ASRC**：每路一个环形缓冲，目标水位 Windows 默认 60 ms、macOS 默认 50 ms；控制器按毫秒误差修正 ±0.2%，足够长期拉住水位，又听不出音高变化。
- **EQ 在增益之前**：滤波器系数只跟频率和 dB 有关，与音量无关。放在增益前，调音量不会改变频响曲线，也不会重算系数。系数整组原子替换，避免音频线程读到“半新半旧”的系数导致爆音。
- **热插拔不重建引擎**：设备增删由事件监听 + 350 ms 去抖处理，掉线只断那一路，空槽位运行中直接接管；改变通道数走原地增删，只重开设备真的变了的那一路，其余输出不中断（v0.1.6 起）。
- **自检看帧数**：`--probe-outputs` 与界面按钮都统计真实渲染回调帧数，不把 `Start()` 的返回值当成“有声”。

## 源码与构建

```text
duocast/
├─ duocast-mac/   macOS 客户端（SwiftUI + CoreAudio，完整源码）
├─ duocast/       Windows 客户端（C# / .NET 8 / WPF / NAudio）
├─ beam/          跨网络中转传文件的实验工具（Go），与本产品解耦
├─ docs/          研究笔记、实验记录与界面截图
└─ README.md
```

仓库中的 `duocast/` 已同步到 v0.1.21（含 `src/DuoCast.Core/Licensing/` 授权层、`Platform/PowerSettingParser.cs` 电源设置解析与 169 个 Core 单测）；对应的完整源码包为 Release 的 [DuoCast-v0.1.21-source.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.21-windows/DuoCast-v0.1.21-source.zip)。

### macOS

需要 macOS 14.2+ 与 Xcode 命令行工具：

```bash
cd duocast-mac
./build.sh
open build/DuoCast.app
```

### Windows

需要 .NET 8 SDK。使用 v0.1.21 源码包：

```powershell
dotnet build DuoCast.sln -c Release
dotnet test DuoCast.sln -c Release
```

## Release 命名

Release 标题统一按「产品 + 版本 + 平台 + 架构」命名：

```text
DuoCast v<版本> — macOS (Apple Silicon)
DuoCast v<版本> — Windows (x64, portable)
```

当前十九个 Release：

| Release | 平台 | 说明 |
| --- | --- | --- |
| [DuoCast v0.1.21 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.21-windows) | Windows | 当前 Latest；补齐显示器休眠停止分发（对齐 macOS 的 screensDidSleepNotification，状态栏按原因分文案），169 个单测 + 完整源码 |
| [DuoCast v0.1.20 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.20-windows) | Windows | 官方构建接入 7 天试用 + 激活码，按真实 Meteor Store 协议重写客户端授权层（Ed25519 验签、设备指纹、时钟保护、到期停分发），162 个单测 + 完整源码 |
| [DuoCast v0.1.19 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.19-windows) | Windows | 命令行输出自检阶段 1 对齐 mac（0.6 s），发布包补入 GPL-3.0 许可证，145 个单测 + 完整源码 |
| [DuoCast v0.1.18 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.18-windows) | Windows | 修掉锁文件 RID 错配，源码包可干净 restore / build / test，145 个单测 + 完整源码 |
| [DuoCast v0.1.17 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.17-windows) | Windows | 静音提示条对齐 mac 0.2 的 permissionHint（3 秒无信号给可操作出路），145 个单测 + 完整源码 |
| [DuoCast v0.1.16 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.16-windows) | Windows | 默认缓冲 60 → 50 ms 对齐 mac 0.2，状态栏常驻「缓冲 N ms」，138 个单测 + 完整源码 |
| [DuoCast v0.1.15 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.15-windows) | Windows | 文件正常播完显示「播放结束。」（不再误报设备异常），138 个单测 + 完整源码 |
| [DuoCast v0.1.14 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.14-windows) | Windows | 采集设备 `E_ACCESSDENIED` 换成可操作提示（隐私设置/设备被独占），138 个单测 + 完整源码 |
| [DuoCast v0.1.13 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.13-windows) | Windows | 设备变化状态机对齐：接入/切换失败继续重连、零设备启动后接管、退避期间取消或接力陈旧任务；真机矩阵 3/4 通过，130 个单测 + 完整源码 |
| [DuoCast v0.1.12 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.12-windows) | Windows | 单路起步失败容错：一路端点被独占时其它路继续、失败路自动重连，文件模式也启用通道级恢复，130 个单测 + 完整源码 |
| [DuoCast v0.1.11 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.11-windows) | Windows | 采集设备切换停分发、丢失回退默认输入、首次启动选默认输入、采集格式标签，130 个单测 + 完整源码 |
| [DuoCast v0.1.10 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.10-windows) | Windows | 50 ms 缓冲档与采集格式显示对齐 macOS 0.2、130 个单测 + 完整源码 |
| [DuoCast v0.1.9 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.9-windows) | Windows | 自动重连对齐 macOS 0.2（5 次 / 无数据流重开）、125 个单测 + 完整源码 |
| [DuoCast v0.1.8 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.8-windows) | Windows | 开机自启静默到托盘、125 个单测 + 完整源码 |
| [DuoCast v0.1.7 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.7-windows) | Windows | 环形缓冲末帧与损坏设置空引用修复、120 个单测 + 完整源码 |
| [DuoCast v0.1.6 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.6-windows) | Windows | 运行中增删通道不中断、空闲自动停止、按设备 EQ 档案、按 App 采集与中转端点、70 个单测 + 完整源码 |
| [DuoCast v0.1.4 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.4-windows) | Windows | 三路布局、按 App 采集、状态机与自动重连、57 个单测、SBOM + 完整源码 |
| [DuoCast v0.1.1 — macOS (Apple Silicon)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.1) | macOS | 补上应用图标 |
| [DuoCast v0.1.0 — macOS (Apple Silicon)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.0) | macOS | 首个可运行版本 |

v0.1.21 的 Release 构建为 0 警告 / 0 错误，169 个 Core 单测全部通过（新增 7 项电源设置解析单测）；真机向主窗口发合成 `WM_POWERBROADCAST` 验证显示器休眠：关闭显示器即停止分发并显示「显示器已休眠，分发已停止。」，变暗 / 点亮 / 别的 GUID 不触发，关闭「锁屏 / 休眠时自动停止」时不拦；真显示器休眠与真锁屏仍未实测。v0.1.20 的 Release 构建为 0 警告 / 0 错误，162 个 Core 单测全部通过（含 18 项授权单测，其中一条用真实生产租约做 Ed25519 验签）；真机走通首次领取 7 天试用、重启 refresh、无效激活码错误映射、UI 解绑本机、锁定态「开始分发」与 `--play` 拦截、删掉本地授权文件后领回同一到期日试用并正常分发。v0.1.16 的 Release 构建为 0 警告 / 0 错误，138 个 Core 单测全部通过；便携包双路 50 ms 冒烟 20 秒，A/B 欠载均为 0，水位 47.4 / 48.5 ms，状态栏「缓冲 50 ms」。删除配置冷启动会写入 `bufferMs=50`，恢复 60 的旧配置仍显示 60。50 ms 档另做过 12.7 分钟真机循环播放（761 个采样秒），0 欠载、最大水位 58.1 ms。v0.1.13 的设备变化矩阵仍是 3/4：零输出设备启动需管理员禁用 PnP 设备；采集模式正常出声与单路失败因本机麦克风仍被拒未覆盖。

Tag 是创建时的历史标识，已经发布的 tag 不移动；Release 标题和资产名负责把平台、架构说清楚。后续新版本建议统一使用 `v<版本>-macos` / `v<版本>-windows` 的 tag 格式。

## 已知限制

1. **两副蓝牙耳机不能同时出声**。A2DP 在同一控制器上通常只维持一路活动音频流；第二副请用 USB 蓝牙发射器或有线 / USB 声卡。
2. **通道上限 3**。每多一路就多一个实时输出单元、一套 EQ 和一条重采样路径。
3. **改变通道数不会再断播**（v0.1.6 起），但增删的那一路本身仍要重新打开设备，正在放的内容会有一次极短的间隙。
4. **Windows 包未签名**。当前没有 Authenticode 证书，SmartScreen 会提示风险；请从本仓库 Release 下载并核对 SHA256。
5. **macOS 包未公证**。当前为 ad-hoc 签名，首次打开需要右键 →「打开」。
6. **Windows 按 App 采集有版本门槛**。需要 Windows 10 Build 20348+ 或 Windows 11；版本不足时该入口会置灰并说明原因。
7. **Windows 系统回环保留原声**。这是 WASAPI 的协议行为，彻底消掉需要虚拟声卡、按 App 采集或中转端点，见上文。
8. **均衡器是立体声联动**。同一声道的 L / R 用同一组系数，没有做左右耳独立 EQ。
9. **官方构建的试用与激活需要联网**。首次试用与激活必须联网，没有本地离线试用兜底；离线时只能使用已签名的有效租约。目前没有真实付费激活码，付费激活、3 台上限、被网站撤销后的界面提示仅在单测与协议探针层覆盖。

## 常见问题

| 现象 | 先检查 |
| --- | --- |
| 点了开始，但没有声音 | 那一路的设备是否选对、通道增益是否被拉低、系统是否把该端点静音 |
| 系统声音有回声 / 多一遍 | Windows 回环原声未消掉；改用采集设备模式、按 App 采集或中转端点 |
| 第二副蓝牙耳机没声 | A2DP 单流限制；换 USB 蓝牙发射器或有线耳机 |
| 两路有先后 | 延迟加在有线 / 内置扬声器那一路，不要加在蓝牙上 |
| 电平一直是 0，但显示运行中 | 检查采集端点是否跟默认输出一致；Windows v0.1.6 会自动跟随，仍为 0 时看日志 |
| 关窗后找不到应用 | 应用还在托盘 / 菜单栏；用全局快捷键或右键菜单唤回 |
| macOS 提示“已损坏” | 右键 →「打开」，或执行 `xattr -dr com.apple.quarantine` |
| Windows 提示 SmartScreen | 「更多信息」→「仍要运行」；先核对 SHA256 |

## 文档

- macOS 实现细节、踩坑记录与实测数据：[duocast-mac/README.md](duocast-mac/README.md)
- Windows 功能对齐规格：[duocast/PARITY-SPEC.md](duocast/PARITY-SPEC.md)
- 版本说明、实验记录与截图：[docs/](docs/)

## 试用与激活（官方构建）与 GPL-3.0

官方构建（Windows 版先行，v0.1.20 起）提供 **7 天免费试用**：首次启动联网自动领取；试用期满后暂停「开始分发」，但**设置与数据全部保留**，在「试用与激活」窗口输入激活码即可恢复。建议价 **¥9.9（待最终确认）**，一个激活码最多绑定 **3 台设备**，换机前在旧设备点「解绑本机」释放名额（解绑后本机不会自动重新领取试用）。

授权按 Meteor Store 的签名租约协议实现：

- 接口：`POST https://www.imagentx.top/api/software-licenses/{trial,activate,refresh,deactivate}`（`productId=duocast`）；base URL 可用环境变量 `DUOCAST_LICENSE_API_BASE` 覆盖（仅 https），客户端不内置任何密钥。
- 服务端用 Ed25519 私钥签发离线租约（`MSL1.<base64url(payload)>.<base64url(签名)>`），客户端用内置生产公钥（SHA-256 指纹 `feea02bdbb70c8aad874eb326b3ba601f825a3ceaf039254aaa1091288ca424e`）验签，校验产品、设备指纹、有效期与 7 天租约上限；**租约本身就是离线有效期**（试用 7 天），没有额外的离线宽限。
- 设备指纹为 `SHA-256(Windows MachineGuid)`：删掉本地授权文件不能重置试用。
- 首次试用与激活需要联网；之后应用运行期间每 6 小时后台续验（非放行状态每 5 分钟）。服务端明确拒绝（设备被撤销、激活码无效等）会立即停止放行并弹出激活窗；断网或服务端 5xx 时保留现有租约且不延长，租约到期前仍可离线使用。
- 本机时间与租约签发时间偏差超过 300 秒会被拒绝（需校准系统时间）；时钟回拨不会让过期租约复活。

**诚实说明：DuoCast 源码按 GPL-3.0 开放。** 激活门定位的是**官方构建与支持权益**（官方打包、更新与售后支持），不是对源码本身收费，也不能限制你行使 GPL-3.0 赋予的权利：你可以 fork 源码、**去掉激活门**自行构建使用；分发修改版时，必须按 GPL-3.0 以同一许可证提供对应源码。macOS 版是否同步接入激活待确认。

## 许可证

[GNU General Public License v3.0](LICENSE)（GPL-3.0）。从 v0.1.19 起，Windows 便携包内附 `LICENSE.txt`、源码包根目录附 `LICENSE`。








