# DuoCast 测试流程

> 目标：把「本机能跑」变成「换台机器、改一行代码都能回归」。
> 这份文档只写可执行的规则和当前真实状态，不写愿景。

## 1. 测试分层

| 层 | 范围 | 运行时机 | 当前状态 |
| --- | --- | --- | --- |
| L0 静态检查 | 编译、可空性、XAML、依赖漏洞 | 每次提交 | `dotnet build -warnaserror` 0 警告；`dotnet list package --vulnerable` 在 CI |
| L1 单元测试 | `DuoCast.Core` 的纯逻辑：设置迁移、DSP、环形缓冲、EQ、重连/空闲策略 | 每次提交 | 130 个 xUnit 测试，约 0.1 s，Core 行覆盖 99.3% |
| L2 组件 / CLI | 用 `--play` 播测试音，走真实引擎与真实端点，解析 `metrics` | 每轮开发、发版前 | 本机脚本，依赖声卡，不进 PR 门禁 |
| L3 硬件集成 | 插拔、默认设备切换、锁屏、睡眠唤醒、中转端点崩溃恢复 | 每个 RC、受影响改动 | 手工脚本 + 设备矩阵 |
| L4 长跑 | 8 小时循环播放，CPU / 内存 / 欠载 / 漂移 | 每个 RC | `tests/test-soak.ps1`，两轮 9 分 15 秒 |
| L5 发布门 | 构建、测试、打包、校验、干净机冒烟、SHA | 每次发版 | 见第 5 节 |

原则：

- 能在 L1 测的逻辑，不要留到 L3 手点。
- 每个线上缺陷先补一个会失败的 L1/L2 用例，再修。
- 需要声卡、需要等 5 分钟的用例，标成集成测试，不阻塞 PR。
- 测试必须可重复：不依赖用户当前设置、不依赖某个进程刚好在播。

## 2. 开源项目怎么做的

调研了四个邻近项目，只记能直接借用的部分。

| 项目 | 实际做法 | 对 DuoCast 的启发 |
| --- | --- | --- |
| [NAudio](https://github.com/naudio/NAudio) | 测试分 `NAudio.Core.Tests` / `NAudio.Windows.Tests` / ALSA 硬件测试；NUnit 标 `[Category("UnitTest")]`，CI 用 `--filter "TestCategory!=IntegrationTest"` 排除硬件用例；另有 benchmarks、MF 压力测试、打包时的 package validation | 单元测试和硬件测试必须能一条命令分开；CI 只跑确定性的那一半 |
| [PortAudio](https://github.com/PortAudio/portaudio) | `qa/loopback` 是自听回环测试：输出接输入，程序自己检测爆音、相位、电平，不需要人听；可脚本化、可进 nightly；失败时保存坏 WAV；`-m` 只跑 DSP 数学 | DuoCast 也可以做「播放已知测试音 → 回环采集 → 断言无欠载/无爆音」的无人值守 QA，而不是只看 metrics |
| [AudioKit](https://github.com/AudioKit/AudioKit) | XCTest，`xcodebuild -scheme AudioKit -destination "platform=iOS Simulator..." test`；按节点/效果分目录，旁通、格式转换、MIDI 都有独立用例 | macOS 侧至少要有 `swift test` 的 CI；效果器测试要覆盖 bypass 与极端增益 |
| [EarTrumpet](https://github.com/File-New-Project/EarTrumpet) | CI 只做多通道打包（AppInstaller / Store / Chocolatey），没有单元测试 | 只靠手工点 UI 的项目，回归成本会越来越高；DuoCast 不应退化成这样 |
| [BlackHole](https://github.com/ExistentialAudio/BlackHole) | 仓库里只有 `BlackHoleTests/main.c` 这种手工测试程序，没有自动化测试工作流 | 驱动/音频底层可以手工验收，但业务逻辑仍应单测 |

结论：DuoCast 的 L1 已经不比同类项目差；差距在 **L2 的无人值守回环** 和 **CI 只跑确定性用例** 这两件事。

## 3. 当前测试资产

### 3.1 单元测试

位置：`tests/DuoCast.Core.Tests/`

| 文件 | 用例数 | 覆盖内容 |
| --- | ---: | --- |
| `AppSettingsTests.cs` | 53 | schema 迁移、旧 A/B 字段折叠、通道增减、缓冲档位边界、设备参数限幅、EQ 档案去重/截断/上限、热键默认值、空设备项与空通道项清理 |
| `ReliabilityTests.cs` | 12 | 水位 PI 控制器（限幅、积分抗饱和、NaN/Inf、时间步钳制）、重连退避策略 |
| `StereoRingTests.cs` | 15 | 容量取整、跨容量回绕、末帧保持、欠载补零、分数插值、SPSC 并发 |
| `TenBandEqualizerTests.cs` | 18 | 10 段中心频率、增益限幅、旁通、极端增益不产生 NaN、低采样率奈奎斯特处理 |
| `SampleConverterTests.cs` | 7 | float32 / PCM24 / PCM16 / PCM8、单声道复制、未知位宽静音、目标缓冲校验 |
| `IdleStopTrackerTests.cs` | 8 | 空闲自动停止：未启用、刚好到点、来声音重置、阈值、时钟回拨、停止后重新计时 |
| `DeviceEqResolverTests.cs` | 8 | 设备 EQ 档案优先级：档案命中、档案丢失回退、大小写、短曲线补齐、越界限幅 |
| `StartupCommandLineTests.cs` | 4 | 开机自启命令行：路径加引号、空格路径、Trim、空路径/双引号拒绝 |

运行：

```powershell
dotnet test DuoCast.sln -c Release
```

覆盖率（Core，2026-12-05）：

```text
line-rate    0.9931  (434 / 437)
branch-rate  0.9654  (223 / 231)
```

剩余 3 行是 `TenBandEqualizer.Band.Clamp` 的防御分支（`NaN / >4 / <-4`），公开 API 的增益已被限幅，正常路径到不了；保留为防御代码，不为了覆盖率造脏数据。

这轮新增用例抓到两个真实缺陷：

- Windows `StereoRing` 把「最后一帧」当成欠载补零（`i0 > lastValid - 1`），会丢一帧。已改为 `i0 > lastValid`，并在 `i0 == lastValid` 时保持当前帧；回归用例 `LastFrameHoldsCurrentSampleInsteadOfUnderrun`。macOS 的 C 环形缓冲此前已修过同一问题，两端现在行为一致。
- 手改过的设置可能出现 `"channels": [null]`，`Normalize` 直接解引用会崩。现在空通道项补成默认通道；回归用例 `NullChannelEntryIsReplacedWithDefault` 与 `NullCollectionsInJsonAreRebuilt`。

0.1.9 对齐 macOS 0.2 的自动重连，测试侧变化：

- `ReconnectPolicy` 用例改为验证 5 次上限和完整退避表 1/2/5/10/30 秒；默认值断言改为 5。
- 新增的 `AudioEngine.RequestChannelRecovery` 是设备/线程相关代码，Core 单测不直接覆盖；用双路 440 Hz 冒烟确认正常分发路径没有回归，无数据流触发路径需在有蓝牙耳机的机器上做实机验收。
- 0.1.9 发布包冒烟：11 条 metrics，A/B 欠载均为 0，日志无异常。

0.1.10 补齐 50 ms 缓冲档与采集格式，测试侧变化：

- `AppSettingsTests` 增加 50 ms 档位、36/45/46/55/56 等边界，共 130 个测试。
- 50 ms 双路 440 Hz 实测 30 秒：26 条 metrics，目标全部 `50`，A/B 最大欠载均为 0，缓冲水位 45–55 ms。
- 采集格式读取是 WASAPI COM + UI 菜单代码，Core 单测不覆盖；用构建、启动和菜单检查确认不会因某个端点被独占而崩溃。
- 仍未做 45 分钟长稳和真实蓝牙挂起恢复，保留为硬件矩阵项。

### 3.2 CLI 冒烟 / 集成

`DuoCast.exe` 支持：

```text
--play <wav> --channels <1..3> --close-window <秒>
--system
--tap-apps <pid...>
--autostart
```

`--autostart` 是开机自启入口：创建托盘、不弹控制面板、不自动开始分发。

2026-12-04 音频回归：2 路、440 Hz / 20 s 测试音、30 s 运行，24 条 metrics，A/B 欠载均为 0，结束后默认设备已恢复。

2026-12-05 自启回归：高级设置里开启后 HKCU Run 值为 `"<exe>" --autostart`，
关闭后值被删除；`--autostart` 启动时 `MainWindowHandle=0`，`--quit` 后进程退出。
真实注销/重启登录未测，需要用户在场。

`DUOCAST_DEBUG=1` 时每秒向 stderr 打一行：

```text
metrics peak A 0.1950 B 0.1300 | underrun A 0.0 B 0.0 ms | drift A +297.4ppm B +222.0ppm | buffered A 60.7 B 54.3 / 60 ms | mute off
```

### 3.3 硬件脚本

`tests/` 下已有：

| 脚本 | 用途 |
| --- | --- |
| `test-regress3.ps1` | 三路 30 秒：欠载、水位、峰值 |
| `test-cpu.ps1` | 1/2/3 路 CPU 与内存（预热 10 s，取 20 s 增量） |
| `test-single.ps1` | 单路三轮，冷启动水位收敛与漂移 |
| `test-channel-add.ps1` | 2 路压到 3 路，新槽位自动补设备 |
| `test-mute-order.ps1` | 先启动后播放时的静音自检 |
| `test-soak.ps1` | 长跑，逐秒采样欠载/水位/漂移 |
| `test-takeover.py` | 挂起旧实例，验证新实例接管 |

这些脚本路径写死在本机，换机器要改路径；属于 L2/L3，不进 CI。

### 3.4 macOS

`duocast-mac/Tests/DuoCastTests/`：环形缓冲 5 项、十段 EQ 4 项，在 Linux + Swift 5.10 子集工程 9/9 通过。
工作流在 `duocast-mac/ci/macos-ci.yml`，因当前 GitHub token 缺 `workflow` scope 还没启用。

## 4. 设备矩阵

每轮 RC 至少覆盖前四类；虚拟声卡和 HDMI 可以按改动范围抽测。

| 端点 | 重点 |
| --- | --- |
| 主板 Realtek 扬声器 | 共享模式混音格式、默认设备切换、锁屏 |
| USB DAC / 小尾巴 | 拔插、采样率切换、独占被占用 |
| 蓝牙耳机 | 连接延迟、A2DP 重连、断连后恢复 |
| HDMI / 显示器音频 | 休眠唤醒后端点消失、EDID 变化 |
| VB-Cable 等虚拟声卡 | 中转端点、回环、无物理静音 |

场景编号：

| 编号 | 场景 | 通过标准 |
| --- | --- | --- |
| INT-01 | 冷启动 → 2 路 → 播 60 s 测试音 | 两路 peak > 0，underrun 0，退出后默认设备恢复 |
| INT-02 | 运行中拔掉 B → 插回 | A 不断播；B 自动重连或给出可操作提示 |
| INT-03 | 运行中切系统默认输出 | 采集跟随；不出现回路/静音 |
| INT-04 | 中转端点模式下强杀进程 → 重启 | 默认设备被搬回，不永久停在中转端点 |
| INT-05 | 锁屏 / 解锁 | 不崩溃；`StopOnLock` 行为符合设置 |
| INT-06 | 睡眠 / 唤醒 | 端点重建；不静音残留；可重新开始 |
| INT-07 | 2 路 8 小时循环 | 无欠载累积、内存无持续增长、CPU 稳定 |
| INT-08 | 损坏 / 截断 settings.json | 能启动，坏值退回默认，不覆盖坏文件前先备份 |
| INT-09 | 运行中 2 → 3 → 2 路 | 其他路不断播；被增删那一路只有极短间隙 |
| INT-10 | 空闲 5 分钟无音频 | 自动停止，状态栏说明原因；有声音时不误停 |

INT-10 的计时逻辑已抽成 `IdleStopTracker`，L1 用注入时间覆盖；真机只需每轮抽一次 5 分钟。

## 5. 发布门

发版前逐条打勾：

1. `dotnet restore DuoCast.sln --locked-mode`
2. `dotnet build DuoCast.sln -c Release -warnaserror`：0 警告 0 错误
3. `dotnet test DuoCast.sln -c Release --no-build`：全绿；Core 行覆盖不低于 95%
4. `pwsh packaging/Build-Portable.ps1 -Version <ver> -Runtime win-x64 -OutputRoot <dir>`
5. `pwsh packaging/Verify-Portable.ps1 -Zip <zip>`：退出码 0
6. 干净 Windows VM 冒烟：启动 → 2 路 → 60 s 测试音 → 停止 → 退出；确认无残留进程、默认设备恢复
7. 资产 SHA256 与本机、GitHub digest 三方一致
8. README 下载表、Release 说明、已知限制同步
9. macOS：Mac 上 `swift build && swift test` 通过后才打 mac tag

## 6. CI 现状与计划

仓库里已有 `.github/workflows/ci.yml`：

- `windows-latest`
- restore（locked mode）→ build（warnaserror）→ test → publish → 依赖漏洞扫描
- 上传 trx 与 publish 产物

`release.yml`：tag 触发，构建便携包、校验、创建 Release。

当前阻塞：token 只有 `repo/read:org/gist`，无法写入 `.github/workflows/*`（GitHub 返回 404）。启用步骤：

```powershell
gh auth refresh -s workflow
```

然后把本地 `.github/workflows/ci.yml`、`release.yml` 提交到仓库；macOS 工作流从 `duocast-mac/ci/macos-ci.yml` 复制到 `.github/workflows/macos-ci.yml`。

建议后续加：

- `dotnet test --filter "TestCategory!=IntegrationTest"`：把需要声卡的用例隔离。
- 覆盖率门槛：`coverlet` 已有，CI 解析 cobertura，Core 低于 95% 失败。
- macOS job：`macos-14` + `swift build` + `swift test`。
- 硬件 nightly：自托管 Windows runner 接真实声卡，跑 INT-01/02/05/06。

## 7. 缺陷与回归规则

- P0：崩溃、无声、默认设备回不来、设置被清空。立即修，补 L1/L2 用例。
- P1：某类端点不可用、重连失败、明显爆音/欠载。当前版本修，补用例。
- P2：UI 状态不一致、提示错误、边缘参数。排入下一版。
- P3：文案、布局微调。

每个修复提交必须包含：

1. 能复现的测试（没有就写清为什么只能手工）。
2. 修复代码。
3. 测试结果（命令 + 通过数）。

flaky 用例不静默重跑：第一次失败就记录，连续两次失败移出 PR 门禁并开 issue。

## 8. 待办

- 把引擎状态机、设备切换、空闲停止的调用顺序继续往 Core 收，减少只能靠 UI 手点的逻辑。
- 做 PortAudio 式回环 QA：测试音 → 回环采集 → 爆音/相位/欠载断言 → 失败保存 WAV。
- CI 增加覆盖率门槛与 macOS job。
- 补 INT-04 的自动化：强杀进程后检查默认设备恢复。
- 评估安装器、签名、自动更新后再加对应的升级/回滚用例。

