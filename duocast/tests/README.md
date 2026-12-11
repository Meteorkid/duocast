# 测试与工具脚本

都是对着本机实机跑的，路径写死成这台机器的位置（`C:\Users\ASUS\...`），换机器要改。
脚本统一存成 **UTF-8 with BOM**——Windows PowerShell 5.1 按 ANSI 读无 BOM 的 .ps1，
中文会被拆成乱码进而导致语法错误。

| 脚本 | 用途 |
| --- | --- |
| `test-regress3.ps1` | 三路 30 秒回归：欠载、水位、峰值 |
| `test-cpu.ps1` | 1/2/3 路的 CPU 与内存（预热 10 s 后取 20 s 增量，避免把启动 JIT 算进去） |
| `test-single.ps1` | 单路三轮，看冷启动水位收敛与漂移是否饱和 |
| `test-channel-add.ps1` | 先压成 2 路再拉到 3 路，验证新槽位是否自动补设备 |
| `test-mute-order.ps1` | 「先启动、后播放」时静音自检是否还乱静音 |
| `test-soak.ps1` | 长跑压测：两路循环，逐秒采样欠载/水位/漂移 |
| `make-icon.py` | 生成 `duocast/Assets/duocast.ico`（7 个尺寸，纯标准库，不依赖 Pillow） |
| `MenuStyleProbe/` | 最小 WPF 工程：复现「MenuItem 样式套到 Separator」的崩溃，并验证修复后不再抛 |
| `RenderProbe/` | 最小 WPF 渲染探针：报 `RenderCapability.Tier`、把窗口自己 `RenderTargetBitmap` 一遍、和上屏效果对照 |
| `inspect-window.py` | 纯 ctypes 查窗口实况：可见性、位置尺寸、是否完全在屏幕外、DWM 是否隐藏、有无模态框 |
| `shot-app.py` | 找 DuoCast 窗口 → 前置 → 截全屏 → 统计客户区纯黑比例，直接给「黑屏 / 有内容」的结论 |
| `first-frame.py` | 从进程启动到画出第一帧的耗时（判断「打开要黑几秒」） |
| `test-takeover.py` | 用 `NtSuspendProcess` 挂起旧实例，验证「旧实例卡死 → 新实例接管」 |
| `grab.py` | 纯 ctypes 截屏（全屏或指定窗口），把 DIB 写成 BMP |
| `AudioProbe/` | 列出所有 Render 端点的会话、进程、峰值与状态，回答「声音到底在哪个端点」 |
| `LoopbackProbe/` | 用 NAudio 自带 `WasapiLoopbackCapture` 采默认端点，与 DuoCast 自写实现对照 |
| `ToneLoopProbe/` | 受控实验：向默认端点播已知正弦波（0.3 增益）并同时回环采集 |
| `DefaultDeviceProbe/` | 切换系统默认输出设备（`IPolicyConfig::SetDefaultEndpoint`），验证自动跟随 |
| `HotplugProbe/` | 热插拔恢复矩阵：用独占模式占端点制造 `0x8889000A`，直接驱动真实 `AudioEngine` 验「接入失败后恢复 / 退避期间清空槽位 / 退避期间换设备」 |

### 为什么有一堆 Python 而不是 PowerShell

本机 PowerShell 安全策略禁止 `Add-Type`（不给编译加载 .NET 代码），
`System.Drawing` 也加载不了，所以截屏、查窗口这些只能用 `ctypes` 直接调 user32/gdi32。
另外 `PrintWindow` 抓 WPF 硬件渲染的窗口经常返回全黑——**不能**用它判断「界面是不是黑的」，
必须把窗口提到前台再截全屏。

约定：

- `DUOCAST_DEBUG=1` 时程序每秒往 stderr 打一行 `metrics`，脚本全部靠解析这一行取数；
- 进程用 `Start-Process -PassThru` 拉起、测完 `Stop-Process`；注意**不要**用后台任务跨调用
  持有进程，本环境的进程会随命令结束被回收；
- 单条命令上限 10 分钟，所以长跑取 9 分 15 秒一轮、跑两轮。
