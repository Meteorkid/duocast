<p align="center">
  <img src="duocast-mac/docs/icon.png" width="104" alt="DuoCast 应用图标">
</p>

# DuoCast

**一台电脑，多副耳机，同一首歌。**

把同一路声音同时送到 1–3 个输出端点。每一路独立调音量、延迟和 10 段均衡，不用互相迁就。

## 两个平台，均已发布

| 平台 | 当前版本 | 架构 | 下载 | 系统要求 |
| --- | --- | --- | --- | --- |
| **macOS** | v0.1.1 | Apple Silicon（arm64） | [DuoCast-0.1.1-macOS-arm64.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.1/DuoCast-0.1.1-macOS-arm64.zip) | macOS 14.2+ |
| **Windows** | v0.1.4 | x64 | [DuoCast-v0.1.4-win-x64-portable.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.4-windows/DuoCast-v0.1.4-win-x64-portable.zip) | Windows 10/11 x64 |

完整 Release 列表见 [Releases](https://github.com/Meteorkid/duocast/releases)。

两个平台是**独立实现**：macOS 使用 SwiftUI + CoreAudio，Windows 使用 C# / .NET 8 / WPF / NAudio。音频设备层本来就是平台专有的，强行共用一套 UI 框架不会带来复用，只会让两边都难调试。

## 它能做什么

| 能力 | 说明 |
| --- | --- |
| **1–3 路输出** | 同一路声音送到多个已就绪的播放端点 |
| **每路独立参数** | 音量 0–120%、静音、延迟 0–300 ms、10 段均衡（31 Hz–16 kHz，±12 dB） |
| **系统声音 / 本地文件** | 直接分发正在播放的声音，或用本地文件做链路自测 |
| **按 App 采集** | 只把选中的 App 分出去，其他提示音不跟着跑 |
| **设备记忆** | 每副耳机记住自己的音量、延迟和 EQ，换回来自动恢复 |
| **设备热插拔** | 插上设备自动接管，拔掉只断那一路，其他路继续 |
| **常驻控制** | 菜单栏 / 托盘图标、全局快捷键、关窗口不退出 |
| **锁屏自动停止** | 锁屏或休眠时停止分发，唤醒后不自动恢复 |
| **输出自检** | 检查端点是否真的在拉数据，区分“启动成功”和“真的有声音” |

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

### Windows

1. 下载 [DuoCast-v0.1.4-win-x64-portable.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.4-windows/DuoCast-v0.1.4-win-x64-portable.zip)。
2. 解压到任意目录，运行 `DuoCast.exe`。这是自包含便携包，**不需要安装 .NET 运行时**。
3. 当前构建未做 Authenticode 签名。SmartScreen 提示「Windows 已保护你的电脑」时，点「更多信息」→「仍要运行」。
4. 建议先核对 SHA256：`3c7acae4c732b89349ff4b3b8a6ca524cf299fc11bed55acb81184ac510829d1`。

Windows 版默认常驻托盘，关闭窗口不会退出。配置在 `%AppData%\DuoCast\settings.json`，日志在 `%AppData%\DuoCast\logs\`。

## 使用

1. **选输入源**：系统声音或本地文件；Windows 还支持「采集设备」和按 App 采集。
2. **选输出设备**：每一路各选一个端点。默认会按「系统默认优先、互不重复」自动填好。
3. **点「开始分发」**，然后用任意 App 放歌。
4. **调参数**：每路的音量、延迟、EQ 互不影响，参数会记在对应设备名下。

### 延迟怎么调

蓝牙耳机通常有 100–200 ms 的固有延迟，有线几乎为零。延迟要**加在有线 / 内置扬声器那几路上**，把它们拖到和蓝牙一致；加在蓝牙上是越调越错。判断标准：让同一个人同时听两副耳机，调到听不出先后。

### 关掉窗口之后

关窗口不退出应用——窗口只是控制面板。可以从菜单栏 / 托盘图标、Dock / 任务栏右键菜单，或全局快捷键（macOS 默认 `⌃⌥⌘D`，Windows 默认 `Ctrl+Alt+Shift+D`）重新打开或启停。

## 两个平台的差异

| 项 | macOS | Windows |
| --- | --- | --- |
| 界面 | SwiftUI | WPF |
| 音频输出 | CoreAudio `AUHAL`，每路一个 AudioUnit | NAudio `WasapiOut`，每路一个渲染流 |
| 系统声音采集 | CoreAudio Process Tap，不需要虚拟声卡 | WASAPI 回环，原设备仍会出声 |
| 避免原声重复 | `mutedWhenTapped`，采集期间自动静音源进程 | 需用虚拟声卡 +「采集设备」模式，或按 App 采集并正确路由 |
| 按 App 采集 | 支持，按进程对象匹配 | 支持，使用进程回环；要求 Windows 10 Build 20348+ 或 Windows 11 |
| 额外输入源 | 系统声音 / 本地文件 | 系统声音 / 采集设备 / 本地文件 |
| 设备热插拔 | CoreAudio 属性监听，350 ms 去抖 | `IMMNotificationClient`，350 ms 去抖 |
| 分发方式 | `.app`（ad-hoc 签名） | 便携 zip（未签名） |

### Windows 的两个硬限制

1. **系统回环会保留原声。** Windows 没有 macOS 的 `mutedWhenTapped`，`WasapiLoopbackCapture` 只是复制一份正在播放的音频，原设备仍会出声。要彻底避免重复，使用 VB-CABLE 一类虚拟声卡走「采集设备」模式，或使用「按 App 采集」并按正确路由配置。
2. **采集端点不能同时作为输出。** 系统回环采的是端点混音，如果把某一路输出指到正在采集的端点，会形成回路，轻则音量叠加，重则啸叫。程序会在启动时拦下这种配置，并在卡片上标红说明。

## Release 命名

Release 标题统一按「产品 + 版本 + 平台 + 架构」命名：

```text
DuoCast v<版本> — macOS (Apple Silicon)
DuoCast v<版本> — Windows (x64, portable)
```

当前三个 Release：

| Release | 平台 | 说明 |
| --- | --- | --- |
| [DuoCast v0.1.0 — macOS (Apple Silicon)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.0) | macOS | 首个可运行版本 |
| [DuoCast v0.1.1 — macOS (Apple Silicon)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.1) | macOS | 补上应用图标 |
| [DuoCast v0.1.4 — Windows (x64, portable)](https://github.com/Meteorkid/duocast/releases/tag/v0.1.4-windows) | Windows | 自包含便携包，含完整源码与校验文件 |

Tag 是创建时的历史标识，已经发布的 tag 不移动；Release 标题负责把平台和架构说清楚。后续新版本建议统一使用 `v<版本>-macos` / `v<版本>-windows` 的 tag 格式。

## 仓库结构

```text
duocast/
├─ duocast-mac/          macOS 客户端（SwiftUI + CoreAudio）
├─ duocast/              Windows 客户端（C# / .NET 8 / WPF / NAudio）
├─ beam/                 跨网络中转传文件的实验工具（Go），与本产品解耦
├─ docs/                 研究笔记与实验记录
└─ README.md
```

Windows v0.1.4 的完整源码当前也随 Release 提供（[DuoCast-v0.1.4-source.zip](https://github.com/Meteorkid/duocast/releases/download/v0.1.4-windows/DuoCast-v0.1.4-source.zip)）；迁移分支合并后，源码会落在 `duocast/` 目录。

## 从源码构建

### macOS

需要 macOS 14.2+ 与 Xcode 命令行工具：

```bash
cd duocast-mac
./build.sh
open build/DuoCast.app
```

### Windows

需要 .NET 8 SDK。使用 v0.1.4 源码包时：

```powershell
dotnet build DuoCast.sln -c Release
dotnet test DuoCast.sln -c Release
```

## 已知限制

1. **两副蓝牙耳机不能同时出声**。蓝牙经典音频（A2DP）在同一控制器上通常只维持一路活动音频流。第二副无线耳机建议配 USB 蓝牙音频发射器，或改用有线 / USB 声卡。
2. **通道上限 3**。每多一路就多一个实时输出单元、一套 EQ 和一条重采样路径。
3. **增删通道会停止分发**。设备热插拔可以在运行中接管，但改变通道数需要重建引擎的通道数组。
4. **Windows 包未签名**。当前没有 Authenticode 证书，SmartScreen 会提示风险；请从本仓库 Release 下载并核对 SHA256。
5. **macOS 包未公证**。当前为 ad-hoc 签名，首次打开需要右键 →「打开」。
6. **Windows 按 App 采集有版本门槛**。需要 Windows 10 Build 20348+ 或 Windows 11；版本不足时该入口会置灰并说明原因。

## 文档

- macOS 实现细节、踩坑记录与实测数据：[duocast-mac/README.md](duocast-mac/README.md)
- Windows 功能对齐规格：[duocast/PARITY-SPEC.md](duocast/PARITY-SPEC.md)
- 版本说明与发布检查：[docs/](docs/)

## 许可证

暂未指定许可证，默认保留所有权利。如需复用请先联系作者。
