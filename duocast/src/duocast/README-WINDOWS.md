# DuoCast Windows 版：实现说明与实测记录

对照 `PARITY-SPEC.md` 落地 M1–M4 的结果、Windows 上的定标过程、以及哪些东西**没能在本机验证**。

- 工程：`duocast/`（.NET 8 / WPF / NAudio 2.2.1），`dotnet build` 0 错误 0 警告
- 实测机器：Windows 11 + 3 个真实端点（USB 耳机 iKF-影刺 Pro / Realtek 扬声器 / HDMI 显示器音频）

---

## 1. 三个硬点的实际结论

### 5.1 原声会重复播放 —— 方案 A 在这台机器上不可用，但机制已经建好

先纠正一个容易搞错的预期：**Windows 的 WASAPI 回环取的是端点混音之后的数据**，
所以「把播放会话静音」和「回环采集到声音」在原理上互斥——静音会话，回环采到的就是静音。

这不是猜测，是实测的：

```
metrics peak A 0.1560 B 0.1040 | ... | mute off          ← 静音前，采集有信号
metrics peak A 0.0000 B 0.0000 | ... | mute 已自动放开     ← 静音后，采集塌成 0
```

因此 `OriginalAudioMute` 里那套**自检**不是可选项，而是方案 A 能否落地的前提：

1. 采集先跑 500 ms，量基线峰值（低于 0.01 视为「本来就没声音」，不下结论）
2. 静音所有目标会话，再量 400 ms
3. 峰值塌到基线 5% 以下 → 判定「静音会连采集一起静音」，**立刻恢复静音**、
   钉住结论、不再重试，并通过状态栏 + 常驻标记告知用户

界面上表现为源描述变成 `系统音频回环（默认输出）· 原输出未能静音（主设备会同时出声）`。

**要真正消掉重复播放，只有两条路**：装虚拟声卡（VB-CABLE 等）后走「采集设备」模式，
或者接受主设备同时出声。前者是规格里的方案 B，代码已经支持——「采集设备」模式本来就是
从任意采集端点取音，和虚拟声卡天然配合。

### 5.2 按 App 采集 —— 进程回环，两个坑都真实存在

**坑一：套间。** `ActivateAudioInterfaceAsync` 的完成回调跑在 MTA，拿回来的接口指针
属于 MTA。若在 STA（界面线程）上激活，激活本身会 success，但**第一次调 `Initialize`
就以 `E_NOINTERFACE` 失败**：

```
Unable to cast COM object of type 'System.__ComObject' to interface type 'DuoCast.Audio.IAudioClient'.
... failed due to error: 不支持此接口 (0x80004002)
   at DuoCast.Audio.IAudioClient.Initialize(...)
```

报错信息长得像「系统不给 IAudioClient」，实际是套间搞错了。修法是把激活、`Initialize`、
`Start`、`Stop`、`Dispose` 全部收敛到一个 `OnMta(...)` 里执行（已在 MTA 就原地跑）。

**坑二：版本门槛不能用 `Environment.OSVersion`。** 没有在应用程序清单里声明 supportedOS 时，
系统会把版本号伪装成 6.2.9200（Build 9200），于是「需要 Build 20348+」在所有机器上都判不成立，
功能被自己挡在门外。改用 `ntdll!RtlGetVersion`（`Platform/WindowsVersion.cs`）。

**坑三（规格 F6）：无会话必须报错。** 进程回环对「没有音频会话的进程」照样激活成功，
然后一声不响输出静音。启动前先问一句 `ProcessAudio.AnyHasSession(pids)`，没有就抛异常：

```
System.InvalidOperationException: 选定的 App 当前没有音频会话。请先在目标 App 里播放声音，或改回「全部 App」。
```

v0.1.5 起，列表不再返回「每个 PID 一条」，而是枚举**全部 Active 输出端点**上的会话，
按可执行文件路径归并成 App。浏览器/Electron 的多个进程会显示为一条，采集时组内所有
有会话的 PID 一起进进程回环。持久化也从 PID/进程名改为「可执行文件路径 + 显示名」，
PID 被系统复用不会再把无关进程采进来；旧配置的进程名会在第一次打开选择面板时迁成 App 键。

### 5.3 标定 —— 规格里那句「不要照搬 50 ms」是对的，但要连标定链一起改

最初版本照抄 mac 的「水位对齐 0」思路：喂数据线程按 1:1 实时速度送料，环形缓冲只维持个位数毫秒。
实测欠载每秒线性涨 370 ms。**四个原因叠在一起**，只修第一个是不够的：

| # | 病因 | 修法 |
| --- | --- | --- |
| 1 | 系统定时器精度 15.6 ms，`Thread.Sleep(5)` 被凑整，泵只按约 1/3 速度送料 | `timeBeginPeriod(1)`（停分发时 `timeEndPeriod` 还回去） |
| 2 | 一次读 100 ms 冲爆缓冲（后来是 10.7 ms，因为 `Math.Max(512, …)`） | 按 5 ms 一块喂 |
| 3 | **水位目标错误地复用了 `BufferMs`（10 ms）** | 拆成两只旋钮：`BufferMs` 只管 WasapiOut 那层，`QueueTargetMs` 才是水位 = 端到端延迟，默认 60 ms |
| 4 | 喂数据线程「对齐实时」而不是「领先实时」 | 泵恒定领先 `QueueTargetMs`，起手就把缓冲灌满，抖动由这 60 ms 全吸收 |

第 4 条还有个副作用是好事：用户运行中调大「延迟」时领先量变大，泵会自动抢跑把水位补上，
不用重开输出流。

**另外两个数据泵的坑**（都会伪装成「漂移一直在跑」）：

- 漂移控制器按**毫秒误差**定标（误差 50 ms 对应满量程 ±0.2%）。按帧数乘系数的话，
  块状喂数据时误差动辄上千帧，控制器长期饱和，于是恒定 1.002 倍速抽干缓冲。
- 文件循环回卷时不能 `continue` 跳过节奏控制——每循环一次白送一块数据，
  4 秒的测试音 14 秒内循环 3 次，水位凭空多出 15 ms，读数上表现为「漂移恒偏 +500 ppm」。

最后，**采集侧也要标定**：`WasapiLoopbackCapture` 把采集缓冲长度写死成 100 ms（驱动常压到 60 ms），
一块 60 ms 意味着两次回调之间缓冲要凭空撑过 60 ms——水位 60 ms 时每逢间隙必然欠载，
而且只会在「非默认声卡那几路」暴露（默认声卡那路与采集同源，回调停顿时它自己也不拉数据，反而看不出来）。
`Audio/LoopbackCapture.cs` 继承 `WasapiCapture` 把缓冲改成 20 ms、再补上 `Loopback` 标志后：

```
cap chunks/s 100 frames 48000 maxgap 10.6 ms   ← 驱动实际给 10 ms
```

---

## 2. 代码结构

| 文件 | 职责 |
| --- | --- |
| `Audio/AudioEngine.cs` | 输入源编排（系统回环 / 按 App / 采集设备 / 文件）、通道增删、喂数据线程、诊断指标 |
| `Audio/ChannelOutput.cs` | 单路输出：环形缓冲 + `WasapiOut` + 增益 + 10 段 EQ + ASRC 漂移补偿 + 渲染帧计数 |
| `Audio/StereoRing.cs` | 交错立体声环形缓冲，线性插值亚采样读取 |
| `Audio/LoopbackCapture.cs` | 20 ms 缓冲的回环采集（`WasapiCapture` + Loopback 标志） |
| `Audio/ProcessLoopbackCapture.cs` | 进程回环（`ActivateAudioInterfaceAsync` + `VAD\Process_Loopback`），多进程混合 |
| `Audio/OriginalAudioMute.cs` | 方案 A：会话静音 + 自检 + 周期补挂；`Sessions` / `Session` 走 NAudio 封装 |
| `Audio/ProcessAudio.cs` | 枚举全部 Active 输出端点的 App 会话、按可执行文件路径归并、按稳定 App 键恢复 PID、`AnyHasSession` |
| `Audio/Devices.cs` | 端点枚举 / 排序 / `EndpointWatcher`（`IMMNotificationClient` + 350 ms 去抖） |
| `UI/ChannelCard.xaml(.cs)` | 通道卡片（设备选择、音量、静音、延迟、移除、实时读数） |
| `UI/TrayIcon.cs` | 托盘图标（运行中实心 / 待机空心） |
| `Platform/GlobalHotKey.cs` | `RegisterHotKey` + 隐藏窗口 |
| `Platform/PowerWatcher.cs` | 锁屏 / 休眠 / 显示器休眠监听（v0.1.21 补显示器休眠） |
| `Platform/WindowsVersion.cs` | `RtlGetVersion`，绕过版本伪装 |
| `Cli/CliOptions.cs` / `Cli/Probe.cs` | 命令行入口与 `--probe-outputs` 端点自检（两阶段：逐个 + 同时） |

`AppSettings` 按 **`MMDevice.ID`** 记忆每台设备的音量 / 延迟 / EQ，另外保留
`Channels[]`（通道槽位）与 `Devices{}`（设备记忆）两层，旧字段只用于平滑迁移。

---

## 3. 命令行

```powershell
DuoCast.exe --probe-outputs                  # 端点自检：先逐个，再全部同时打开
DuoCast.exe --system                         # 分发系统声音
DuoCast.exe --tap-apps 1234,5678             # 只采这两个进程
DuoCast.exe --play "D:\music.wav" --channels 3
DuoCast.exe --play "D:\music.wav" --close-window 5
DuoCast.exe --autostart                    # 开机自启入口：只进托盘，不弹窗、不自动分发
$env:DUOCAST_DEBUG=1; DuoCast.exe --system   # 每秒往 stderr 打一行 metrics（+ 日志与诊断）
```

`metrics` 一行的格式：

```
metrics peak A 0.1560 B 0.1040 C 0.0600 | underrun A 0.0 B 0.0 C 0.0 ms |
drift A +0.0ppm B +0.0ppm C +0.0ppm | buffered A 60.0 B 60.0 C 60.0 / 60 ms | mute unavailable
```

`buffered` 是环形缓冲的实际水位、`/ 60 ms` 是目标值；`mute` 三态为 `on` / `off` / `unavailable`。

---

## 4. 实测数据

| 场景 | 结果 |
| --- | --- |
| `--probe-outputs`，3 个端点 | 阶段 1 逐个：8640 / 12480 / 12480 帧（0.8 s）；阶段 2 同时：24960 / 21120 / 21120 帧（1.2 s），3/3 通过 |
| 文件分发 × 2 路，12 秒 | 欠载 0.0 ms，水位 58–75 ms（目标 60），漂移 +155 … +700 ppm 未饱和 |
| 文件分发 × 3 路（USB 耳机 + 扬声器 + HDMI），9 秒 | 三路欠载 0.0 ms，峰值 0.0156 / 0.0104 / 0.0060 精确对应 78% / 52% / 30% |
| 系统声音 × 3 路（真实播放器出声） | 采集 100 块/秒、单块 10 ms、最大间隔 10.8 ms；三路欠载 0.0 ms |
| 系统声音 × 2 路 | 欠载 0.0 ms，漂移 ≈ 0 ppm，`mute unavailable`（自检判定方案 A 不可用并自动放开） |
| 按 App × 3 路（只采 powershell 播放器） | 峰值 0.1560 / 0.1040 / 0.0600，欠载 0.0 ms，`mute unavailable`（同源会静音采集） |
| 选定无音频会话的进程 | 启动即报错，不输出静音 |
| 关窗（`--close-window`） | 窗口关闭后进程仍在（托盘常驻），需从托盘「退出」才结束 |
| 三路 × 30 秒（0.1.2 Release 构建） | 26 条 metrics 全部 `underrun 0.0`，水位 54–64 ms（目标 60），漂移 +17…+350 ppm |
| CPU（预热后取 20 秒增量，单核百分比） | 1 路 4.4% / 2 路 5.1% / 3 路 4.5%——不随路数线性增长；工作集 264→290 MB |
| 冷启动水位（0.1.2 修正后） | 首条 metrics 70 ms（修正前 102 ms），20 秒内收敛到 54–64 ms |
| 单实例 | 第二个实例 1.04 s 退出、退出码 0，第一个实例继续运行 |
| 2 路 × 9 分 15 秒循环（长跑，两轮） | 见下方 §4.1 |

### 4.1 长跑（验收 #1：连续 10 分钟欠载 < 1 ms）

`tests/test-soak.ps1`：两路循环播放，逐秒采样。单条命令上限 10 分钟，故单轮取
9 分 15 秒、连跑两轮，合计 18 分 30 秒（**不是**单轮满 10 分钟，如实记在这里）。

| 轮次 | 时长 | 采样条数 | 欠载非零条数 | 最大欠载 | CPU 累计 | 首条水位 → 末条水位 |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 555 s | 533 | 0 | 0.0 ms | 29.9 s（5.4%） | 59.3 / 69.3 → 54.4 / 50.3 ms |
| 2 | 555 s | 535 | 0 | 0.0 ms | 33.3 s（6.0%） | 62.7 / 72.6 → 52.7 / 54.6 ms |

两轮的漂移都落在 ±480 ppm 内且不随时间累积（末条 −39…+12 ppm），说明 ASRC 是在"来回微调"
而不是单向顶饱和——这是水位控制器真正收敛的样子。

把这条结果和上一版的「12 秒 + 9 秒」放在一起看，意义在于：**短测通过不代表长测通过**。
0.1.1 的短测同样是 0.0 ms，但当时没有跑过分钟级的连续负载。0.1.2 这轮把时间拉到 18 分半，
欠载仍是一条 0.0，水位在 50–73 ms 区间内做锯齿（60 ms 目标 + 一个 5 ms 喂料块 + WASAPI 10 ms
回调的合成抖动），没有单向漂移——这才是「稳定」和「只是这次没崩」的区别。

对比 mac 版（`README.md` 实测数据）：欠载同样是 0.0 ms，但 Windows 的漂移基线更平
（多为 ±0…±700 ppm，且不随运行时间增长），因为 Windows 版把水位与 WASAPI 缓冲拆成了两只旋钮。

---

## 5. 没能在本机验证的部分

诚实记录，避免「看代码觉得对」当成已验证：

| 项 | 状态 | 说明 |
| --- | --- | --- |
| 全局快捷键 | **未验证** | `RegisterHotKey` 在本机的受控环境里返回 false 且 `GetLastError()` 为 0（换 F9 也一样），判定为环境限制而非代码缺陷。失败路径会写状态栏并保留原设置 |
| 设备热插拔自动接管 | **未验证** | 需要真的插拔设备。`EndpointWatcher` 注册成功（启动日志可见），`HandleAdditions` 只处理「本轮新增」的端点 |
| 锁屏自动停止 | **未验证（真锁屏）** | 需要真的锁屏；`PowerWatcher` 已挂 `PowerModeChanged` / `SessionSwitch`。**显示器休眠**分支已在 v0.1.21 用合成 `WM_POWERBROADCAST` 真机验证，见 §32 |
| 托盘图标外观 | **未验证** | 需要看屏幕。`TrayIcon` 创建与菜单回调均无异常 |
| 方案 A 生效（不重复播放） | **本机不成立** | 见 §1；自检机制本身已验证（能正确判定并放开） |
| 蓝牙多路同时出声 | 未验证 | 硬件限制（多数蓝牙控制器同时只承载一路 A2DP），界面已有二次确认 |
| 单路移除（卡片 ×） | 未验证 | 需要点界面。逻辑是「删掉指定索引后按顺序前移」，不是截断末尾；删中间那一路不会甩掉后面的设备分配 |
| 运行中把设备挂起后的告警 | 未验证 | 需要让设备中途失联。判据已改为「渲染帧数 1.5 s 不增长」，而不是启动后查一次 |
| 系统回环「真的听到声音」 | **本轮未验证** | 本机默认输出是蓝牙耳机，测试脚本用 winmm / `MediaPlayer` 播的测试音没有出现在被采集端点的混音里（同一进程走 `--tap-apps` 却有信号，说明声音走了另一条路径）。本轮只验证了这条链路的机械部分：采集 100 块/秒、水位 50–60 ms、欠载 0、不误静音。出声结论沿用 §4 里用真实播放器的那次记录 |
| 静音自检的「通过」分支 | **未验证** | 本机的声卡属于「静音会连采集一起静音」，所以只跑到「判定不可用并放开」这条分支；「验证通过、保持静音」只在代码层面成立 |
| 淡入淡出、增益斜坡的听感 | **未验证** | 需要人耳。机制上可验证的只有：峰值与欠载数字与改造前完全一致（0.0156 / 0.0104 / 0.0060，欠载 0.0），说明包络没有吃掉信号 |
| 崩溃记录 | 未被触发 | 三条钩子都装了，但这轮没有可用的崩溃场景；日志写入路径本身已验证（`duocast-20261106.log` 正常滚动） |
| 桌面快捷方式 | 未创建 | 本机 PowerShell 禁止 COM 实例化（`WScript.Shell`），符号链接也需要开发者模式；需手动「发送到 → 桌面快捷方式」 |

---

## 6. 与 mac 版的功能对照

对照的是仓库里 `duocast-mac/Sources` 的实际源码（4832 行 Swift），不是只有 README 描述。

### 6.1 历史上补齐的缺口

下面这些是 Windows 0.1.5–0.1.7 期间补的，保留作背景。当前基线以 §6.5 和 §21 为准。

| mac 版功能 | 之前 Windows 状态 | 现在 |
| --- | --- | --- |
| 标题栏「输出自检」按钮，逐路测 0.8 s 并弹窗报告 | 只有 CLI `--probe-outputs` | 标题栏加了「输出自检」；多路时再跑一次「全部同时打开 1.2 s」，回答的是「能不能一起出声」而不是「单个端点好不好」 |
| `--probe-outputs` 两阶段（逐个 + 同时） | 只有逐个 | 两阶段，并在结论里区分「单独正常、同时无声」（蓝牙只维持一路 A2DP 的典型表现） |
| 文件输入「循环」勾选框 | `LoopFile` 恒为 true，界面无处可关 | 文件模式下出现「循环：开 / 关」 |
| 标题栏「刷新设备」+ 设备菜单「刷新设备列表」 | 只有热插拔监听 | 两处入口都补上 |
| 卡片右上角 × 移除这一路 | 只能改通道数（等于截断末尾） | 任意一路都能移除，后面的槽位按顺序前移 |
| 每 50 ms 判定一次「设备是否真在拉数据」 | 启动 1.2 s 后查一次就不再管 | 改为持续判定：渲染帧数 1.5 s 没增长即标红，恢复时自动复绿并提示 |
| 菜单栏首行「运行中 · 2 路 · 全部 App」 | 托盘只显示输入源 | 托盘摘要改为「运行中 · n/N 路 · 输入源」，每 2 s 刷新 |
| 状态栏常驻快捷键提示 | 只在设置窗口里能看到 | 状态栏加「Ctrl+Alt+Shift+D 切换」 |
| 启动时提示「有重复设备，声音会在同一端点叠加」 | 无 | 状态栏提示（不拦截启动，与 mac 一致） |
| 「采集范围是选定 App 但一个都没选」与「选了但当前没声音」分开提示 | 两种情况都报「没有音频活动」 | 分成两条文案 |
| 窗口随通道数加宽（每多一路 +380 pt） | 固定 1180 px | 2 路 1180，3 路 1560；只加不减 |

### 6.2 位置不同但功能等价

| mac 版 | Windows 版 |
| --- | --- |
| 每张卡片内嵌 10 段竖向 EQ 滑块 + 预设菜单 | 独立「均衡器」窗口 + 通道页签（卡片宽度有限，塞进去会把电平条挤没）；窗口内同样有 4 组预设 |
| 卡片底部显示本路欠载 / 漂移 | 欠载在卡片上，漂移汇总在状态栏（一行显示所有通道） |
| 菜单栏图标 + Dock 右键菜单 + Dock 角标 | 托盘图标 + 双击恢复 + 任务栏；没有角标（Windows 任务栏不提供等价物） |
| 系统声音采集用 Process Tap，`mutedWhenTapped` 天然不重复出声 | WASAPI 回环取的是端点混音之后的数据，「静音会话」与「回环采到声音」原理上互斥，故只能自检后如实告知；要彻底不重复需虚拟声卡 + 采集设备模式（见 §1） |
| 录屏权限提示（采集全零 3 秒后转警告） | Windows 回环不需要该权限，没有等价提示 |

### 6.3 mac 文档提到、但源码里没有的，未作为对齐目标

`duocast-mac/README.md` 的 5.4 / 5.5 节写了「每 App 独立音量」与「设备音量滑块」（`AppTapMixer`、`kAudioDevicePropertyVolumeScalar`），但 macOS 0.2（`b3d160b`）源码里既没有 `AppTapMixer.swift` 也没有对应的 HAL 调用，属于更新的分支或尚未合入的工作。所以这两项不算 Windows 的缺项。

macOS 0.2 已经有「采集设备」「40 / 50 / 60 / 80 / 120 ms 缓冲」「四组 EQ 预设」「5 次退避自动重连」「无锁 SPSC」，所以这些不再算 Windows 多出来的。Windows 额外提供的主要是平台补偿和自动化：

- 第三个输入源的端点格式提示「48000 Hz · 2 ch」，菜单里直接可见；
- 空闲自动停（`idleStopMinutes`）、开机自启（`--autostart`）、HKCU Run；
- 每设备命名的 EQ 档案（mac 只按设备 UID 记参数，没有命名档案界面）；
- 默认输出中转端点，解决 WASAPI 回环「原声会再放一遍」；
- `--channels` / `--tap-apps` / `--probe` / `--play` / `--quit` / `--close-window` 等 CLI 自动化入口。

### 6.5 逐项复核（对着 macOS 0.2 源码重新走了一遍，不只看自己写的表）

前四节是历史结论。这一轮以 macOS `b3d160b`（0.2）为准，把 `duocast-mac/Sources` 与
`duocast/` 对照读了一遍，逐条落到代码位置：

| 能力 | mac 源码位置 | Windows 实现 | 结论 |
| --- | --- | --- | --- |
| 三路输出、单路移除、自动补空槽 | `AppModel.addSlot` / `removeSlot` / `assignDevices` | `SetChannelCount` / `AutoAssignEmptySlots` | 对齐 |
| 每路音量 / 静音 / 延迟 / 10 段 EQ | `OutputSlot` + `ChannelCard` | `ChannelCard.xaml.cs` + `EqualizerWindow` | 对齐（EQ 在独立窗口） |
| 每设备记忆音量 / 延迟 / EQ | `DeviceSettingsStore` | `AppSettings.Devices` 字典 | 对齐 |
| 输入源：系统声音 / 采集设备 / 文件 | `SourceMode.system` / `.device` / `.file` | 「系统音频」/「采集设备」/「本地文件」 | 对齐；v0.1.10 起采集菜单显示原生格式，v0.1.11 起按钮旁显示格式标签 |
| 采集设备切换与丢失 | `selectInputDevice` / `refreshDevices` | `EnsureCaptureDeviceSelected` + `BuildCaptureMenu` | v0.1.11 对齐：运行中切换停分发；丢失回退默认输入；首次启动选默认输入 |
| 按 App 采集 + 正在出声标记 | `AudioProcesses` + `Controls.AppPicker` | `ProcessAudio.List()` + 采集范围菜单 | 对齐（菜单 vs 列表） |
| 输出自检（逐路 + 同时） | `OutputProbe` | `BtnProbe_Click` + `Cli/Probe.cs` | 对齐，且 CLI 也有 |
| 设备热插拔：掉线只断那路、新设备自动接管 | `AudioDeviceWatcher` + `handleDeviceChange` | `EndpointWatcher` + `HandleRemovals` / `HandleAdditions` | 对齐 |
| 锁屏 / 休眠 / 显示器休眠停止、唤醒不自动恢复 | `observeSystemEvents`（`willSleep` / `screensDidSleep` / `screenIsLocked`）+ `stopForSystem` | `Platform/PowerWatcher.cs`（`PowerModeChanged` + `SessionSwitch` + `GUID_CONSOLE_DISPLAY_STATE`） | 对齐（显示器休眠 v0.1.21 补齐，见 §32） |
| 全局快捷键可重设 | `changeHotKey` + `MenuBar.applyHotKey` | `SettingsWindow` 的「重设」+ `GlobalHotKey` | 对齐（本机注册受限，见 §5） |
| 托盘 / 菜单栏摘要 + 切换 + 显示 + 退出 | `MenuBar.swift` | `UI/TrayIcon.cs` | 对齐，Windows 多「打开日志文件夹」 |
| 无数据流持续告警 | `updateIOHealth` | 渲染帧数 1.5 s 不增长即标红 | 对齐，且 v0.1.9 起会触发自动重开 |
| 自动重连 1/2/5/10/30 s ×5 | `scheduleRecovery` + `recoveryDelays` | `ReconnectPolicy` + `RequestChannelRecovery` | 对齐（v0.1.9 补 5 次退避与无数据流重开；v0.1.12 补起步失败逐路重连；v0.1.13 补运行中 attach 失败与陈旧任务保护） |
| 缓冲目标 40 / 50 / 60 / 80 / 120 ms | `bufferOptions` | `AppSettings.BufferMs` + 设置页五档 | 对齐（v0.1.10 补 50，默认仍 60） |
| 无锁环形缓冲 | C11 原子 SPSC | `Interlocked` SPSC（`StereoRing`） | 对齐 |
| EQ 四组预设 | `TenBandEQ.presets` + 通道卡菜单 | `EqualizerWindow` 预设 + 每设备档案 | 对齐，数值一致 |
| 测试 / CI | SwiftPM `swift test` 9 项 | 130 个 Core 单测 + GitHub Actions | Windows 覆盖更细 |
| 窗口随通道数加宽 | `widenWindowIfNeeded` | `AdjustWindowWidth` | 对齐 |

没有对应的两项，都是平台本身不存在的概念：macOS 的**录屏/音频采集权限提示**（Windows 回环不需要），
以及 `mutedWhenTapped`（Windows 回环取端点混音之后的数据，原理上互斥，见 §1）。

---

## 7. 0.1.2：这一轮优化了什么

功能对照在 §6 已经对齐过了，这一轮不再加功能，专修「跑起来才暴露」的问题。

### 7.1 实时线程不再持锁（规格 §10.5 的遗留项）

环形缓冲原来是「一把锁 + 逐帧算下标」：写端在采集线程，读端在 WASAPI 渲染线程。
读那一侧是实时线程，一旦采集线程被调度挤掉，渲染线程就跟着停下等锁——这正是
「欠载」最典型的成因之一，而规格 §10.5 也把「换无锁队列」记成了待办。

改成单生产者单消费者（`Audio/StereoRing.cs`）：

- 写指针 `_written` 只有生产者推进，`Volatile.Write` 发布；读端 `Volatile.Read` 取一次快照；
- 容量是 2 的幂，写路径用 `Array.Copy` 两段拷贝（到尾部 + 回卷到头部），不再逐帧算下标；
- 读端在入口取快照而不是每帧重读，顺带消掉了「半块按旧水位判断、半块按新水位判断」的撕裂。

### 7.2 音量滑杆不再有台阶噪声，首尾也不再有爆音

原来每块直接把 `Volume` 乘上去。拖动滑杆时，每 5–20 ms 就跳一个台阶，块边界上是
宽带脉冲——听感就是「沙沙」的 zipper 噪声。现在增益在块内做线性斜坡（一个块内过渡完），
人耳分辨不出，台阶被抹平。

另外补了两处包络，都是「没有波形边沿就不该有声音突变」的场合：

- **起播淡入 20 ms**：文件正好切在波形中间、或回环正好采到鼓点时，第一块从非零样本开始，
  直接播就是一声「啪」；
- **停止淡出 12 ms**：`Stop()` 先让渲染线程把这段淡出播完（最多等 30 ms，超时就照常拆流），
  而不是把缓冲直接丢进垃圾桶。

### 7.3 冷启动水位不再永久高出目标

喂数据线程按「领先实时 60 ms」来送料。但 WASAPI 的首个渲染回调往往比泵线程晚几十毫秒才来，
这段时间泵已经按实时节奏送完了料，于是水位**永久**高出目标一截（实测 60 ms 的目标跑出 102 ms）。
之后只能靠 ±0.2% 的漂移补偿慢慢抽回来——40 ms 要 20 秒，用户开局看到的是一路 +1900 ppm 的假象。

现在泵每轮额外看一次「实际水位比目标高多少」，高出 15 ms 以上的部分直接折算成「已经领先」
去睡（`AudioEngine.MaxBufferSurplusMs`）。实测首条 metrics 从 102 ms 降到 70 ms，
之后稳定在 54–64 ms，漂移开局从 +1892 ppm 降到 +500…+800 ppm。

### 7.4 静音自检：「无法证明就不静音」

这是本轮最有价值的一个修补，因为它对应的是**用户会直接遇到**的失效模式。

旧逻辑：静音前后各量一次采集峰值，峰值塌了才判定「静音会连采集一起静音」。
问题是——如果启动时本来就没人在放声音，静音前后都是 0，这个判据等于没判，
代码于是认定「静音无害」并**保持静音**。用户随后按下播放，听到的是彻底的安静，
界面却显示 `mute on`。这一轮就是这么复现出来的：

```
metrics peak A 0.0000 B 0.0000 | underrun A 0.0 B 0.0 ms | ... | mute on     ← 全程静音，播放器在放
```

现在改成：**启动时没有信号就不静音**，改为等——一旦采集到真实信号（峰值 > 0.02，
约 -34 dBFS）再做这次实验；实验通过才保持静音，失败就放开并钉住结论。日志里能看见：

```
[log] 还没有检测到声音，暂不静音原输出（避免误静音）；有声音后会自动验证。
[log] 原输出已静音（已验证静音不影响采集）。                      ← 实验通过
[log] 当前声卡上「静音原输出」会把采集一起静音，已自动放开原输出。   ← 实验失败
```

代价是最坏情况会重复播放几秒到几十秒（用户先开分发、后开播放器时）；收益是不会再有
「界面在跑但一点声音都没有」这种最差结果。

### 7.5 通道数变化后自动补设备

mac 版每次改通道数都会走一遍 `assignDevices()`；Windows 版之前只在**启动时**补一次空槽。
于是「2 路加到 3 路」新出来的那张卡永远是「空槽 · 选择输出设备」，用户以为功能坏了。
现在 `SetChannelCount` 里增加通道后会立刻按「默认设备优先、绝不重复」补满，
并把该设备上次的音量 / 延迟 / EQ 一起推回去（`AutoAssignEmptySlots` / `ApplyDeviceMemory`）。

### 7.6 `--system` 的语义修正

`--system` 之前只设模式，不动采集范围。而采集范围是**存盘**的：上一次在界面里选了
「选定 App」，命令行 `--system` 读回来的还是那个范围——于是脚本看着在跑，
实际只去采那几个早就退出的进程，一条 metrics 都出不来。现在 `--system` 强制
`TapScope = All` 并清空 App 过滤（`--tap-apps` 则相反，强制 `Apps`）。

### 7.7 常驻程序该有的四件东西

| 加了什么 | 为什么 |
| --- | --- |
| 按天滚动日志 `%AppData%\DuoCast\logs\duocast-YYYYMMDD.log` | 托盘程序「没声音」时唯一的现场证据。引擎日志全部落盘，保留 7 天自动清理 |
| 崩溃记录 `crash-*.txt` + 弹窗给出路径 | `DispatcherUnhandledException` / `AppDomain.UnhandledException` / `TaskScheduler` 三处都挂了钩子；崩了至少知道崩在哪、什么版本、什么系统 |
| 单实例互斥量 | 两个进程会抢同一批端点，表现为「声音忽大忽小、一路欠载」，而两个窗口看起来都正常。第二个实例会唤起已运行的窗口再退出（实测 1.04 s、退出码 0） |
| 应用图标 + 版本信息 | `Assets/duocast.ico`（16–256 共 7 个尺寸，纯标准库生成），exe / 窗口 / 托盘观感统一；`FileVersion 0.1.2.0` |

托盘菜单也加了「打开日志文件夹」，免得用户去 `%AppData%` 里翻。

### 7.8 部署（本地已装好）

| 产物 | 位置 | 说明 |
| --- | --- | --- |
| 自包含文件夹版 | `%LOCALAPPDATA%\Programs\DuoCast\` | 当前安装位置。251 个文件 / 148 MB，不依赖本机 .NET，启动到窗口 0.48 s |
| 压缩自包含单文件 | `dist/DuoCast/DuoCast.exe` | 63.6 MB，一个文件拷走就能跑，启动到窗口 0.63 s（首次多约 1.6 s 解压） |
| 依赖框架版 | `dist/test-fdd/` | 933 KB / 12 个文件，要求目标机已装 .NET 8 桌面运行时；没装则打不开 |
| 源码工程 | `duocast/` | `./build-win.sh build …` 或 `publish …` |

直接运行（本机已装）：

```
%LOCALAPPDATA%\Programs\DuoCast\DuoCast.exe
%LOCALAPPDATA%\Programs\DuoCast\DuoCast.exe --probe-outputs
set DUOCAST_DEBUG=1 && %LOCALAPPDATA%\Programs\DuoCast\DuoCast.exe --system
```

设置与日志都在 `%AppData%\DuoCast\`（`settings.json` + `logs\`），卸载时删掉这两处即可。

> 说明：本机 PowerShell 环境禁止 COM 实例化（`WScript.Shell`），所以快捷方式没能在脚本里
> 自动创建；右键 `DuoCast.exe` →「发送到 → 桌面快捷方式」即可，图标与版本信息已经写进 exe。

---

## 8. 关于体积：148 MB 里没有一行是我们自己的代码

mac 版最终产物是一个 Swift 二进制（`build.sh` 只往 `.app` 里放 `DuoCast` + `AppIcon.icns`），
量级在个位数 MB；Windows 版装完 148 MB。这个差距不在功能，也不在代码量——**应用自己的
程序集只有 176 KB**，剩下 99.9% 是 .NET 运行时和 UI 框架。

### 8.1 实测构成（148 MB）

| 部分 | 体积 | 占比 | 是什么 |
| --- | --: | --: | --- |
| BCL 其它 | 46.8 MB | 31.8% | `System.*.dll` 全家桶（加密、网络、压缩、正则、反射…） |
| WPF | 32.1 MB | 21.8% | `PresentationFramework` 15.4 + `PresentationCore` 8.1 + `WindowsBase` 等；界面框架 |
| WinForms | 21.1 MB | 14.3% | 只为了一个托盘图标 `NotifyIcon` + `ContextMenuStrip` |
| 运行时内核 | 19.8 MB | 13.4% | `coreclr` 4.8 + `clrjit` 1.7 + `hostfxr` + `System.Private.CoreLib` 12.6 |
| NAudio / 图形 / 调试 | 16.4 MB | 11.1% | `D3DCompiler_47_cor3` 4.7 + `wpfgfx_cor3` 1.9 + `mscordaccore`/`mscordbi` 3.8 |
| XML / 序列化 | 10.0 MB | 6.8% | `System.Private.Xml` 7.6（settings.json 与 XAML 都靠它） |
| 语言资源 | 1.1 MB | 0.7% | 只留 `zh-Hans` |

### 8.2 这一轮砍掉的

`SatelliteResourceLanguages` 设为 `en;zh-Hans`。默认会把 .NET 自带的 13 种语言资源一起发布，
`ru/` `ja/` `de/` `ko/` `fr/` `pl/` `it/` `es/` `pt-BR/` `cs/` `tr/` `zh-Hant/` 每份约 1.2 MB。
界面文案全是我们自己写的，运行时异常也只有中英两种会出现在日志里，其余纯属占位。

- 文件夹版 **163 MB → 148 MB**（-15 MB，263 → 251 个文件）
- 压缩单文件 **172 MB → 63.6 MB**（同时打开 `EnableCompressionInSingleFile`）

### 8.3 为什么不能再小了（都是实测，不是推测）

| 尝试 | 结果 |
| --- | --- |
| `PublishTrimmed=true`（IL 裁剪） | 直接失败：`NETSDK1175 启用剪裁时，不支持或不推荐使用 Windows 窗体`。WPF 同样在官方不支持之列，这条路对 WPF/WinForms 应用是封死的 |
| 关掉 `PublishReadyToRun` | 163 → 162 MB，只省 1 MB。R2R 是「启动快」的代价，不值得为 1 MB 去掉 |
| 关掉 `PublishSingleFile` | 反而更大（单文件不压缩时是 172 MB） |
| WinForms → 手写 `Shell_NotifyIcon` | 能省 21 MB（148 → 约 127 MB），但托盘菜单要自己画 `TrackPopupMenuEx`。托盘挂掉的表现是「关窗后进程还在、但没法退出」，属于只能靠肉眼验收的改动，暂不做 |

也就是说：**用 WPF 且自包含运行时，140–150 MB 就是地板。** 想真正接近 mac 的量级，只有两条路，
都不在这一版的范围里：换 UI 栈（WinUI 3 / WebView2，等于重写界面），或者依赖系统已装的 .NET
（933 KB，但要用户先装 60 MB 的桌面运行时，净收益其实不大）。

### 8.4 三种产物的取舍

| 场景 | 选哪个 | 理由 |
| --- | --- | --- |
| 本机日常用（当前状态） | 文件夹版 148 MB | 启动最快（0.48 s），文件散着放，杀软不易误报 |
| 发给别人 / 网盘 | 压缩单文件 63.6 MB | 一个文件，首次启动多 1.6 s 解压，之后 0.63 s |
| 内网批量部署且已统一装 .NET 8 | 依赖框架版 933 KB | 体积几乎为零；缺点是没有运行时就打不开，且要在安装脚本里检查 |

启动耗时是「从进程启动到主窗口句柄出现」的三次平均：文件夹版 0.61 / 0.41 / 0.41 s，
压缩单文件 0.62 / 0.64 / 0.63 s。

---

## 9. 0.1.3：菜单一点就崩（用户实际遇到的第一个致命 bug）

上一轮所有验证都是命令行跑的：`--play` / `--system` / `--probe-outputs` / 长跑压测。
**没有人点过界面上的下拉菜单**，所以下面这件事一直没暴露。

### 9.1 现场

真实使用：打开软件 → 两路分别设为「耳机」「扬声器」→ 开始分发。约 7 秒后窗口消失，
日志连写两条崩溃记录：

```
[warn] 未处理异常（界面线程）：InvalidOperationException 用于类型“MenuItem”的样式不能应用于类型“Separator”。
       → crash-20261108-204047-966.txt
[warn] 未处理异常（界面线程）：NullReferenceException Object reference not set to an instance of an object。
       → crash-20261108-204048-011.txt
```

堆栈指向同一条路径：

```
System.Windows.Controls.ItemsControl.ApplyItemContainerStyle(container, item)
System.Windows.Controls.Panel.GenerateChildren()
System.Windows.Controls.StackPanel.MeasureOverride(...)     ← 菜单被测量时
```

### 9.2 根因

设备下拉菜单是代码里构造的（`CreateMenu()`），为了深色主题，原来这么写：

```csharp
return new ContextMenu
{
    ...
    ItemContainerStyle = (Style)FindResource("DarkMenuItem")   // TargetType = MenuItem
};
```

而菜单里最后总有一条分隔线（`menu.Items.Add(new Separator())`，用于把「留空 / 不使用这一路」
和上方设备列表分开）。`ItemContainerStyle` 是**无条件套给每一个容器**的，
`Separator` 不是 `MenuItem`，WPF 在生成容器阶段直接抛 `InvalidOperationException`——
「这个 MenuItem 样式不能套到 Separator 上」。

第二条 `NullReferenceException` 是第一条的余波：异常发生在测量（布局）阶段，
界面树处于半初始化状态，紧接着的一次重排又炸了一次。

### 9.3 为什么之前几十次测试都没碰到

`ContextMenu` 的容器是**展开时才生成**的。命令行路径（自动播放、压测、自检）从不展开菜单；
启动时 `BuildAllDeviceMenus()` 只是把菜单对象挂到卡片上，并不生成容器。
所以这个 bug 只有在「人点开设备菜单」或「布局被强制测量」时才会出现。

### 9.4 修法

1. 样式不再走 `ItemContainerStyle`，改成按类型隐式匹配——只对 `MenuItem` 生效：

   ```csharp
   menu.Resources.Add(typeof(MenuItem), FindResource("DarkMenuItem"));
   ```

2. 分隔线改成显式套样式 `NewSeparator()`。实测隐式样式**不保证**作用到直接 `Items.Add`
   进去的 `Separator`（`Height` 仍是 `NaN`），所以这里显式赋 `Style` 才稳。
   顺带补了 `DarkSeparator` 样式，分隔线在半透明深色底上不会是一条亮白线。

3. 加固：`BuildAllDeviceMenus()` 里每张卡单独 `try/catch`，构造失败只写日志。
   之前的行为是弹一个模态框——对常驻程序来说，「点了下设备就整屏卡住、正在播放的分发也听不成」
   比「菜单没弹出来」糟糕得多。

### 9.5 验证（可复现，不靠肉眼）

新增 `tests/MenuStyleProbe`：一个 30 行的最小 WPF 工程，把两种写法各构造一次 `ContextMenu`
（含 `MenuItem` + `Separator`）后直接 `Measure()`，走的正是崩溃时那条
`ItemsControl.PrepareItemContainer` 路径。

```
旧写法: 抛异常 · InvalidOperationException: 用于类型"MenuItem"的样式不能应用于类型"Separator"。
新写法: OK · MenuItem.FontSize=11.5 · Separator.Height=1 · 期望 11.5/1
```

旧写法**稳定复现**同一条异常消息；新写法既不再抛，`MenuItem` 与 `Separator` 也都拿到了各自的样式。

### 9.6 顺带确认的一件事

重启后两路分别绑定「耳机 (Realtek(R) Audio)」「扬声器 (Realtek(R) Audio)」，
日志 `输出 A / 输出 B` 正确，`underrun A 0.0 B 0.0`，`buffered 50–60 / 60 ms`。
启动时没有声音在播，所以走的是「暂不静音原输出」的分支——这正是 0.1.2 修的那个行为，符合预期。

---

## 10. 0.1.4：双击打开是黑屏、点不动

### 10.1 现场取证

用户反馈「无法打开，会黑屏」。第一次检查的结论是**程序没崩**：

| 检查项 | 结果 |
| --- | --- |
| 进程 | 存活，51 线程 / 312 MB |
| 窗口句柄 | 存在，标题正常，`Visible=True`、非最小化、DWM 未隐藏 |
| `Responding` | True（但这个值只在有消息到达时更新，不能证明界面在画） |
| 崩溃记录 | 无新增（`crash-*.txt` 停在 20:40 的菜单 bug） |
| 客户区像素 | **纯 `#000000`** —— 连窗口自己的 `Background="#0F0E0E"` 都没画上去 |

同一个桌面截图里，DuoCast 的窗口区域显示的是别的窗口内容：它被工作台窗口挡住了；
而 `PrintWindow` 抓 WPF 硬件渲染的窗口常常拿到全黑，这两个坑一度让判断跑偏。
最后用「前置窗口 + 全屏 BitBlt + 逐像素统计」才拿到可信证据：

```
客户区采样 5044 点 · 纯黑 3435 (68%)，其余是标题栏按钮的白色像素
```

### 10.2 是不是环境的问题？不是

写了一个 30 行的渲染探针 `tests/RenderProbe`：深色背景 + 三块高饱和色块 + 一行大字，
同时打印渲染层级并把窗口自己 `RenderTargetBitmap` 一遍。

```
RenderCapability.Tier = 2 · 完整硬件加速（原始值 0x20000）
进程渲染模式          = Default
是否 DWM 合成          = True
非背景像素 81,609 / 826,000（9.9%）
屏幕截图：背景 #0F0E0E、色块 #FF0000 全部正常
```

这台是双显卡（RTX 4060 + Intel UHD）、3440×1440、本地 Console 会话——最容易出渲染问题的组合，
但探针完全正常。**所以问题在 DuoCast 自己。**

### 10.3 二分：不是构建配置

| 版本 | 客户区纯黑比例 | 结论 |
| --- | --: | --- |
| `bin/Debug`（框架依赖，无 R2R） | 0.0% | 正常 |
| `bin/Release`（框架依赖，无 R2R） | 0.0% | 正常 |
| `dist/DuoCast-app`（自包含 + R2R） | 0.0% | 正常 |
| 部署目录 `%LOCALAPPDATA%` | 0.0% | 正常 |

干净启动一律正常。也就是说：**黑屏是「跑起来之后」才发生的，不是一启动就黑。**

### 10.4 真正的线索：Application Hang

系统事件日志里有一条：

```
2026/11/8 20:38:51  Application Hang
程序 DuoCast.exe 版本 0.1.2.0 停止与 Windows 交互并已关闭。
```

`Application Hang` = 界面线程不处理消息了。**Windows 会把未响应窗口的客户区涂黑**，
用户看到的就是「窗口在，但一片黑，点什么都没反应」。

新加的探针在正常运行中也抓到了同类的阻塞：

```
21:04:36.693 [info] 界面首帧已绘制（894 ms）· 渲染层级 2
21:04:36.694 [warn] 界面线程卡顿 896 ms（待机）
21:04:38.046 [warn] 界面线程卡顿 590 ms（分发中）
```

### 10.5 根因

`StartDistribution()` 在 **UI 线程上同步**跑完了整段音频初始化：

```csharp
_engine.StartSystem(deviceIds);   // ← 在按钮点击 / 自动启动的处理函数里直接调
```

而这个方法内部依次做：

1. `Stop()` —— 12 ms 淡出等待 + 释放旧端点；
2. `MMDeviceEnumerator.GetDefaultAudioEndpoint(...)`；
3. `new LoopbackCapture(...)`；
4. `StartOutputs(...)` —— 每路 `WasapiOut.Init()` + `Play()`；
5. `loopback.StartRecording()`。

第 2–5 步全是同步 COM/WASAPI 调用。**端点被别的程序独占、蓝牙链路正在重连、
或驱动卡住时，它们会阻塞几秒到几十秒**。这段时间 UI 线程不处理任何消息，
窗口就黑着、点不动，Windows 随后记一条 Application Hang。

`--system` 更糟：它在 `OnLoaded` 里自动开始分发，所以窗口一出现就撞上设备初始化，
表现就是「打开即黑屏」。

### 10.6 修法

| 改动 | 作用 |
| --- | --- |
| `ToggleDistribution` / `StartDistributionAsync` 改为 `async`，引擎启动与停止都放进 `Task.Run` | UI 线程只负责显示「正在连接输出设备…」，设备再慢界面也不黑 |
| 15 秒超时先给交代 | 状态栏显示「端点初始化已超过 15 秒，可能被其他程序占用，仍在等待…」 |
| 连接期间禁用主按钮（`SetBusyState`） | 连点不会两次初始化抢同一批端点 |
| 启动参数先在 UI 线程快照 | 后台线程只碰引擎，不再读 `_settings` / 控件 |
| `ContentRendered` 记录首帧耗时与渲染层级 | 下次「黑屏」时，日志能直接回答「WPF 到底画没画第一帧」 |
| UI 卡顿探针（50 ms `DispatcherTimer` 的间隔偏差 > 800 ms 记 warn） | 抓「界面线程被挡住」的现场，而不是等用户说「没反应」 |
| 单实例：旧实例无响应则接管 | 见 10.7 |
| `ResolveTapPids` 改静态、接受参数快照 | 后台线程不再依赖实例状态 |

### 10.7 顺带修的第二个「打不开」：单实例把用户挡在门外

原来第二个实例的逻辑是：`FindWindow` → `ShowWindow` + `SetForegroundWindow` → 自己退出。
如果第一个实例正好卡死（黑屏那个），唤起多少次都还是那个黑窗口，
而第二个实例**悄无声息地退出**——用户看到的现象就是「双击没反应」。

现在 `SingleInstance.Acquire()` 会先问一句「它还活着吗」：

```csharp
SendMessageTimeout(hwnd, WM_NULL, 0, 0, SMTO_NORMAL, 2000, out _)
```

正常窗口处理 `WM_NULL` 是微秒级；**连续两次 2 秒都不回话，就判定卡死**，
结束它并由本次启动接管。没有用 `IsHungAppWindow`：它只在「队列里有待处理消息且超时」时为真，
界面线程被同步 IO 直接钉住（没有新消息进来）时反而返回 false，正是要抓的那种情况——
实测挂起一个实例后它返回的确实是 false。

两次而不是一次，是为了不把「恰好忙了两秒」的正常实例误杀。

### 10.8 实测

| 场景 | 结果 |
| --- | --- |
| 首帧（`--system`，部署版） | **0.48 s** 看到完整界面（0.1.3 是 2.43 s） |
| 界面与设备连接的顺序 | 日志：`界面首帧已绘制（886 ms）` 在前，`已启动：系统音频回环` 在后 |
| 卡死实例接管 | 挂起旧实例全部线程（`NtSuspendProcess`）→ 新实例 3 s 内判定 → 结束旧实例 → **885 ms 出首帧**，日志有「已运行的实例无响应（pid …）」 |
| 正常实例 | 第二个实例 **0.169 s** 唤起后退出，旧实例原封不动（259 MB，仍在分发） |
| 60 秒分发 | 58 条 metrics，`underrun A 0.0 B 0.0`，漂移 ±78 ppm，水位 52–62 / 60 ms，界面有内容 |

### 10.9 下次再遇到黑屏，按这个顺序查

1. `%AppData%\DuoCast\logs\duocast-YYYYMMDD.log` 里有没有 **「界面首帧已绘制（N ms）」**
   - **有**：WPF 画出来了，问题在合成/显示层（显卡驱动、DWM）
   - **没有**：UI 线程还没走到首次渲染，看有没有「界面线程卡顿」告警
2. 有没有 **「界面线程卡顿 N ms」**：有就说明某段同步调用把界面挡住了
3. 双击没反应但进程在：看有没有 **「已运行的实例无响应」**（有就说明已经自动接管过一次）
4. `--probe-outputs` 能跑通、但界面黑：基本可以排除音频层，专心看渲染

### 10.10 新增的诊断工具（`tests/`）

| 脚本 | 用途 |
| --- | --- |
| `RenderProbe/` | 最小 WPF 工程：报渲染层级 + 自渲染位图 + 上屏对照 |
| `inspect-window.py` | 纯 ctypes 查窗口：可见性、位置、是否在屏幕外、DWM 隐藏、是否有模态框 |
| `shot-app.py` | 找窗口 → 前置 → 全屏截图 → 统计客户区纯黑比例（一行给结论） |
| `first-frame.py` | 从进程启动到画出第一帧的耗时 |
| `test-takeover.py` | 挂起旧实例验证「卡死 → 接管」 |
| `grab.py` | 纯 ctypes 截屏（全屏 / 指定窗口），不依赖 Pillow |

> 这几个脚本都是纯标准库实现的：本机 `Add-Type` 被安全策略拦，PowerShell 也加载不了
> `System.Drawing`，而 `PrintWindow` 抓 WPF 硬件渲染窗口会得到全黑——踩过的坑都写在代码注释里。

---

## 11. 0.1.4b：电平一直是 0 —— 采集采到了「另一个端点」

### 11.1 先证明采集通路是好的

电平为 0 有三种可能：没人放声音 / 声音走了别的端点 / 采集链路坏了。不能靠猜，
所以写了个受控实验 `tests/ToneLoopProbe`：**向默认端点播一个已知正弦波，同时用 WASAPI 回环采这个端点**。

```
默认端点：耳机 (iKF-影刺 Pro)
端点格式：WAVE_FORMAT_EXTENSIBLE IEEE_FLOAT 48000Hz 2 channels 32 bit

  时间   端点峰值   回环峰值   回调   帧数
  0.5s    0.3000     0.3000    8  23520
  1.0s    0.3000     0.3000   16  47040
  ...
  6.1s    0.3000     0.3000   99  292320

结论：回环能采到默认端点上的声音（采集通路正常）。
```

端点 0.3、回环 0.3，精确一致，6 秒 99 次回调零丢帧。
**结论：采集链路没问题，问题在于「被采的那个端点上没有声音」。**

### 11.2 真凶：默认输出设备变了，采集还挂在旧端点上

`StartSystem()` 里只有一句：

```csharp
var render = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
```

**只在启动那一刻取一次**，之后一直采这个端点。而这台机器的默认设备会变：

| 时间 | 事件 |
| --- | --- |
| 21:14:44 | `采集已停止：0x88890004`（`AUDCLNT_E_DEVICE_INVALIDATED`，默认端点被切走，采集流被系统作废） |
| 21:19:10 | 重启时采到「耳机 (iKF-影刺 Pro)」（蓝牙） |
| 21:23:02 | 又采「iKF-影刺 Pro」，但那时声音在**扬声器**上 |

用 `tests/AudioProbe` 抓到的现场（同一时刻）：

```
默认输出端点（Multimedia）：扬声器 (Realtek(R) Audio)
[耳机 (iKF-影刺 Pro)] msedge (pid 29160)  峰值 0.0000  状态 Inactive
[扬声器 (Realtek(R) Audio)] msedge (pid 29160)  峰值 0.1436  状态 Active   ← 声音在这里
```

DuoCast 采的是 iKF（启动时的默认），声音在扬声器上 → **端点静音 → 电平恒为 0，
而水位、欠载、漂移全部正常**，界面上看不出任何异常。

### 11.3 修：每秒比对一次，变了自动跟过去

- `AudioEngine` 记录 `CurrentSystemCaptureDeviceId` / `CurrentSystemCaptureName`（启动时写入，`Stop()` 清空）；
- `MainWindow.OnTick` 每秒（`_nextDefaultEndpointCheckAt` 节流）比对当前默认端点与采集端点；
- 不同就异步重建采集（`FollowDefaultEndpointAsync`，同样在 `Task.Run` 里，不挡 UI）。

实测（`tests/DefaultDeviceProbe --to 3` 把默认从扬声器切到 Realtek 耳机）：

```
21:26:52.894 [warn] 默认输出已从「扬声器 (Realtek(R) Audio)」切换到「耳机 (Realtek(R) Audio)」，自动跟随采集端点。
21:26:53.168 [info] 已停止分发。
21:26:54.060 [info] 已启动：系统音频回环（默认输出：耳机 (Realtek(R) Audio)） · 48000 Hz / 2 ch
21:26:54.075 [info] 已跟随默认输出，当前采集：系统音频回环（默认输出：耳机 (Realtek(R) Audio)）
```

**1.2 秒完成切换**，切换前后电平正常（切之前 `peak A 0.4549 B 0.1369`，切之后继续有数）。

### 11.4 另一个必须知道的坑：输出 == 采集端点会成回路

系统回环采的是**端点混音**，所以如果把某一路输出指到「正在采的那个端点」，
DuoCast 自己播出去的声音会被再采一遍、再播一遍：

- 该路音量 < 1 → 收敛到 `源 × 音量 / (1 - 音量)`，**音量 0.7 就是 3.3 倍 → 削波失真**；
- 音量接近 1 → 分母趋近 0，**啸叫**。

mac 版靠 `mutedWhenTapped`（静音原输出但仍能采）避免这件事。Windows 上实测
**静音会话会把回环数据一起静音**（日志里的 `mute unavailable` 就是这个自检结论），
所以没有等价手段，只能：

1. 启动时检测「输出 == 采集端点」，把该路卡片标成
   `与采集端点相同 · 会重复播放并可能啸叫`（`WarningBrush`），状态栏写明原因，日志留一条 warn；
2. 文档里给出正确用法（见下）。

### 11.5 「耳机 + 扬声器同时出声」到底该怎么配

分两种情况：

**A. 只把默认设备的声音分发到另一个设备（最简单，不会回路）**

- 采集：系统音频回环（默认输出 = 你正在听的那个，比如耳机）
- 输出：**不要包含默认设备**，比如只输出扬声器

结果：耳机里是原始声音（系统直接播的），扬声器里是分发过去的声音，两边同时响，且没有回路。

**B. 两路都由 DuoCast 输出（需要「选定 App」）**

- 模式：**选定 App** → 选中你的播放器（Edge / QQ音乐 / Spotify…）
- 输出：耳机 + 扬声器，两路随你

进程回环采的是**播放器进程自己的音频流**，不经过端点混音，所以 DuoCast 播出去的声音
不会被再采回来。实测（`--tap-apps` 采一个 0.3 增益的正弦波进程，输出耳机 75% + 扬声器 55%）：

```
metrics peak A 0.5744 B 0.3498 | underrun A 0.0 B 0.0 ms | ...
metrics peak A 0.5744 B 0.3498 | ...     ← 连续 10 秒完全稳定
metrics peak A 0.5743 B 0.3498 | ...
```

**10 秒内没有任何发散**，说明确实没有回路。

代价：「选定 App」只采选中的进程，系统提示音、其它软件的音频不会被分发；
另外它要求目标进程此刻有音频会话（没声音时会直接报错，而不是静默输出静音）。

### 11.6 电平仍然是 0 时，按这个顺序自查

1. 界面上「引擎」那一行写的是采哪个端点？**是不是你正在出声的那个设备**（默认输出）？
2. 用 `tests/AudioProbe.exe` 看：哪个端点的峰值在动、属于哪个进程；
3. 如果声音在**非默认**端点上：把系统默认输出切到那个设备（程序会在 1 秒内自动跟随），
   或者改用「选定 App」直接采那个播放器；
4. 如果所有端点都是 0：就是没人在放声音（播放器暂停 / 静音 / 走了独占模式）。

### 11.7 这一轮新增的诊断工具

| 脚本 | 用途 |
| --- | --- |
| `AudioProbe/` | 列出所有 Render 端点的会话、进程、峰值和状态，直接回答「声音在哪个端点」 |
| `LoopbackProbe/` | 用 NAudio 自带回环采默认端点，与自写实现对照 |
| `ToneLoopProbe/` | **受控实验**：向默认端点播已知正弦波并同时回环采集，验证采集通路 |
| `DefaultDeviceProbe/` | 切换系统默认输出设备（`IPolicyConfig::SetDefaultEndpoint`），用来验证自动跟随 |

---

## 12. 0.1.4c：选扬声器会啸叫、不选扬声器又「多一路」

### 12.1 两个现象，一个根因

用户报：

1. 分发放到**扬声器**时，**短暂啸叫后静音**；
2. 不选扬声器时，双耳机正常，但**扬声器也在响**（像变成了三通道）。

日志把两件事都记清楚了：

```
21:33:27 输出 C = 扬声器 (Realtek(R) Audio)
21:33:27 [warn] 输出 C 与系统回环采集端点相同（扬声器），存在回路。
21:33:29 [info] 原输出已静音（已验证静音不影响采集）
```

- **现象 1** 是回路：回环采的是「默认端点混音」，默认端点正是扬声器，输出又指到扬声器，
  于是 DuoCast 播出去的被自己采回来、再播出去。增益 < 1 时收敛到
  `源 × 音量 / (1 − 音量)`（0.7 就是 3.3 倍，削波失真），接近 1 时啸叫。
  那次「响一下就没声」，是啸叫触发了静音自检，自检把原输出（扬声器会话）静音了。
- **现象 2** 不是 bug：默认端点就是扬声器，播放器的**原声本来从扬声器出来**，
  耳机那两路才是 DuoCast 分发的。看起来像三通道，其实是「原声 + 两路分发」。

### 12.2 一个必须记住的否定结论：Windows 上「静音但仍采集」做不到

mac 版靠 `mutedWhenTapped` 规避重复播放。Windows 上我原本指望「进程回环（选定 App）」
能绕开——它采的是进程流，理论上不受会话静音影响。实测**不成立**：

```
静音该进程所有会话之前： metrics peak A 0.3400
  [静音] 扬声器 (Realtek(R) Audio) 上的 pid 43288
静音之后：               metrics peak A 0.0000
```

进程回环同样归零。所以三条路（系统回环 / 进程回环 / 采集设备）在 Windows 上
都是「静音即无法采集」，`mutedWhenTapped` 没有等价物。**只能从源头禁止回路。**

### 12.3 修法一：回路闸门（启动时就拦下）

系统回环模式下，启动前拿当前默认端点与每一路输出比对，**相同的那一路直接不启动**：

```
21:39:37 [info] 输出 A = 耳机 (Realtek(R) Audio)
21:39:37 [info] 输出 B = (空槽)
21:39:37 [warn] 已跳过输出 B：与系统回环采集端点相同，避免回路啸叫。
```

- 卡片上那一行会变成红色：`已跳过 · 它就是系统正在播放的设备，输出到会啸叫`
- 状态栏说明原因，并给出替代方案
- 如果**所有**输出路都被拦下（只有一个设备，且它就是采集源），直接拒绝启动并提示

这样「选扬声器 → 啸叫」这条路径从根上没有了。

### 12.4 修法二：啸叫保护（兜底）

万一还有别的路径形成回路（比如虚拟声卡路由设错），不能让程序一直叫：

`OnTick` 里检查全局峰值，**连续 2 秒 ≥ 0.995** 就判定为啸叫，直接停分发并提示。

```csharp
if (peak < 0.995f) { _overloadSince = DateTime.MinValue; return; }
if ((DateTime.Now - _overloadSince).TotalSeconds >= 2) { 停止分发 }
```

正常音乐几乎不可能「贴满幅连续 2 秒」（母带压缩的曲子有短时满幅，但不会连续 2 秒）。

### 12.5 「耳机 + 扬声器同时出声」的三种正确配法

| 方案 | 怎么配 | 效果 | 代价 |
| --- | --- | --- | --- |
| **C. 原声 + 一路分发**（最简单） | 采集默认端点（= 扬声器），输出只选**耳机** | 扬声器放原声，耳机放分发，两边都响 | 扬声器音量只能用系统音量，DuoCast 控制不了那一路 |
| **A. 显示器 HDMI 当中转**（不用装东西） | 系统默认输出改成 `CU34G3X (HD Audio Driver for Display Audio)`，DuoCast 采它，输出**耳机 + 扬声器** | 两路都由 DuoCast 控制，各自独立音量/EQ/延迟 | 所有系统声音都绕一趟显示器端点（多 60 ms 延迟）；显示器若有喇叭会多一处出声 |
| **B. 虚拟声卡**（最标准） | 装 VB-CABLE，播放器输出指向 `CABLE Input`，DuoCast 用「采集设备」选 `CABLE Output`，输出耳机 + 扬声器 | 最干净，系统提示音不受影响 | 要装一个驱动 |

方案 A 实测（默认端点切到 `CU34G3X`，ToneLoopProbe 播 0.3 正弦波，输出耳机 75% + 扬声器 55%）：

```
metrics peak A 0.5072 B 0.3089 | underrun A 0.0 B 0.0 ms | ...
metrics peak A 0.5652 B 0.3442 | ...
metrics peak A 0.4929 B 0.3003 | ...      ← 连续 8 秒稳定，无发散
```

两路都有电平、都稳定，说明不构成回路（因为采集端点 ≠ 任一输出端点）。

### 12.6 一句话总结

**采集端点绝不能同时出现在输出里。** 要么让它只做采集源（方案 A/B），
要么让它只做原声播放、由别的设备承担分发（方案 C）。

### 12.7 「让扬声器彻底不发声」——已实测

用户要的是「不要扬声器出声，只留耳机」。这时候不能靠静音扬声器（会连采集一起失掉），
而是**把播放器的输出搬走**：默认输出改成一个不出声的端点，扬声器就完全不在链路上。

配置：

```
系统默认输出：CU34G3X (HD Audio Driver for Display Audio)   ← 只做中转，不参与出声
DuoCast 采集：系统音频回环（默认输出 = CU34G3X）             ← 自动跟随，无需手改
DuoCast 输出：A = 耳机 (Realtek(R) Audio) 75%
              B = 耳机 (iKF-影刺 Pro) 60%
扬声器：不出现在任何一路里
```

实测各端点峰值（播放源：0.3 增益正弦波经默认端点）：

```
耳机 (iKF-影刺 Pro)                    0.6058    ← 分发输出
耳机 (Realtek(R) Audio)                0.4568    ← 分发输出
CU34G3X (HD Audio Driver for Display)  0.9243    ← 采集源（中转）
扬声器 (Realtek(R) Audio)              0.0000    ← 完全静默
```

DuoCast 侧电平同步正常（`peak A 0.7158 B 0.7139`，欠载 0.0，水位 60/60）。

**两条注意事项：**

1. 这个配置下**所有系统声音都经过显示器端点**，所以 DuoCast 必须开着；
   关掉它就没声音了（因为默认设备指向一个不出声的端点）。
   要恢复原样：把系统默认输出切回扬声器即可。
2. 如果显示器自带喇叭，会多出一处出声（因为信号确实送到了那个端点）。
   想彻底避开，用 VB-CABLE（方案 B）代替显示器当中转。

**运维要点：系统「默认输出」一旦被改回扬声器，扬声器就又开始响了。**

这不是程序的问题——采集必须跟着默认端点走。当前配置下如果发现扬声器又出声了，
先确认系统默认输出是不是被切回了扬声器（系统托盘音量图标 → 选择输出设备）。
程序会在 1 秒内跟随默认端点，所以「把默认切回扬声器」同时也是**恢复原状**的操作。

### 12.8 顺带修掉的一处 UI 卡顿

这一轮日志里出现了一批**待机状态**下的卡顿：

```
21:45:18 [warn] 界面线程卡顿 948 ms（待机）
21:45:19 [warn] 界面线程卡顿 841 ms（待机）
21:45:31 [warn] 界面线程卡顿 1228 ms（待机）
```

这些都是**同步 COM 调用挂在 UI 线程**上造成的：

- `Devices.Render()` / `Devices.Capture()`（`MMDeviceEnumerator` 枚举端点）在 `RefreshDevices` 里同步跑；
- 我新加的「每秒比对默认端点」也是同步 `GetDefaultAudioEndpoint`。

设备多、驱动响应慢、或默认设备正在切换时，单次调用能阻塞 800–1200 ms。改成：

| 位置 | 改法 |
| --- | --- |
| 设备列表刷新 | 新增 `RefreshDevicesAsync`：`Task.Run` 里枚举，回 UI 应用。热插拔、刷新按钮、改通道数都走它；只有启动时那一次保持同步（后续绑定逻辑依赖结果） |
| 默认端点比对 | 新增 `AudioEngine.QueryDefaultRenderEndpoint()`（**自建枚举器**，可从后台调用），`Task.Run` 查询 + `ContinueWith` 回 UI；带 `_checkingDefaultEndpoint` 防重入 |

实测：重启后故意用 `--probe-outputs` 反复打开/关闭 4 个端点制造设备事件，
**日志里 0 条卡顿告警**（修复前是 800–1228 ms）。

---

## 13. 0.1.4d：关掉软件之后耳机没声音（静音被遗留在系统里）

### 13.1 现场

用户反馈：关闭 DuoCast 后，在系统里把默认输出切回耳机，耳机仍然没有声音。

用 `tests/AudioProbe` 一查就清楚了 —— **系统里有 5 个音频会话处于静音状态，包括用户正在用的浏览器**：

```
[耳机 (iKF-影刺 Pro)]      ShellExperienceHost (pid 25828)  ★已静音
[耳机 (iKF-影刺 Pro)]      steam (pid 22360)               ★已静音
[耳机 (iKF-影刺 Pro)]      msedge (pid 29160)              ★已静音
[耳机 (Realtek(R) Audio)]  (系统声音)                       ★已静音
[耳机 (Realtek(R) Audio)]  msedge (pid 29160)              ★已静音
```

### 13.2 根因：「静音原输出」把状态留在了系统里

`OriginalAudioMute` 的实现是调 `ISimpleAudioVolume::Mute`，把默认端点上所有会话逐个静音。
这个状态**挂在会话上、跟着进程走**，不随 DuoCast 退出而消失：

- 正常退出（托盘 →「退出 DuoCast」）时，`OnClosing` 会 `_engine.Dispose()` → `Stop()` → `Disarm()` → `RestoreAll()`，能恢复；
- 但**进程被强制结束 / 崩溃 / 被任务管理器杀掉**时，这一串根本不会执行，静音就留在系统里。

而「静音后会连采集一起失掉」这件事本来就让这个功能不可靠：自检有时判「可用」并保持静音，
有时判「不可用」再放开——取决于当时的负载和端点状态。用户看到的随机「没声音」有很大一部分来自这里。

### 13.3 修法：默认不做这件事

`AppSettings.MuteOriginal` 新增，**默认 false**；`AudioEngine.ArmOriginalMute` 直接早退并写一条日志：

```
未静音原输出（默认行为）：原设备会照常出声。想关掉它需要在 settings.json 里把
muteOriginal 设为 true，但 Windows 上静音会话会连采集一起失掉，通常不划算。
```

想恢复老行为的人可以手动在 `%AppData%\DuoCast\settings.json` 里加 `"muteOriginal": true`。

### 13.4 顺带修的另一半：退出时把默认设备挪走

「关掉软件后没声音」其实有两个成因，静音只是其一。另一个是**默认输出还指着那个不出声的中转端点**
（显示器 HDMI / 虚拟声卡）——程序关了，没人再把声音送出去，自然一片安静。

现在 `OnClosing` 里多一步 `RestoreDefaultEndpointOnExit()`：

- 只在「当前默认 **仍然等于** 我们采集的那个端点」时才动手 —— 用户自己切到别处的，一律不碰；
- 目标是**第一路输出设备**（那本来就是用户想听的）；没有输出设备时退回程序启动时的默认；
- 切换结果写日志：`退出时把默认输出从「CU34G3X」切到「耳机 (Realtek)」，避免关掉程序后没声音。`

> 这一条没有做端到端验证：触发它需要走「托盘 → 退出 DuoCast」的优雅退出路径，
> 而本机自动化点不到托盘菜单。`IPolicyConfig::SetDefaultEndpoint` 本身在
> `tests/DefaultDeviceProbe` 里验证过（role 0/1/2 全返回 0、默认确实改变）。

### 13.5 静音卡住了怎么救回来

```powershell
# 放开所有 Render 端点上被静音的会话（会逐个列出恢复了谁）
& C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\tests\AudioProbe\bin\Release\net8.0-windows\AudioProbe.exe --unmute-all
```

输出示例：

```
[恢复] 耳机 (iKF-影刺 Pro) 上的 ShellExperienceHost (pid 25828)
[恢复] 耳机 (iKF-影刺 Pro) 上的 msedge (pid 29160)
[恢复] 耳机 (Realtek(R) Audio) 上的 系统声音
共恢复 5 个会话
```

也可以在系统「音量合成器」里逐个应用取消静音，只是慢一些。

---

## 14. 0.1.4e：`--quit`（优雅退出）与退出时的托盘崩溃

### 14.1 为什么需要 `--quit`

「退出时恢复默认设备」这段逻辑只有在**走正常关闭流程**时才执行。而之前能从外部触发的只有：

- `taskkill /F` —— 强杀，不走 `OnClosing`，恢复逻辑等于不存在；
- 关闭窗口 —— 程序只是隐藏到托盘（`e.Cancel = true`），不是退出。

于是加了一条命名事件通道：

```csharp
private const string EventName = @"Local\DuoCast.QuitRequested";
```

- 运行中的实例起一个后台线程 `WaitOne()`；
- `DuoCast.exe --quit` 打开同名事件并 `Set()`，然后自己退出（码 0；没有实例在跑时返回 2）；
- 收到信号的实例 `Dispatcher.BeginInvoke(ExitApplication)` → `Close()` → `OnClosing` 完整清理。

```powershell
# 优雅退出（会让默认输出回到第一路输出设备）
& "$env:LOCALAPPDATA\Programs\DuoCast\DuoCast.exe" --quit
```

### 14.2 顺手修掉退出瞬间的空引用

第一次实测 `--quit` 时，退出过程中甩了一条崩溃记录：

```
System.NullReferenceException
   at System.Windows.Forms.NotifyIcon.UpdateIcon(Boolean showIconInTray)
   at DuoCast.TrayIcon.SetRunning(Boolean running, String summary)   ← UI/TrayIcon.cs:75
   at DuoCast.MainWindow.ResetRuntimeState()                          ← MainWindow.xaml.cs:1540
```

原因是时序：`OnClosing` 里先 `_engine.Dispose()`（内部 `Stop()` → `RaiseLog` → `Dispatcher.BeginInvoke` 更新状态栏），
再 `_tray.Dispose()`；那条排队的回调在托盘释放**之后**才执行，
`ResetRuntimeState()` 里 `_tray.SetRunning(...)` 就摸到了已释放的 `NotifyIcon`。

修法：`TrayIcon` 加 `_disposed` 标志，`SetRunning` / `SetStatus` 先判断，`Dispose` 本身也做成幂等。
退出流程不该产生崩溃记录——否则「崩溃日志」这个信号会被自己的正常退出污染。

### 14.3 实测（完整闭环）

```
12:39:44.754 [info] 已向运行中的实例发送退出请求（--quit）。
12:39:44.947 [info] 已停止分发。
12:39:45.120 [info] 退出时把默认输出从「CU34G3X (HD Audio Driver for Display Audio)」
                    切到「耳机 (iKF-影刺 Pro)」，避免关掉程序后没声音。
12:39:45.139 [info] 退出，代码 0
```

| 检查项 | 结果 |
| --- | --- |
| 退出码 | 0 |
| 崩溃记录 | 退出前后都是 1 个（旧的），**没有新增** |
| 默认输出 | 从 `CU34G3X`（采集端点）变成了 `耳机 (iKF-影刺 Pro)`（第一路输出） |

### 14.4 本轮的一轮完整回归（14 小时长跑 + 端到端）

| 项 | 结果 |
| --- | --- |
| 连续运行 | 14 小时，382 MB，**0 条卡顿、0 次崩溃** |
| 热插拔 | 日志可见 `11:43:23 通道 A 已接入 耳机 (iKF)` → `11:43:54 设备已移除，该路已断开` → `12:08:11 再次接入` |
| 端到端电平 | 灌入 0.300 正弦波到默认端点 → 输出端点实测 **0.2991**（几乎无衰减） |
| 扬声器静默 | `扬声器 (Realtek(R) Audio)：0.0000` |
| 会话静音数 | 0（`muteOriginal=false` 生效） |

---

## 15. 0.1.4f：让「扬声器静默」不依赖手动改系统设置

### 15.1 现象：过了几个小时，扬声器又开始响

用户报「扬声器仍然有声音，无法静默」。查现场：

- 系统**没有**重启（`LastBootUpTime` 显示已连续运行 20.4 小时）；
- 但**默认输出已经从 `CU34G3X` 变回了 `扬声器`**；
- 于是 16:55 那次启动分发采的是扬声器，播放器的原声自然从扬声器出来。

上一版的做法是「让用户手动把系统默认设备改到不出声的端点」。这条路不可靠 ——
Windows 换设备、驱动重置、插拔耳机、某些程序抢默认，都会把它改回去。
用户看到的就是「昨天配好了，今天又失效」，而且是无声无息地失效。

### 15.2 改法：程序自己维持「中转端点」

`AppSettings.RelayDeviceId` 新增（null = 不启用）。启用后：

| 时机 | 动作 |
| --- | --- |
| 开始分发 | 把系统默认输出搬到中转端点，并记下原来是什么（`_relayPreviousDefault`）；等 450 ms 让系统生效再采集 |
| 停止 / 退出 | 若默认仍停在中转端点，搬回原来那台设备；用户自己改到别处的则不覆盖 |
| 运行中每秒比对 | 默认被改走就**切回中转端点**（而不是跟随），否则那台设备立刻变成「原声 + 分发」双重出声 |

v0.1.5 起，中转端点有了正式的设置入口（「高级设置 → 扬声器静默 · 中转端点」），
不需要再手改 JSON。分发运行中禁止修改下拉值；停止后改，下次开始分发生效。

原默认端点 id/名称会落盘到 `relayPreviousDefaultId` / `relayPreviousDefaultName`。
正常停止/退出会清掉这笔记账；进程被强杀/崩溃时，下次启动先检查当前默认是否仍停在
中转端点，能恢复就恢复，恢复不了则退回第一路输出或任一非中转端点。没有这笔记账时
不碰系统默认，避免把用户自己手动设置的中转端点误改掉。

日志会写清楚：

```
17:00:46 [info] 分发前把默认输出搬到中转端点：「耳机 (iKF-影刺 Pro)」→「CU34G3X (…)」。停止或退出时会搬回去。
17:01:17 [info] 已把默认输出恢复为「耳机 (iKF-影刺 Pro)」。
```

### 15.3 这一轮踩的两个坑（都已修）

**坑 1：回路闸门的执行顺序错了。**
闸门（「输出设备 == 采集端点就跳过该路」）原来写在「切换中转端点」**之前**。
于是它拿"将被搬走的旧默认设备"去做比较 —— 实测把 `输出 A = 耳机 (iKF)` 整路跳过了，
日志还写着 `已跳过输出 A：与系统回环采集端点相同`，可采集端点明明是显示器。
现在闸门移到 `SwitchToRelayEndpointAsync()` 之后，并按新的总线复位忙碌状态。

**坑 2：旧版本退出时把新字段抹掉了。**
第一次配 `relayDeviceId` 是「先写设置、再 `--quit` 旧实例」。
旧实例的程序集里没有这个属性，`Persist()` 用内存对象整个重写 JSON，字段就丢了，
表现是「配了没用」。正确顺序是**先退出、再写设置**（新版本会保留该字段）。

### 15.4 实测（完整链路）

```
17:00:46 分发前把默认输出搬到中转端点：「耳机 (iKF)」→「CU34G3X」
17:00:48 已启动：系统音频回环（默认输出：CU34G3X）
17:00:48 输出 A = 耳机 (iKF-影刺 Pro)      ← 不再被误跳过
17:00:48 输出 B = 耳机 (Realtek(R) Audio)
```

灌 0.300 正弦波到默认端点后，各端点实际峰值：

| 端点 | 峰值 | 角色 |
| --- | --: | --- |
| CU34G3X | 0.3001 | 采集源（中转） |
| 耳机 (iKF) | 0.2993 | 分发输出 |
| 耳机 (Realtek) | 0.5567 | 分发输出（音量更高） |
| **扬声器** | **0.0000** | **完全静默** |

退出：

```
17:01:17 [info] 已停止分发。
17:01:17 [info] 已把默认输出恢复为「耳机 (iKF-影刺 Pro)」。
17:01:18 [info] 退出，代码 0
```

### 15.5 怎么启用

打开「高级设置 → 扬声器静默 · 中转端点」，从下拉列表里选一个**不出声**的端点，
下次开始分发时生效。下拉里会标出当前默认设备；如果选到正在作为输出通道的设备，
面板会直接给出啸叫警告。

仍然可以手改 `%AppData%\DuoCast\settings.json`（例如脚本化部署）：

```json
"relayDeviceId": "{0.0.0.00000000}.{16114e36-051f-49e5-ab62-481d7222eb9c}"
```

查 id 的办法：`tests/DefaultDeviceProbe/bin/Release/net8.0-windows/DefaultDeviceProbe.exe --list`。

> 注意：**不要**把它填成你要出声的那台设备，那样会变成「采集端点和输出端点同一个」，
> 也就是回路，会被闸门拦下或触发啸叫警告。

---

## 16. 已修：静音十秒后「延迟、放不出声」

> 状态：**已修复并实测通过**（0.1.4g）。

### 16.1 现象

分发开始后，先放一段声音再暂停。电脑完全没有音频输出大约 10 秒后，DuoCast 开始「延迟」，
再放声音时放不出来（或要等一段时间才恢复）。

### 16.2 机制（代码层面已确认）

1. **端点静默后，WASAPI 回环不再送数据。** 音频引擎在端点没有活动流时会挂起该 stream
   （大约十秒量级；HDMI / 蓝牙端点尤其明显）。`DataAvailable` 不再触发，
   `StereoRing` 的写指针 `_written` 就此停住。
2. **读指针却继续按实时速度前进。** `ReadInterpolated` 里 `pos += step` 是无条件推进的：

   ```csharp
   for (int f = 0, d = 0; f < frames; f++, d += 2)
   {
       var i0 = (long)pos;
       if (i0 > lastValid - 1 || i0 < oldestValid) { dest[d] = 0f; underruns++; }  // 读空 = 静音
       pos += step;                                                              // 但位置照走
   }
   ```

   于是「缓冲水位」变成负数：`BufferedMs = (_written - _readPosition) / sr * 1000`。
   静默 10 秒就是 **−10000 ms**。之前日志里那条 `buffered A 0.1 B -39.8` 就是同一个现象的小号版本。

3. **漂移补偿把情况变得更糟。** 补偿按毫秒误差线性映射：

   ```csharp
   var errorMs = (available - target) / sr * 1000.0;   // ≈ −10000
   correction = Math.Clamp(errorMs / 50.0 * 0.002, -0.002, 0.002);   // 被钳到 −0.002
   ```

   水位远低于目标时它选择「放慢读取」（step ≈ 0.998），而读指针本来就已超前 10 秒——
   恢复播放后要靠每帧 0.2% 的差距去追，等于追不回来。**用户感受到的「延迟、放不出声」
   就是这段时间：读指针跑在写指针前面，所有采样都命中 `i0 > lastValid` 分支，输出的是静音。**

4. **为什么日志里没有「无数据流」告警。** `UpdateChannelHealth` 判据是
   `RenderedFrames` 是否停滞，而 `_renderedFrames` 在每块输出时无条件累加
   （`Interlocked.Add(ref _renderedFrames, frames)`），环空时照样增长。
   所以这个探针**看不见「采集停了、输出还在放静音」**这种情况。

### 16.3 修法（已实施）

在 `ChannelOutput.Pull` 里加了「静默期重同步」，三处改动：

**① 读空即贴合写指针**

```csharp
if (available <= 0)
{
    _readPosition = _ring.TotalWritten;          // 水位永远不为负
    _silent = true;
    Volatile.Write(ref _correctionPpm, 0);       // 静默期不让补偿器空转
    Array.Clear(destination, 0, frames * 2);
    return;
}
```

这样静默 10 秒后水位是 `0` 而不是 `−10000`，恢复播放时新数据一到就能接着播，
不会再出现「读指针跑在写指针前面、输出十秒静音」。

**② 静默期把漂移补偿归零**

第一版没做这一步，实测日志里静默期 `drift` 一直是 **−2000 ppm（顶到饱和）**，
恢复后仍压着读取速度，水位从 0 爬到 60 ms 要三十秒 —— 用户会感觉「声音慢慢才变正常」。
静默期没有数据可调，补偿器本来就该停手。

**③ 恢复时退回「等预灌」状态**

```csharp
if (_silent)
{
    _silent = false;
    _primed = false;          // 攒够目标水位再出声，只多等 60 ms
    Volatile.Write(ref _correctionPpm, 0);
    Array.Clear(destination, 0, frames * 2);
    return;
}
```

从 0 水位直接起播，第一块必然见底（实测会先欠载 10 ms）。退回预灌状态后，
`!_primed` 分支不推进读指针、只输出静音，6 块（60 ms）后水位达标，
再走原有的 20 ms 淡入正常出声 —— 恢复的那一点点间隙人耳感知不到。

另外 `_underruns` 刻意**不**统计静默期：欠载的含义是「有数据但来不及」，
而这里是「根本没数据」，混在一起会让真正的欠载失去诊断价值。
静默块单独记在 `_silentPulls`，积压对齐记在 `_resyncs`（都作为属性暴露）。

### 16.4 实测对比

同一场景：播 6 秒 → 静默 15 秒 → 再播 6 秒。

| 指标 | 修复前 | 修复后 |
| --- | --- | --- |
| 静默期 `buffered` | 持续为负（−10000 量级） | **0.0 ms 稳定** |
| 静默期 `drift` | −2000 ppm 顶饱和 | **0.0 ppm** |
| 恢复瞬间 `buffered` | 1.8 → 20.7（6 秒只爬 20 ms） | **立即 60.0 ms** |
| 恢复后欠载 | 持续累积 | 过渡块 10 ms，之后不再增长 |

日志片段（修复后，`buffered` 在第 23 行从 0 直接跳到 60）：

```
metrics ... | buffered A 0.0 B 0.0 / 60 ms | ...     ← 静默 14 条，全 0
metrics ... | buffered A 60.0 B 50.0 / 60 ms | ...   ← 恢复，立刻到位
```

### 16.5 遗留

- 进入静默的那一块仍会记 10 ms 欠载（`available` 在 0 和一块之间时的过渡），一次性，不影响使用；
- 顺带确认：如果把 `relayDeviceId` 换成 VB-CABLE 这类虚拟声卡，端点永远有活动流，
  压根不会触发端点挂起，这条路径等于不存在。想更省心可以换。

---

## 17. 0.1.6：运行中增删通道、空闲自动停止、按设备 EQ 档案

这一轮补的是「两边都还没做」的三项，全部落在 Windows 版上；mac 版可以直接照这套语义实现。

### 17.1 增删通道不再掐断正在放的那几路

之前 `AudioEngine.SetChannelCount` 的第一件事就是 `Stop()`，理由是「通道数组要重建」。
但用户的实际动作是「我想多开一路」，另外两路正在听的歌被整段掐掉，感受上就是
「改个数字就断播」。0.1.6 改成原地增删：

- 引擎新增 `ApplyChannelsLive(count, deviceIds, removeIndex)`：在 `_channelsGate` 保护下
  增删通道对象，随后 `ReconcileOutputs` 逐路比对，**只重开设备真的变了的那一路**，
  其余输出流不碰、不重建、不断流。
- 删中间一路时，后面的通道依次前移并重新贴标签（`ChannelOutput.Relabel`），
  避免日志里 B 的位置报的是 C 的设备。
- 采集回调、文件泵、`PeakLevel`、`MaxBufferSurplusMs`、`Stop` 遍历通道时都改为
  先取快照（`SnapshotChannels`），否则采集线程每 5–20 ms 一次的遍历会撞上
  「集合已修改」异常，直接把输入打死。
- 新增/切换出来的通道会立刻套用槽位的音量 / 延迟 / EQ（`ApplyAllStateToEngine`），
  不会以默认 80% 先响一下再变。

界面文案同步改了：卡片 × 的提示从「会停止分发」改为「其它通道继续输出」，
状态栏在运行中改通道数时显示「其它通道未中断」。

### 17.2 空闲自动停止

高级设置新增「空闲自动停止」：关闭 / 5 / 10 / 30 分钟，默认关闭。

- 判据是引擎所有通道的最高峰值低于 0.0005（约 −66 dBFS）并持续 N 分钟；
  底噪不会把计时器一直清零。
- 到点走的是和「停止」按钮同一条路径（`StopDistributionAsync`），
  因此中转端点会照常恢复，不会把系统默认留在不出声的端点上。
- 阈值只给三档，因为给连续滑杆只会让人纠结；这类常驻程序默认必须不自动停。

### 17.3 按设备命名的 EQ 档案

此前只有「按端点记忆的上次曲线」，没有可复用的档案。现在：

- `AppSettings.EqProfiles`：名字 → 10 段增益，最多 24 条，名字 Trim 后 24 字以内；
- `DeviceSettings.EqProfile`：这台设备默认套用哪条档案；档案被删时绑定自动失效；
- 均衡器窗口新增「EQ 档案」卡片：下拉选档案（选中即套用并绑定到当前设备）、
  输入名字保存当前曲线、删除档案。手动拖任意滑块会**解除绑定**并提示，
  避免用户刚调好的听感在下次接入设备时被档案静默覆盖。
- 绑定的优先级高于设备临时曲线：启动、热插拔、手动切设备都走
  `ResolveDeviceEq`，有档案用档案，没有才用上次的临时值。

### 17.4 设置 schema 升到 4

新增字段：`idleStopMinutes`、`eqProfiles`、`devices[*].eqProfile`。
`schemaVersion` 从 3 升到 4，旧文件按原逻辑迁移；新增 9 个单测覆盖
空闲档位归一化、档案 Trim / 限幅、档案删除后绑定清理、DeviceSettings 克隆。

### 17.5 验证状态

- Release 构建 0 警告 0 错误；单测 70 通过 / 0 失败；便携包通过 `Verify-Portable.ps1`。
- **运行中增删通道**（Session 1，虚拟端点「远程音频」+ `Alarm01.wav` 循环）：
  - 分发中点「3」：状态栏「通道数已在分发中改为 3（其它输出未中断）」，A 路峰值
    持续刷新（−16 dBFS 左右），说明输出流没有被重建；
  - 高级设置实时读数从 `帧 143,690` 继续增长到 `帧 1,129,986`、`水位 64.3 ms`、
    `欠载 0.0 ms`，帧计数未归零即证明 A 路从未 Stop；
  - 再删掉中间一路 B：状态栏「通道数已在分发中改为 2（其它输出未中断）」，
    A 继续出声，C 前移成 B 并重新贴标签。
- **卡片状态**：增删通道会重建卡片，早期版本重建后 A 会显示「未连接」（实际仍在出声）。
  0.1.6 在重建后按引擎真实运行态回填（`RestoreRunningCardStatuses`），
  已复测：运行中点「3」后 A 仍显示「已连接 · 远程音频」。
- **空闲自动停止**：用 5 秒静音 WAV 循环分发，`idleStopMinutes = 5`，
  22:30:36 启动、22:35:36 自动停止，状态栏「已连续 5 分钟没有音频，自动停止分发。」，
  日志同步记录，停止后引擎回到待机、通道卡片恢复「已选择 · 未启动」。
- 仍需实机验收：真实 Realtek / 蓝牙 / HDMI 端点上的增删通道、拔插、锁屏、混合 DPI、
  双蓝牙同时出声；当前会话只有一块虚拟端点，第二三路只能是空槽。

## 18. 0.1.7：环形缓冲末帧与损坏设置修复

0.1.7 不带新功能，只修两个由新增测试抓到的缺陷，并把空闲停止 / EQ 档案规则抽成 Core 可测逻辑。

### 18.1 环形缓冲最后一帧不再被当成欠载

`StereoRing.ReadInterpolated` 原来用 `i0 > lastValid - 1` 判断欠载，这会把「当前可读的最后一帧」
也算成越界并补零。播放连续时读指针通常落后于写指针，问题不明显；一旦读指针追到写指针，
就会丢一帧，听起来是一次极短的咔哒。

现在改为 `i0 > lastValid` 才算欠载；`i0 == lastValid` 时没有下一帧可插值，直接保持当前帧。
回归用例：`LastFrameHoldsCurrentSampleInsteadOfUnderrun`。macOS 的 C 环形缓冲此前已修过同一问题。

### 18.2 `channels: [null]` 不再空引用

手改或损坏的 `settings.json` 可能出现：

```json
"channels": [null, { "volume": 40 }]
```

`AppSettings.Normalize` 原来直接解引用数组项，会抛 `NullReferenceException`，启动界面还没画出来就退出。
现在空项补成默认通道（第一路 78%，其余 52%），并补了 `NullChannelEntryIsReplacedWithDefault`
和 `NullCollectionsInJsonAreRebuilt` 两个用例。

### 18.3 可测性整理

- 新增 `DuoCast.Audio.IdleStopTracker`：空闲自动停止的计时、阈值、时钟回拨、停止后重新计时
  全部可注入时间，单测不用真等 5 分钟。
- 新增 `DuoCast.DeviceEqResolver`：设备档案优先于临时 EQ 的规则从 `MainWindow` 抽到 Core，
  档案丢失回退、大小写、短曲线补齐、越界限幅都有用例。

### 18.4 验证状态

- Release 构建 0 警告 0 错误；单测 120 通过 / 0 失败。
- Core 覆盖率：行 99.29%（425 / 428），分支 96.44%；剩余 3 行是 EQ 限幅的防御分支。
- 依赖扫描：三个工程均无已知漏洞包。
- INT-01 双路冷启动 60 秒（Realtek + Steam Streaming Speakers，本地 440 Hz 测试音）：
  57 条 metrics，A/B 欠载均为 `0.0 ms`，峰值 0.195 / 0.130，漂移收敛到 −5 / +191 ppm。
- INT-02（运行中拔插）、INT-05（锁屏）、INT-06（睡眠唤醒）未在本轮执行：当前会话非管理员，
  无法安全禁用端点；锁屏/睡眠会锁死当前远程会话，需用户在场时再做。

## 19. 0.1.8：开机自启（静默到托盘）

这是启动体验的优化，不改变分发路径，也不引入新的音频行为。

### 19.1 用户看到的行为

- 高级设置新增「开机时启动（静默到托盘）」，默认关闭。
- 开启后写入当前用户启动项
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，值为
  `"<当前 exe 路径>" --autostart`；不需要管理员权限，不写 HKLM，不建计划任务。
- 登录 Windows 时只把控制面板收进托盘，**不会自动开始分发**。托盘双击恢复窗口，
  行为与手动关闭窗口后一致。
- 便携包换目录后，下次启动会用新路径覆盖同一个值；不会留下两条启动项。
- 关闭开关会删除该值。写入失败时设置和按钮都保持原状，并在提示里给出原因，
  不会出现「界面显示开启、实际没注册」的假成功。

### 19.2 实现

- Core 新增 `StartupCommandLine.Build`：负责 exe 路径加引号、追加 `--autostart`，
  空路径/含双引号路径直接拒绝；4 个单测覆盖普通路径、空格路径、Trim 和非法输入。
- App 新增 `Platform/StartupRegistration`：只操作 HKCU 的 Run 键，读写失败都返回原因。
- `CliOptions` 增加 `--autostart`；`App.OnStartup` 在正常 `Show()` 后调用
  `MainWindow.HideToTray()`，`RestoreWindow()` 恢复任务栏按钮。
- 设置 schema 升到 5；旧 v4 文件缺少 `startWithWindows` 时按 false 处理，无需迁移动作。

### 19.3 验证状态

- Release 构建 0 警告 0 错误；Core 单测 125 通过 / 0 失败。
- Core 覆盖率：行 99.31%（432 / 435），分支 96.50%。
- 真实 UI 自动化（当前会话，点击「高级设置」→「开机时启动」）：
  - 开启后按钮变「开启」，提示「已注册当前用户启动项」，注册表值为
    `"C:\...\DuoCast.exe" --autostart`，`settings.json` 的 `startWithWindows=true`；
  - 关闭后按钮变「关闭」，注册表值被删除，`settings.json` 为 false。
- `DuoCast.exe --autostart`：进程存活、`MainWindowHandle=0`（窗口未显示），
  `--quit` 后正常退出。
- 尚未验证：真实注销/重启后的登录自启（需要用户在场）；Windows「启动应用」
  被用户或策略禁用时，注册表仍存在但不会启动，这是系统层行为，程序无法可靠探测。

## 20. 0.1.9：对齐 macOS 0.2 的自动重连

这一轮只补一个真实的跨平台差异：Windows 的自动重连此前是 3 次、1/2/5 秒，
macOS 0.2 是 5 次、1/2/5/10/30 秒；更关键的是，macOS 会把「流在跑但设备
不来拉数据」也送进重连状态机，Windows 之前只标红、不重开。

### 20.1 用户看到的行为

- 某一路启动失败或输出中断后，按 1 / 2 / 5 / 10 / 30 秒退避，最多尝试 5 次。
  蓝牙耳机被系统挂起十几秒再回来时，不会在第 3 次（约 8 秒）就提前放弃。
- 某一路渲染帧数连续 1.5 秒不增长时：
  1. 卡片标红「无数据流」；
  2. 引擎停掉这一路再重开，不碰其它通道；
  3. 重开后等 1.2 秒确认真实渲染帧数，仍为 0 才进入下一次退避；
  4. 数据恢复后卡片自动复绿并显示「已恢复数据流」。
- 等待重连期间如果设备自己恢复出帧，取消这次人为重开，避免无谓断一下。
- 同一路只允许一条重连任务；输出中断事件和健康检查同时触发时不会叠加。

### 20.2 实现

- `ReconnectPolicy` 默认次数 3 → 5，退避表增加 10 s / 30 s。
- `AudioEngine.RequestChannelRecovery(index)`：供健康检查调用，按 `ChannelOutput`
  引用去重；运行中的通道先 `Stop()` 再 `Start()`，停后等待 1.2 秒验证帧数。
- `AudioEngine.ScheduleChannelRecovery` 同时服务「输出中断」与「无数据流」两条路径；
  重连任务结束、取消或失败都会从去重集合移除。
- `MainWindow.UpdateChannelHealth` 在首次判定无数据流时触发重连；重连期间不再把
  `_starved` 清掉，只有真实帧数恢复才复绿，避免「刚 Start 就显示已恢复」。
- 单测更新：`ReconnectPolicy` 覆盖 5 次上限与完整退避表；Core 测试仍为 125 个。

### 20.3 与 macOS 0.2 的逐项结论

| 能力 | macOS 0.2 | Windows 0.1.9 | 结论 |
| --- | --- | --- | --- |
| 1–3 路输出、单路移除 | 有 | 有，且运行中增删不中断其它路 | Windows 领先 |
| 每路音量 / 静音 / 延迟 / EQ | 有 | 有 | 对齐 |
| EQ 四组预设 | 每路卡片内 | 独立均衡器窗口，按当前通道写入 | 功能等价 |
| 系统声音 / 采集设备 / 文件 | 有 | 有 | 对齐 |
| 按 App 采集 / 正在出声标记 | 有 | 有，按可执行文件归并 | 对齐 |
| 缓冲 / ASRC 设置 | 40/50/60/80/120 ms | 40/50/60/80/120 ms | v0.1.10 对齐；默认 60 ms，50 ms 为低延迟档（见 §21） |
| 自动重连 | 1/2/5/10/30 s ×5，含无数据流 | 同左 | v0.1.9 对齐 |
| 无锁环形缓冲 | C11 SPSC | Interlocked SPSC | 对齐 |
| 热插拔 / 锁屏停止 / 快捷键 / 托盘 | 有 | 有 | 对齐 |
| 开机自启 / 空闲停止 / 命名 EQ 档案 | 无 | 有 | Windows 额外能力 |
| `mutedWhenTapped` 原声静音 | Process Tap 原生支持 | 回环取端点混音之后，原理互斥；用中转端点方案规避 | 平台差异，不是缺项 |
| 录屏 / 音频权限提示 | 需要 | 回环不需要 | 平台差异 |

macOS README 5.4 / 5.5 提到的「每 App 独立音量」「设备音量滑块」在这份
`duocast-mac` 源码里没有对应实现（没有 `AppTapMixer`，也没有
`kAudioDevicePropertyVolumeScalar` 调用），因此没有作为本轮对齐目标；等 mac
侧真正合入后再跟。

### 20.4 验证状态

- Release 构建 0 警告 0 错误；Core 单测 125 通过 / 0 失败。
- Core 覆盖率：行 99.31%（434 / 437），分支 96.54%（223 / 231）。
- 发布包双路 440 Hz 冒烟：11 条 metrics，A/B 欠载均为 0，日志无异常。
- 未做真实蓝牙挂起后的物理恢复测试：当前会话没有可安全断开的蓝牙链路；
  代码路径通过单测、构建和健康检查逻辑审查，需有蓝牙耳机时再做一次实机验收。



## 21. 0.1.10：补齐 50 ms 缓冲与采集格式

这一轮是第二次对照 macOS 0.2 的收尾。功能面已经基本齐了，剩下的是两个「看起来有、实际差一档」的细节。

### 21.1 50 ms 缓冲档

macOS 0.2 的 `bufferOptions` 是 40 / 50 / 60 / 80 / 120 ms，Windows 之前只有 40 / 60 / 80 / 120。设置页现在也是五档，`AppSettings.BufferMs` 的归一化边界为：

- `<= 45` → 40；
- `<= 55` → 50；
- `<= 70` → 60；
- `<= 100` → 80；
- 其余 → 120。

这样 40 / 50 / 60 三个档位都能原样保留，不会被吸到相邻档。默认仍是 60 ms：WASAPI 的 15.6 ms 定时器下，50 ms 更贴近边界，属于低延迟档，不是默认档。

### 21.2 采集设备格式

`Devices.Capture()` 读取每个采集端点的 `AudioClient.MixFormat`，在菜单里显示成 `48000 Hz · 2 ch`。读取失败（设备被独占、驱动异常）只省略格式，不影响设备枚举。按钮本身仍显示名称，避免按钮被格式文本撑长；格式只在菜单项里出现。v0.1.11 起选中设备后按钮右侧另有一枚 `CaptureFormatText` 小标签，显示同一格式，不挤占按钮宽度。

### 21.3 验证状态

- Release 构建 0 警告 0 错误；Core 单测 130 通过 / 0 失败。
- Core 覆盖率：行 99.31%（434 / 437），分支 96.54%（223 / 231）。
- 50 ms 双路 440 Hz 实测 30 秒：26 条 metrics，目标全部 50 ms，A/B 最大欠载 0，缓冲水位在 45–55 ms 附近。
- 未做 45 分钟长稳，也未做真实蓝牙挂起后的物理恢复；这两项仍需有对应硬件时补测。

## 22. 0.1.11：采集设备的 mac 行为

这一轮不再加新面板，而是把「采集设备」这一路的行为补到和 macOS 0.2 的 `AppModel` 一致。前两轮已经补了格式显示，但真正影响使用的是设备切换和设备丢失。

### 22.1 运行中切换采集设备，停止分发

macOS `selectInputDevice(_ uid:)` 在 `isRunning` 时先 `stop()`，状态栏提示「采集设备已更改，分发已停止。请重新开始。」。

Windows v0.1.10 及以前只改 `_captureDevice` 和按钮文字，引擎仍用启动时那块设备采集，界面和实际输入对不上。v0.1.11 在菜单点击里比较新旧 ID：如果确实换了设备、引擎正在跑、当前是采集模式，就先 `_engine.Stop()` + `ResetRuntimeState()`，再写入新选择，状态栏给出同样的提示。

### 22.2 采集设备丢失，回退默认输入

macOS `refreshDevices()` 在 `selectedInputUID` 为空或已不在 `inputDevices` 时，选 `inputDevices.first(where: { $0.isDefault }) ?? inputDevices.first`；没有输入设备才置空。

Windows v0.1.10 在已选设备消失时只把按钮改成「选择采集设备」，`settings.json` 里的旧 ID 还在，设备插回后也不会自动恢复。v0.1.11 的 `EnsureCaptureDeviceSelected()` 统一处理：

- 存档里的设备还在，继续用；
- 不在了，选默认采集设备；没有默认就选第一块；
- 一块都没有，才清空选择；
- 正在采集模式运行且选择发生变化时，停止分发并提示；未运行时只更新按钮、格式标签和输入源文案；
- 选择变化后写回 `settings.json`，下次启动直接落到回退后的设备。

### 22.3 第一次启动直接选默认输入

macOS 在 `selectedInputUID == nil` 时也会选默认输入。Windows 之前第一次进「采集设备」会显示「采集设备 · 未选择」，必须手动点一次。v0.1.11 让 `EnsureCaptureDeviceSelected()` 在没有存档时同样落到默认输入，并写入设置。

### 22.4 格式标签与输入源文案刷新

v0.1.10 的格式标签只在「设备丢失」分支刷新；正常启动时 `SelectMode()` 先于 `_captureDevice` 绑定执行，`SourceText` 会停在「采集设备 · 未选择」，`CaptureFormatText` 也不会出现。

v0.1.11 在 `BuildCaptureMenu()` 末尾统一调用 `UpdateCaptureFormatText()`，并在未运行时用当前采集设备刷新 `SourceText`；`EnsureCaptureDeviceSelected()` 的「已选设备仍存在」分支也补了同样的刷新。UI Automation 已确认按钮、格式标签、输入源三处一致。

### 22.5 验证状态

- Release 构建 0 警告 0 错误；Core 单测仍为 130 通过 / 0 失败（本轮只改 WPF 层，Core 未变）。
- 空存档 + `mode=1`：启动后按钮为「麦克风阵列（默认）」，格式 `48000 Hz · 4 ch`，`settings.json` 写入默认采集设备 ID。
- 伪造 ID + `mode=1`：启动后回退默认采集设备，按钮、格式标签、`captureDeviceId` 三处一致。
- 有效的非默认设备 `Steam Streaming Microphone`：启动后保留原 ID，不被默认设备覆盖。
- 命令行 `--play` 文件分发仍正常启动，日志出现「已启动：本地文件」。
- **运行中切换采集设备的停止路径未做真机验证**：本机启动采集设备返回 `E_ACCESSDENIED (0x80070005)`（Windows 麦克风隐私/设备占用限制），无法进入运行态。代码路径已按 mac 行为实现，启动失败现在也会写入日志，待有可用麦克风权限的机器补测。

## 23. 0.1.12：单路起步失败不再拖垮整场

这一轮对齐的是 mac `AudioEngine.startChannels` 的逐路容错，不是界面文案。

### 23.1 mac 的行为

macOS `startChannels(sourceRate:devices:)` 对每个有设备的槽位单独 `do/catch`：某一路 `channel.start` 抛错时，只把索引和 `localizedDescription` 写进 `channelFailures`，其余通道继续启动。`AppModel.start()` 在 `isRunning = true` 之后检查 `channelFailures`：

- 状态栏追加 `· 起步失败：A ...；B ...`；
- 对每个失败索引调用 `scheduleRecovery(for:reason:)`；
- 失败路按 1 / 2 / 5 / 10 / 30 秒退避重连，其它路已经在出声。

只有「一个有设备的槽位都没起来」时，mac 才把整个启动判为失败。

### 23.2 Windows 之前的问题

`AudioEngine.StartOutputs` 是逐路直接 `_channels[i].Start(device, rate)`，没有 per-channel catch。任意一路抛异常，异常会穿出 `StartOutputs`，`MainWindow.StartDistributionAsync` 的 catch 再 `_engine.Stop()`，结果是一副耳机被别的程序独占，A/B 全部停掉。文件模式更早：`StartFile` 结束时没有调用 `EnableAutoRecovery`，即使单路失败被记下来，也没有重连状态机可用。

### 23.3 v0.1.12 的实现

- `AudioEngine` 新增 `ChannelStartupFailure(Index, DeviceId, DeviceName, Reason)` 和只读快照 `StartupFailures`；
- `StartOutputs` 每个槽位独立 `try/catch`：失败路先 `Stop()` 清理半开状态，记录设备名和 HRESULT，日志写「通道 B 起步失败（设备）：0x...」，`started` 继续累计其它成功路；
- 只有 `started == 0` 才抛 `InvalidOperationException`，消息带每一路的失败原因；
- `EnableAutoRecovery` 在启用重连状态机后调用 `SchedulePendingStartupRecoveries()`，把失败路逐个送进 `ScheduleChannelRecovery`；`StartFile` 也补上 `EnableAutoRecovery`，文件模式与系统/采集/按 App 模式共用同一套恢复；
- UI 在启动返回后读取 `StartupFailures`：状态栏追加「起步失败：B 0x...（正在自动重试）」，B 卡片显示「起步失败 · 自动重试中：...」，不再把整场标成失败；
- 健康检查在失败路真正出帧后把卡片改成「已恢复 · 设备名」；等 `DeviceId` 写入后再改，避免抢在 `Start` 末尾赋值前读成「(未选择)」；
- 重连次数耗尽进入 `Faulted` 时，失败路卡片改为「重连失败 · 请检查设备」；
- `StartFile` 的 `StartOutputs` 整体失败时补 `reader.Dispose()`，避免每次全失败漏一个文件句柄。

### 23.4 真机故障注入

没有用 mock，直接用 NAudio 在独立进程里以 `AudioClientShareMode.Exclusive` 打开输出端点，制造真实的 `AUDCLNT_E_DEVICE_IN_USE (0x8889000A)`：

1. **单路失败 + 自动恢复**：A 绑 Realtek，B 绑 Steam Streaming Speakers；先独占锁住 B，再启动 `--play` 20 秒 440 Hz 文件。日志出现「通道 B 起步失败（...）：0x8889000A」，A 的 metrics 正常（peak 0.1950、欠载 0），B 为「—」；B 卡片显示「起步失败 · 自动重试中」。第 1、2 次重连仍失败，释放独占锁后第 3 次成功，日志出现「通道 B 起步失败后已自动恢复」「通道 B 已自动恢复」，卡片变为「已恢复 · 扬声器 (Steam Streaming Speakers)」，B 电平 -17.7 dBFS，欠载 0。
2. **两路都失败**：同时独占锁住 A、B 后启动，日志与界面均为「启动失败：所有输出设备都启动失败：扬声器 (Realtek(R) Audio)：0x8889000A；扬声器 (Steam Streaming Speakers)：0x8889000A」，按钮回到「开始分发」、引擎回「引擎待机」，没有留下半运行状态。

### 23.5 验证状态

- Release 构建 0 警告 0 错误；Core 单测 130 通过 / 0 失败（本轮改动在 WPF/引擎层，Core 未变）。
- 单路失败与两路失败都用真实 WASAPI 独占锁复现；不是只读代码推断。
- **采集设备模式的单路失败未真机验证**：本机麦克风启动仍返回 `E_ACCESSDENIED (0x80070005)`，进不了采集运行态；代码与文件/系统模式共用 `StartOutputs` 和 `EnableAutoRecovery`，待有麦克风权限的机器补测。
- 未做 45 分钟长稳与真实蓝牙挂起后的物理恢复；这两项仍是有硬件时才能验收。


## 24. 0.1.13：运行中接入失败、空列表首次接管与陈旧重连

这一轮不是新增界面功能，而是继续对齐 mac 的设备变化状态机。审计发现三个 Windows 真实缺口。

### 24.1 mac 的行为

- `attachIdleChannels()` 在运行中把「有设备但通道未起来」的槽位接进引擎；`engine.attach` 失败时调用 `scheduleRecovery(for:index, reason:)`，不是只把界面标红。
- `handleDeviceChange()` 对新接上的空槽做同样处理：`attach` 抛错就排重连；`detach` 已移除设备时调用 `cancelRecovery(at:)`，清掉这一路在途的重连任务。
- `scheduleRecovery` 的 work item 每次执行前都会重新取 `device(for:index)`；槽位被清空或换设备后，旧任务不会把旧设备重新接回来。

### 24.2 Windows v0.1.12 的四个问题

1. **运行中接入失败只标红**：`HandleAdditions` 的 `AttachChannel` catch 只写「接入失败：...」，没有调用重连；`OnDevicePicked` 的「切换失败」同样只写红色文案。mac 会继续按 1/2/5/10/30 秒重试。
2. **`RequestChannelRecovery` 拒绝未运行通道**：attach 失败后通道已经 `Stop`，公开入口因 `!channel.IsRunning` 直接返回，即使 UI 想重连也进不去状态机。
3. **空列表首次接管被跳过**：`HandleAdditions` 的条件是 `initial || previousIds.Count == 0`。用户先开 App（此时没有任何输出设备），再插耳机时 `previousIds` 为空，整个接管分支被跳过，空槽不会自动接上新设备。
4. **陈旧重连可能复活已移除设备**：`DetachChannel` 只把 `desiredDeviceIds[index]` 清空，不取消已经在退避等待的任务；旧任务到点后仍拿原 `deviceId` 去 `Start`。mac 在 detach/remove 时会 `cancelRecovery`。

### 24.3 v0.1.13 的实现

- `HandleAdditions` 只跳过 `initial`，不再因为上一轮设备数为 0 而跳过；先开 App 后插设备也能自动接管。
- 新增 `MainWindow.MarkChannelRecovering(slot, prefix, message)`：卡片显示「接入失败 · 自动重试中：...」或「切换失败 · 自动重试中：...」，并把该槽位交给 `RequestChannelRecovery(..., allowStopped: true)`。
- `AudioEngine.RequestChannelRecovery` 增加 `allowStopped`；健康检查仍只处理「流在跑但没数据」，attach/切换失败可以处理已经 `Stop` 的通道。`restartRunning` 按调用时通道是否真的在跑决定。
- `AudioEngine.AttachChannel` 先写 `_desiredDeviceIds[index]`，再 `GetDevice`；`GetDevice` 自己抛异常时重连仍有目标 ID。
- `ScheduleChannelRecovery` 每次退避醒来都按**通道对象**重新定位当前 index（运行中删掉前面的通道会换下标），再复核 `_desiredDeviceIds`：
  - 目标为空：判定用户已清空/移除，取消本次重连；
  - 目标变成另一台设备：不退出，直接把本次任务的 `deviceId` 接力到新目标；
  - `channel.Start` 返回后再次复核；启动期间被清空或换目标时先 `Stop()`，避免旧设备占着独占模式。
- `HandleRemovals`、手动清空槽位、成功 attach 时清掉 `_startupFailed`，避免旧红色状态串到新设备。
- 健康检查恢复日志从「起步失败后」改为「接入/起步失败后」；卡片仍显示「已恢复 · 设备名」。

### 24.4 真机矩阵

Windows 真机（METEOR-KID，非管理员账号）2026-12-08 的结果：

1. **运行中接入失败 → 自动重连：通过**（`HotplugProbe` 场景 1）。独占锁 B 后 `AttachChannel(1, B)` 抛 `0x8889000A`，第 1 次重试仍失败；释放锁后引擎日志「通道 B 已自动恢复。」，B 的 `DeviceId` 与设备名写回，`RenderedFrames > 0`。
2. **运行中切换 B 到被独占端点 → 切换失败自动重试：通过（界面层）**。真实主窗口里 B 先连 Steam Streaming Microphone，独占锁 Steam Streaming Speakers 后从设备菜单切过去，卡片显示「切换失败 · 自动重试中：0x8889000A」；释放锁 1 秒内变「已恢复 · 扬声器 (Steam Streaming Speakers)」。
3. **退避期间清空槽位 → 旧任务取消：通过**（`HotplugProbe` 场景 2）。`DetachChannel(1)` 后日志「通道 B 已清空，取消本次重连。」，释放锁再等 9 秒 B 仍保持停止；换目标分支同样通过（场景 3：日志「改为重连新设备」，B 留在 Steam Streaming Microphone）。
4. **启动时零输出设备 → 启动后插一台：未验证**。构造这一场景需要管理员 `Disable-PnpDevice` 禁用全部 Render 端点，或物理拔光输出设备；当前会话是非管理员。

前三项不用真拔设备：用独占模式占住端点就能等价构造「设备被抢」。`tests/HotplugProbe` 已经把这些做成可重跑的探针
（直接驱动真实 `AudioEngine`，不 mock、不点界面）：

```powershell
dotnet build tests\HotplugProbe\HotplugProbe.csproj -c Release
tests\HotplugProbe\bin\Release\net8.0-windows\HotplugProbe.exe --seconds 20
```

退出码 0 表示三组全通过，1 表示有失败，2 表示端点不足（至少两个活动 Render 端点）。第 4 项仍需要禁用 PnP
设备或物理拔光输出设备才能构造，探针不覆盖。

### 24.5 当前验证状态

- Release 构建 0 警告 0 错误；Core 单测 130 通过 / 0 失败（Core 未改）。
- 真机：24.4 的 1/2/3 已通过（引擎探针 + 真实界面各一遍），第 4 项未覆盖，所以不写「四项全部已验证」。
- 仍未覆盖：启动零设备接管；50 ms 长稳（目前只有 20–30 秒冒烟）；采集设备运行中切换（本机麦克风启动返回 `E_ACCESSDENIED`）。
## 25. 0.1.14：采集设备打不开时给可操作提示

### 25.1 问题

Windows 上 `WasapiCapture.StartRecording()` 返回 `E_ACCESSDENIED (0x80070005)` 有两种常见原因：麦克风隐私设置没允许桌面应用访问，或者设备正被别的程序以独占模式占用。界面之前只显示「启动失败：拒绝访问。 (0x80070005 (E_ACCESSDENIED))」，用户不知道去哪儿改。

mac 侧对应的是 `permissionHint`（系统声音连续 3 秒数字静音后提示录屏权限）。Windows 的系统回环不需要权限，但「采集设备」的权限失败是能直接判定的，所以这里补一条明确提示。

### 25.2 实现

- 新增 `DuoCast.Core.CaptureFailure`：沿 `InnerException` 链识别 `UnauthorizedAccessException` 或 `HResult == 0x80070005`；`Describe()` 对权限类失败返回可操作文案，其它错误保留原始消息。
- `AudioEngine.StartCaptureDevice` 在 `StartRecording` 失败时包装为 `InvalidOperationException(hint, ex)`；日志仍保留完整堆栈和原始 HRESULT。
- 只对「采集设备」生效。「按 App 采集」的 `E_ACCESSDENIED` 语义不同（进程回环被拒或系统版本不支持），保持原样，避免把驱动/版本问题误报成麦克风权限。

### 25.3 验证

- 真机（METEOR-KID）：本机麦克风当前被隐私设置挡住，点「开始分发」后状态栏显示「启动失败：打不开采集设备（拒绝访问 0x80070005）：可能是 Windows 麦克风隐私设置没允许桌面应用访问…」，日志仍有 `WasapiCapture.StartRecording` 堆栈。
- Core 单测新增 8 个（`CaptureFailureTests`），总数 130 → 138；Release 构建 0 警告 / 0 错误。
- 未验证：权限打开后的采集正常出声、采集模式的单路失败（本机仍被拒）。


## 26. 0.1.15：文件播完只说「播放结束。」

### 26.1 问题

mac 0.2 的 `AudioEngine.onStopped` 在文件自然播完时把状态设为「播放结束。」。Windows 的引擎只在日志里写了「播放结束。」，界面在下一拍发现「运行中但引擎已停」后统一写成「分发已停止：输入源结束或设备异常，请检查后重新开始。」——一次正常收尾被说成可能的硬件故障，文案也与 mac 不一致。

真机复现：3 秒 440 Hz WAV、关闭循环，播到结尾后状态栏出现上面那句，而引擎实际是「引擎待机」。

### 26.2 实现

- `AudioEngine` 新增 `EndedNaturally`（`volatile bool`）：`StartOutputs` 每次启动清零；`FileLoop` 读到 EOF 且未开循环时置位，再写日志「播放结束。」
- `MainWindow.OnTick` 的「运行中但引擎已停」分支按该标志选文案：自然结束写「播放结束。」，其余仍是「输入源结束或设备异常」。
- 停止路径本身没改：`Detach`、设备异常、采集被掐断仍走原来的通用提示。

### 26.3 验证

- 真机（METEOR-KID）重跑同一条 3 秒文件、循环关闭：状态栏「播放结束。」、引擎「引擎待机」、日志「播放结束。」。
- 同一轮顺带真机确认（均与 mac 0.2 一致）：
  - 输出自检：A 单开 12480 帧、B 单开 13440 帧，同时打开各 20160 帧，弹窗逐路列出；
  - 按设备记忆：A 在 Realtek 100% 与 Steam Streaming Speakers 30% 之间往返切换，各自恢复自己的音量；
  - 静音不持久化：静音后重启，按钮回到「静音」。
- Release 构建 0 警告 / 0 错误，Core 138 测试通过。

## 27. 0.1.16：默认缓冲对齐 50 ms，状态栏补缓冲显示

### 27.1 问题

mac 0.2 的默认缓冲是 50 ms，状态栏常驻显示「缓冲 60 ms · 时钟补偿开 · 漂移 …」；Windows 默认是 60 ms，状态栏只有漂移和时钟，缓冲只能去高级设置里看。两处都是用户可见差异——新装用户拿到的端到端延迟比 mac 多 10 ms，运行中又看不到当前水位。

### 27.2 实现

- `AppSettings.BufferMs` 默认从 60 改为 50；`Normalize()` 的 40/50/60/80/120 档位不变，老配置里已存的 60 保持不动。
- 状态栏在快捷键与漂移之间新增 `BufferText`，显示「缓冲 N ms」，`OnBufferChanged` 与启动初始化时刷新；`DriftText` 原有的「漂移补偿已关闭」保持。
- 三路窗口宽度本来就按 380/路加宽，多这一小段不挤压状态文本。

### 27.3 验证

- 删除配置后冷启动：`settings.json` 写入 `bufferMs=50`，状态栏显示「缓冲 50 ms」；恢复旧配置（60）后仍显示 60，不被默认值覆盖。
- 50 ms 档真机长稳：12.7 分钟循环播放（761 个采样秒），A/B 欠载 0.0 ms，最大水位 58.1 / 50 ms；日志见 `D:\Temp\DuoCast-v0.1.15-release\soak-50ms.err`。
- Release 构建 0 警告 / 0 错误，Core 138 测试通过（默认值断言改为 50）。

## 28. 0.1.17：采集端「在跑但全是零」的静音提示

### 28.1 问题

mac 0.2 的 `AppModel.updatePermissionHint()` 会统计「系统声音模式已运行多久、有没有收到过非零采样」，3 秒还全是数字静音就弹出提示。Windows 侧原本完全没有这条检测：采集管线能建立、通道卡片一路绿灯，但数据全是 0 dBFS 静音，任何一层都不报错。用户看到的就是「软件说在分发，耳机里没声音」，且没有任何线索可查——录音权限被系统关掉、播放器切了独占模式、默认端点选错，三种成因表现完全一样。

### 28.2 实现

- `SilenceDetector`（Core，纯函数）：`HasSignal(buffer, count)`，阈值 1e-6（≈ -120 dBFS），只看绝对值，与 mac 的 `detectAudio` 同一口径。抽出纯函数是为了能单测，不用真的接一台不说话的设备。
- `AudioEngine.SourceHasAudio`：每次 `StartOutputs` 重置为 false，采集回调里查到一次真实信号后永久置 true（判定一次，不逐块扫）。
- 主窗口新增 `HintBar` / `HintText` 提示条（默认折叠，插在输入源与通道卡之间，不挤占卡片宽度）。`OnTick` 里按 mac 的同一套规则计时：
  - 3 秒内没有信号 → 不动；
  - 3 秒仍全零 → 按当前模式给出可操作的成因与出路；
  - 采到信号或停止分发（`ResetRuntimeState`）→ 立即收起；
  - 本地文件模式不提示（播不响是文件或通路本身的问题，页面已有「播放结束。」）。
- 文案分三支：系统回环（确认真的在播放、播放器没静音/独占）、选定 App（点出是哪几个 App 没音频活动，或用「全部 App」）、采集设备（设备音量是否为 0、隐私设置里是否允许桌面应用访问麦克风）。
- 提示出现时同步写一条 `[warn] 静音提示：…` 到日志，事后可查。

### 28.3 验证

- 单元测试：`SilenceDetectorTests` 7 项（全零、空缓冲、低于阈值、负半轴、越界计数、计数大于缓冲、满幅），Core 145 项全通过。
- 真机（系统声音模式，未播放任何声音）：`21:17:17.739` 启动，`21:17:20.796` 日志出现「静音提示：已运行 3 秒…」，UI Automation 读到 `HintText` 内容一致，延迟 3.06 s。
- 真机（同一进程内开始播放 440 Hz）：5 秒后 `HintText` 从 UIA 树中消失（提示条已折叠），通道 B 峰值正常，说明标志位按预期永久置位、不会反复弹条。
- Release 构建 0 警告 / 0 错误。

## 29. 0.1.18：修掉「源码包无法干净还原」

### 29.1 问题

`packages.lock.json` 由 publish 时的 `-p:RuntimeIdentifier=win-x64` 生成，因此只记下 `win-x64` 一个目标。新 clone 的机器执行发布门第 1 条 `dotnet restore DuoCast.sln --locked-mode` 必然报 `NU1004`：项目 RID 为空，锁定文件里却是 `win-x64`。本机一直没暴露，是因为 `obj/project.assets.json` 早就存在，`Build-Portable.ps1` 的 restore 失败后仍能拿旧资产继续 test / publish。

这不是「文档写得不准」，是源码包在干净环境里**根本装不起来**——对外发布源码却不可构建，比缺功能更严重。

### 29.2 修法

- `Directory.Build.props` 增加 `<RuntimeIdentifiers>win-x64</RuntimeIdentifiers>`。放在公共属性而不是单个 csproj，是为了让 Core 与 Tests 也按同一组 RID 评估；只在应用工程声明时，RID 会沿项目引用传下去，子工程锁文件仍按「无 RID」校验，照样 NU1004。
- 三个 `packages.lock.json` 用 `--force-evaluate` 重新生成，应用与 Core 的锁文件同时含「无 RID」和「win-x64」两个目标。
- 验证方式改为「删掉全部 bin/obj 再还原」，不再依赖缓存：
  - 本地：清空 `src/**/obj`、`tests/**/obj` 后 `restore --locked-mode` 通过；`build -warnaserror` 0 警告；Core 145/145。
  - **远端**：从 GitHub 下载 `main.zip` 解到空目录，只留 `duocast/`，执行同样三连（restore / build / test）全部通过——这才证明仓库里的源码树是完整的。

## 30. 0.1.19：命令行输出自检阶段 1 对齐 mac（0.6 s）+ 发布包补入 GPL-3.0 许可证

### 30.1 差异

mac 的输出自检有两个入口，时长并不相同：

- 界面自检按钮（`AppModel.swift:1098`）→ `OutputProbe.measure(seconds: 0.8)`；
- 命令行（`OutputProbe.swift`）→ 阶段 1 逐个 **0.6 s**、阶段 2 全部同时 1.2 s。

Windows 之前界面和命令行都用 0.8 s。界面本来就与 mac 的界面一致（0.8 s），只有命令行的阶段 1 比 mac 长 0.2 s。

### 30.2 改动

- `Cli/Probe.cs`：`Run()` 阶段 1 改为 0.6 s，提示文案同步改为「逐个单独打开 0.6 s」；`MeasureSelected` 的 0.8 s 默认值不动（界面按钮继续用它，与 mac 界面一致）。
- 许可证：仓库 2026-12-14 合入 GPL-3.0（PR #1），此前的 v0.1.18 便携包与源码包都不含许可证文本。`packaging/Build-Portable.ps1` 在 publish 后把仓库根 `LICENSE` 复制为 `publish/LICENSE.txt` 再打包；源码包根目录同样带上 `LICENSE`。
- 版本号 0.1.19。

### 30.3 验证

- 真机 `--probe-outputs`（v0.1.19 构建）：端点 3 个；「阶段 1：逐个单独打开 0.6 s」→ 9600 / 9600 / 10560 帧；「阶段 2：全部端点同时打开 1.2 s」→ 21120 / 21120 / 20160 帧；结论「单独 3/3、同时 3/3」，全程 6.29 s。
- `restore --locked-mode` 通过；`build -warnaserror` 0 警告 0 错误；Core 145/145。
- 便携包内含 `LICENSE.txt`，源码包根目录含 `LICENSE`（与仓库根文件字节一致，35150 字节）。

## 31. 0.1.20：官方构建 7 天试用与激活码（按真实 Meteor Store 协议重写客户端授权层）

### 31.1 背景：PR #2 合入的客户端协议与真实服务端不匹配

2026-12-17 合入的 PR #2（`a84c478a`）加了 7 天试用、激活码、解绑 UI，但复核 Meteor Store 服务端源码并实测线上 API 后发现客户端实现与真实契约完全不兼容：

- `deviceId` 用 `Guid.NewGuid().ToString("N")`（32 位），真实契约要求 64 位小写 hex，且应为稳定设备指纹（否则删掉 `license.json` 就能无限重置试用）；
- 把响应里的 `lease` 当成 JSON 对象解析，真实响应里 `lease` 是 `MSL1.<base64url(payload)>.<base64url(Ed25519 签名)>` 字符串；
- 没有验签、没有内置生产公钥、没有 7 天租约上限 / 时钟容差 / 时钟回拨保护；
- `IsPaid` 不认 `monthly` / `annual` / `lifetime`；
- 过期后额外给 7 天离线宽限，离线首装还能本地给 7 天试用——真实语义是「租约本身即离线有效期，首次试用与激活都必须联网」；
- 没有定时续验，也不会在租约到期时自动停止分发。

用 WorkBuddy 客户端的请求格式打线上 `POST /api/software-licenses/trial`，全部返回 `400 {"error":"请求参数无效","code":"invalid_request"}`。

### 31.2 真实契约（Meteor Store `software-licenses`）

- 端点：`POST https://www.imagentx.top/api/software-licenses/{trial,activate,refresh,deactivate}`，body 带 `productId: "duocast"`。
  - `trial`：`{ productId, deviceId, deviceName }`
  - `activate`：`{ productId, deviceId, deviceName, code }`
  - `refresh` / `deactivate`：`{ productId, deviceId, deviceToken }`
- 响应：`{ "lease": "MSL1.<base64url(JSON UTF-8)>.<base64url(Ed25519 签名)>", "deviceToken": "..." }`；`deactivate` 返回 `{ "success": true }`。
- 租约载荷：`version: 1`、`productId: "duocast"`、`deviceId`、`licenseId`、`kind: trial|monthly|annual|lifetime`、`issuedAt` / `expiresAt` / `entitlementExpiresAt`（Unix 秒）。
- 生产公钥（Ed25519，32 字节 Base64）：`0oTFwKPqO6tnzKLB0mRnayEzlCZFN2POgvKY1MTB918=`；SHA-256 指纹 `feea02bdbb70c8aad874eb326b3ba601f825a3ceaf039254aaa1091288ca424e`（与 XNook / XIsland 文档一致，并与本机 XNook 构建内嵌公钥核对过）。
- 验签规则（对齐 XNook Windows/Rust 客户端）：签名原文是 ASCII `MSL1.` + 原始 payload 段；`version=1`、`productId=duocast`、`deviceId` 一致、`licenseId ≤ 200`、`issuedAt>0`、`expiresAt>issuedAt`、租约时长 ≤ 7 天；`lifetime` 无 `entitlementExpiresAt`，`trial/monthly/annual` 必须有且 `expiresAt ≤ entitlementExpiresAt`，`trial` 的 `entitlementExpiresAt - issuedAt ≤ 7 天`。
- 时钟：接受租约要求 `|本机时间 - issuedAt| ≤ 300 秒`（偏差过大提示校准系统时间）；有效时间取 `max(本机时间, lastSeen, anchor + Stopwatch)`，时钟回拨不会让过期租约复活。
- 设备指纹：`SHA-256(MachineGuid.ToLowerInvariant())`（小写 hex）；取不到 MachineGuid 时用 `%AppData%\DuoCast\device-id` 持久化随机 GUID 再哈希。
- 状态机：`Unconfigured`（未配置授权，放行）/ `NeedsConnection` / `Trial` / `Paid` / `Expired` / `Invalid`；仅 `Unconfigured / Trial / Paid` 放行。
- 解除绑定成功：清空本机 `lease` 与 `deviceToken` 并持久化 `serverBlocked`，防止解绑后自动重新领试用；服务端明确拒绝（401/403/404/410，如 `device_revoked` / `invalid_code` / `device_limit`）同样持久化 `serverBlocked`；网络错误或 5xx 不清租约、也不延长。
- 首次试用与激活必须联网；签名租约本身就是离线有效期（试用 7 天，无额外离线宽限）。写盘失败会阻止放行并提示，不会默默丢状态。

### 31.3 改动

- `src/DuoCast.Core/DuoCast.Core.csproj`：新增依赖 `BouncyCastle.Cryptography 2.6.2`（Ed25519 验签），三份 `packages.lock.json` 同步更新，`restore --locked-mode` 通过。
- `src/DuoCast.Core/Licensing/`：
  - `SoftwareLicense.cs` 重写：租约模型、`LicenseRecord`、`VerifyLease`、`DescribeError`、公钥 / base URL 解析（`DUOCAST_LICENSE_API_BASE` / `DUOCAST_LICENSE_API_BASE_URL`，`DUOCAST_LICENSE_PUBLIC_KEY` 可覆盖公钥，空值 / `none` / `off` 视为未配置）。
  - `SoftwareLicenseClient.cs` 重写：`trial / activate / refresh / deactivate` 四个调用，仅 HTTPS、禁重定向、响应上限 64 KiB、15 秒超时，把 HTTP 错误码与 `code` 映射成中文提示。
  - `DeviceIdentity.cs` 新增：MachineGuid → SHA-256 设备指纹，失败回退持久化随机 GUID。
  - `LicenseSession.cs` 新增：状态机、串行化操作、时钟容差与回拨保护、续验 / 激活 / 解绑流程、状态文案。
- `src/duocast/`：
  - `LicenseStore.cs` 重写为 `FileLicenseStore`（`%AppData%\DuoCast\license.json`，写入走临时文件 + 原子替换；读 / 写失败都返回错误而不是吞掉）。
  - `LicenseWindow.xaml(.cs)` 重写为暗色样式（480×420）：状态文案、激活码输入框、「激活本机」「解绑本机」（先弹系统确认框）「关闭」。
  - `MainWindow.xaml.cs`：接入 `LicenseSession`；启动时后台核验授权不阻塞首帧；30 秒定时器重算有效期（从放行变不可用时停止分发并自动打开激活窗）；每 6 小时（非放行态 5 分钟）联网续验；「开始分发」与命令行 `--play / --system` 都经过同一道授权门。
- 版本号 `0.1.20`。

### 31.4 验证

- 单元测试：`SoftwareLicenseTests` 18 项（含一条真实生产租约 fixture 的 Ed25519 验签、篡改 / 错公钥 / 字段越界拒绝、离线租约到期即锁、refresh 网络错误保留租约且不延期、时钟回拨不复活、403 `device_revoked` 持久化跨重启、激活 / 解绑、时钟偏差 >300 s 拒绝、存储读写失败、请求体 / 路径 / 响应解析 / 错误映射 / 重定向拒绝等）；Core 合计 **162/162 通过**，`dotnet build -c Release -warnaserror` 0 警告 0 错误，`restore --locked-mode` 通过。
- 真机验收（Release 构建，生产 API + 真实设备指纹）：
  - 首次启动（无 `license.json`）：日志「授权启动核验：已开始 7 天免费试用。」；`license.json` 写入 `MSL1.` 租约（436 字符）+ 43 字符 `deviceToken`；状态栏「免费试用中 · 剩余 7 天（至 2027-01-03）。输入激活码可长期使用（最多 3 台设备）。」
  - 重启：走 `refresh` 成功，日志「授权已刷新。」，不阻塞窗口首帧。
  - 激活窗输入无效码 `INVALID-CODE-123456`：约 2.5 秒后显示服务端映射的「激活码无效或不适用于 DuoCast，请核对后重试。」（真实 403 `invalid_code`）。
  - 界面点「解绑本机」→ 系统确认框 → 状态文案「本机已解绑，名额已释放。设置与数据都保留，重新激活即可恢复。」；`license.json` 清空租约与令牌并置 `serverBlocked=true`；主窗口状态栏同步为「本机授权已解绑，输入激活码重新绑定。」
  - 锁定态点「开始分发」：引擎保持「引擎待机」，激活窗自动重新打开。
  - 锁定态命令行 `--play 测试音-60秒.wav --close-window 5`：被授权门拦下，激活窗自动打开，日志无任何播放 / 输出启动记录。
  - 删除 `license.json` 后重启：重新 `trial` 成功（服务端对同一 `deviceId` 返回原试用到期日，不重置 7 天），状态栏恢复「免费试用中 · 剩余 7 天」。
  - 试用有效时 `--play 测试音-60秒.wav`：日志「已启动：本地文件：测试音-60秒.wav · 48000 Hz」「输出 A / 输出 B」，界面「引擎运行中 · 48000 Hz」「正在分发：本地文件：测试音-60秒.wav → 2 路输出。」
- 协议探针（同一设备指纹直接打线上 API）：`refresh` 200；无效激活码 403 `invalid_code`；`deactivate` 200 `{"success":true}`；解绑后 `refresh` 403 `device_revoked`；解绑后 `trial` 200 并返回同一试用到期日。
- 未覆盖：没有真实付费激活码，付费激活 / 3 台上限 / 被网站撤销后的提示只在单测与协议探针层覆盖（`device_limit` / `device_revoked` 等错误映射有单测，`device_revoked` 有真实探针）。

---

## 32. 0.1.21：补齐「显示器休眠」停止分发（对齐 mac `screensDidSleepNotification`）

### 32.1 发现的缺口

- mac `AppModel.observeSystemEvents()` 监听三类系统事件，都走 `stopForSystem(reason)`：`NSWorkspace.willSleepNotification`（系统即将休眠）、`NSWorkspace.screensDidSleepNotification`（显示器已休眠）、`com.apple.screenIsLocked`（屏幕已锁定）；`stopOnLock` 为开且正在分发时停止，状态栏写「<原因>，分发已停止。」，唤醒后不自动恢复。
- Windows v0.1.20 的 `PowerWatcher` 只挂了 `SystemEvents.PowerModeChanged`（挂起）与 `SessionSwitch`（锁屏 / 断开会话），缺「显示器关闭 / 休眠」——关掉显示器（不锁屏）时 Windows 会继续分发。
- 另外旧文案把三种原因混成「检测到锁屏 / 休眠，已停止分发。唤醒后不会自动恢复。」，与 mac 的分原因文案不一致。

### 32.2 改动

- `src/DuoCast.Core/Platform/PowerSettingParser.cs`（新增，Core 纯逻辑）：解析 `POWERBROADCAST_SETTING { GUID(16); DWORD DataLength(4); BYTE Data[] }`；`IsDisplaySleep` 仅在 GUID = `GUID_CONSOLE_DISPLAY_STATE`（`6fe69556-704a-47a0-8f24-c28d936fda47`）、`DataLength ≥ 4`、状态值 = 0（关闭）时为真；1（点亮）/ 2（变暗）不算休眠，与 mac 只在 `screensDidSleepNotification` 停分发一致。
- `src/duocast/Platform/PowerWatcher.cs`：新增 `SystemStopReason { Suspend, DisplaySleep, SessionLock }`；`AttachWindow(hwnd)` 在主窗口 `OnSourceInitialized` 后调用 `RegisterPowerSettingNotification(hwnd, GUID_CONSOLE_DISPLAY_STATE)` 并挂 `HwndSource` 钩子，收到 `WM_POWERBROADCAST` / `PBT_POWERSETTINGCHANGE` 后交给 `PowerSettingParser` 判定，Dispose 时 `RemoveHook` + `UnregisterPowerSettingNotification`。
- `src/duocast/MainWindow.xaml.cs`：`OnSessionBlocked(reason)` 按 mac 文案写状态栏——「系统即将休眠，分发已停止。」「显示器已休眠，分发已停止。」「屏幕已锁定，分发已停止。」；日志写 `system event: <原因> (stopOnLock=…, running=…)` 与 `auto stop: <原因>`；新增 `_systemStopInProgress` 防并发重复 Stop；启动日志写「显示器休眠监听 → 已注册 / 未注册」。
- `src/duocast/SettingsWindow.xaml`：说明文案补全为「系统休眠、显示器关闭或锁屏时停止分发。停止后唤醒不会自动恢复…」。
- 版本号 `0.1.21`。

### 32.3 验证

- 单元测试：新增 `PowerSettingParserTests` 7 项（关闭 / 点亮 / 变暗 / 别的 GUID / DataLength < 4 / 截断与空负载），Core 合计 **169/169 通过**；`dotnet build -c Release -warnaserror` 0 警告 0 错误。
- 真机验收（Release 构建，`%AppData%\DuoCast\license.json` 为有效试用，`--play 测试音-60秒.wav` 启动 2 路输出；用 `D:\Temp\DuoCast-v0.1.21-release\inject-tool` 向主窗口发合成 `WM_POWERBROADCAST(PBT_POWERSETTINGCHANGE, GUID_CONSOLE_DISPLAY_STATE, state)`，结构体放发送方内存由系统跨进程复制）：
  - 启动日志「显示器休眠监听 → 已注册」；
  - state = 0（关闭）：日志「system event: 显示器已休眠 (stopOnLock=True, running=True)」「已停止分发。」「auto stop: 显示器已休眠」；UIA「引擎待机」「开始分发」「显示器已休眠，分发已停止。」；
  - 点「开始分发」恢复运行后，注入 state = 2（变暗）、state = 1（点亮）、别的电源 GUID + state 0：均不停止，UIA 仍「引擎运行中 · 48000 Hz」「正在分发：… → 2 路输出。」；
  - 已停止时再注入 state = 0：只记 `system event: 显示器已休眠 (stopOnLock=True, running=False)`，不重复停止、状态栏保持；
  - 设置页关掉「锁屏 / 休眠时自动停止」（BtnLock → 关闭）后注入 state = 0：日志 `stopOnLock=False, running=True`，分发继续；改回开启后注入 state = 0：正常停止（`settings.json` 已恢复 `stopOnLock: true`）；
  - `--quit` 正常退出（代码 0）。
- 未覆盖：没有真的让物理显示器进入休眠或真锁屏（合成的是同一条系统消息路径）；「真显示器休眠 / 真锁屏」仍列入 §5 未验证项。