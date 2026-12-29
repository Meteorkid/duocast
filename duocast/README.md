# DuoCast · Windows 版

同一路音频同时送到多个输出设备（1–3 路），每路独立的音量、延迟与 10 段均衡。
C# / .NET 8 / WPF / NAudio，原生 WASAPI。

当前版本 **0.1.21**。完整功能说明、版本演进与实测记录见
[`src/duocast/README-WINDOWS.md`](src/duocast/README-WINDOWS.md)；
与 macOS 0.2 的逐项行为对照见 [`docs/PARITY-MATRIX.md`](../docs/PARITY-MATRIX.md)。

## 结构

```
duocast/
├─ DuoCast.sln
├─ Directory.Build.props          统一 TargetFramework / 版本属性
├─ src/
│  ├─ DuoCast.Core/               纯逻辑：设置、设备 EQ 解析、环形缓冲、重连策略、静音判定、电源设置解析（Platform/）、授权状态机（Licensing/）
│  └─ duocast/                    WPF 界面 + WASAPI 引擎（AudioEngine / ChannelOutput / 回环与进程回环）
├─ tests/
│  ├─ DuoCast.Core.Tests/         169 个单测（xUnit）
│  └─ *Probe/                     真机探针：热插拔、回环、默认设备、渲染帧
└─ packaging/                     便携包构建、校验、SBOM
```

## 构建与测试

```powershell
dotnet restore DuoCast.sln --locked-mode
dotnet build DuoCast.sln -c Release -warnaserror
dotnet test  DuoCast.sln -c Release --no-build
```

打便携包：

```powershell
pwsh packaging/Build-Portable.ps1 -Version 0.1.21 -Runtime win-x64 -OutputRoot ..\artifacts
```

## 三种输入源

- **系统音频**：WASAPI 回环采默认输出的整机混音；也可切到「选定 App」走进程回环（Windows 11 / Build 20348+），只采指定进程。
- **采集设备**：任意输入端点（麦克风 / 声卡输入 / 虚拟设备），运行中可切换，设备丢失回退默认输入。
- **本地文件**：WAV / MP3 等，支持循环；自然播完显示「播放结束。」。

## 已知平台差异（相对 macOS 0.2）

1. 系统回环采的就是默认输出，输出到同一端点会自捕获啸叫，所以系统模式下默认输出会被回路闸门跳过并提示改用「选定 App」；macOS 的 process tap 能在采集时静音源进程，因此可以直接送默认输出。
2. 通道增删：macOS 会停止分发，Windows 从 0.1.6 起运行中不断流。
3. 托盘是 macOS 菜单栏的超集；Windows 另有可关闭的空闲自动停止。
4. 试用与激活：macOS 0.2 没有授权层；Windows 官方构建自 v0.1.20 起接入 Meteor Store 7 天试用 + 激活码（GPL-3.0 下只约束官方构建，可自行构建去掉授权门）。

## 试用与激活（官方构建）

Windows 官方构建带 7 天免费试用与激活码（最多绑定 3 台设备，可在激活窗解绑本机）。授权由 Meteor Store 服务端签发 Ed25519 签名的离线租约（`MSL1.` 前缀，绑定设备指纹），客户端用内置生产公钥验签；首次试用与激活需联网，签名租约即离线有效期（试用 7 天，无额外离线宽限）。租约到期或服务端撤销后暂停「开始分发」，设置与数据保留。相关代码在 `src/DuoCast.Core/Licensing/`（`SoftwareLicense.cs` / `SoftwareLicenseClient.cs` / `LicenseSession.cs` / `DeviceIdentity.cs`）与 `src/duocast/LicenseStore.cs`、`LicenseWindow.xaml(.cs)`；协议与真机验收记录见 `src/duocast/README-WINDOWS.md` 第 31 节。依赖 `BouncyCastle.Cryptography 2.6.2`（已在 `packages.lock.json` 锁定）。

## 许可

GPL-3.0，见仓库根目录 [LICENSE](../LICENSE)；分发的便携包与源码包内也各带一份（LICENSE.txt / LICENSE）。
