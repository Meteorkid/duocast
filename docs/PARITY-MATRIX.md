# Windows ↔ macOS 0.2 行为对照矩阵

> 基准：macOS 0.2（源码 `b3d160b`，快照 `a19c818`，2026-12-04）。2026-12-29 复核仓库 `duocast-mac` 最新代码提交仍是 `b3d160b5`（其后只有文档提交，仓库另合入 GPL-3.0 LICENSE），无更新。
> 口径：只比「用户可见行为」；平台内部实现不同不算差异。
> 状态：✅ 已对齐　➖ 平台差异（不修）　⏳ 环境未验证
> 最近更新：2026-12-29（Windows v0.1.21）

| 行为 | macOS 0.2 | Windows v0.1.21 | 状态 / 证据 |
| --- | --- | --- | --- |
| 系统声音（全部） | CoreAudio 进程 tap，可用默认输出 | WASAPI 回环；默认输出会被回路闸门跳过 | ➖ 回环会自捕获，见平台差异 1 |
| 系统声音（选定 App） | `AudioProcessTap` 按 bundle ID | `ActivateAudioInterfaceAsync` 进程回环（Build 20348+） | ✅ 真机 PowerShell 播放器 1 进程，双路 90 秒 0 欠载（峰值 0.20 / 0.13）；无会话时同样报错 |
| 采集设备 | 可选输入、记 UID、丢失回退默认 | 同（v0.1.11） | ✅ 代码路径一致；权限失败给可操作提示（v0.1.14）。出声未验证，根因见下方「未验证」 |
| 本地文件 | 支持循环、播完报「播放结束。」 | 同（v0.1.15） | ✅ 3 秒 48k/16bit 与 44.1k/24bit 均 0 欠载；`end-of-file-check.log` |
| 通道数 1–3、增删 | 停止分发 | 运行中不断流 | ➖ Windows 有意做成超集（用户要求）；真机 1→3 全接入，三路 50 ms 89 秒 0 欠载 |
| 每设备参数记忆 | volume / delay / EQ，按 UID | 同，按 endpoint ID | ✅ 真机 A：Realtek 100% ↔ Steam 30% 往返 |
| 静音 | 不持久化 | 不持久化 | ✅ 重启后回到「静音」 |
| 增益 / 延迟 | 0–120%、0–300 ms | 同 | ✅ |
| 10 段 EQ、4 组预设、总开关 | 有 | 有 | ✅ 预设数值逐项核对 |
| 缓冲档位 | 40/50/60/80/120，默认 50 | 同档位，默认 50（v0.1.16） | ✅ 45 分钟真机长稳：50 ms、双路（Realtek + Steam Streaming），45 个分钟样本 A/B 欠载均为 0.0 ms，工作集 320.9→329.5 MB；另有 12.7 分钟水位峰值 58.1 / 50 ms |
| 时钟漂移补偿 | 默认开，状态栏 ppm | 默认开，状态栏 ppm | ✅ |
| 欠载统计 | 卡片底部 | 卡片底部 | ✅ |
| 自动重连 | 1/2/5/10/30 秒 ×5、无数据流也重开 | 同（v0.1.9） | ✅ 真机注入 `0x8889000A` |
| 单路起步失败 | 其它路继续，失败路重连 | 同（v0.1.12） | ✅ |
| 设备变化状态机 | assign / attach / 取消重连 | 同（v0.1.13） | ✅ 真机矩阵 3/4 |
| 采集权限提示 | 录屏权限 hint | 麦克风隐私 / 独占提示 | ✅ v0.1.14 |
| 运行中全是静音 | 3 秒无信号 → `permissionHint` | 同（v0.1.17）：3.06 s 弹出提示条，采到信号即收起 | ✅ 真机系统模式未播放/开始播放两次读 UIA |
| 输出自检 | 界面按钮 0.8 s（`AppModel.swift:1098`）；命令行 `OutputProbe.swift` 阶段 1 逐路 0.6 s、阶段 2 同时 1.2 s | 界面按钮 0.8 s；命令行阶段 1 逐路 0.6 s（v0.1.19）、阶段 2 同时 1.2 s | ✅ v0.1.19 真机 `--probe-outputs`：3 端点，阶段 1 9600 / 9600 / 10560 帧，阶段 2 21120 / 21120 / 20160 帧，结论 3/3、3/3，用时 6.29 s |
| 全局快捷键 | ⌃⌥⇧D，窗口关掉也有效 | Ctrl+Alt+Shift+D | ✅ |
| 菜单栏 / 托盘 | 4 项 | 托盘更多（超集） | ➖ |
| 锁屏 / 休眠 / 显示器休眠停分发 | 有（`willSleep` / `screensDidSleep` / `screenIsLocked` 三类事件，文案「〈原因〉，分发已停止。」，唤醒不自动恢复） | 有（v0.1.21 补齐显示器休眠：`GUID_CONSOLE_DISPLAY_STATE` = 0；三类事件同文案） | ✅ v0.1.21 真机合成 `WM_POWERBROADCAST`：关闭 → 「显示器已休眠，分发已停止。」；变暗 / 点亮 / 别的 GUID 不停；`stopOnLock=false` 时不拦；真锁屏 / 真显示器休眠未实测 |
| 空闲自动停止 | 无 | 有（可关） | ➖ Windows 超集 |
| 设置持久化 | `settings.json` | `%AppData%\DuoCast\settings.json`（schema 5） | ✅ |
| 命令行 | `--channels/--tap-apps/--system/--play/--probe-outputs/--close-window` | 同 + `--quit` | ✅ |
| 试用与激活 | 无（mac 0.2 没有授权层） | 官方构建 v0.1.20：7 天免费试用 + 激活码（最多 3 台、可解绑本机）；Meteor Store 签发 Ed25519 签名租约（MSL1），客户端内置生产公钥验签、设备指纹 SHA-256(MachineGuid)、300 秒时钟容差 + 回拨保护、每 6 h 续验、到期/撤销停分发并自动开激活窗；首启自动领试用，解绑后不自动重领 | ➖ 平台自有（非 mac 对齐项）；真机验收见 README-WINDOWS 第 31 节 |

## 平台差异（不修）

1. **原输出静音与默认输出**：macOS 在 tap 时静音被采 App，因此可以把声音送到默认输出；Windows 的回环采集在多数声卡上会把「静音会话」一起静音，且输出到采集端点会自捕获啸叫，所以系统模式默认跳过默认输出，并在启动时提示改用「选定 App」模式。`MuteOriginal` 仅作实验开关。
2. **通道增删**：mac 停止分发；Windows 从 v0.1.6 起支持运行中增删不断流（用户明确要求，保留）。
3. **托盘/菜单栏**：Windows 托盘是 mac 菜单栏的超集。
4. **试用与激活**：macOS 0.2 没有授权层；Windows 官方构建自 v0.1.20 起接入 Meteor Store 7 天试用 + 激活码（GPL-3.0 下只约束官方构建，可自行构建去掉授权门）。

## 未验证（环境限制）

- 启动时零输出设备 → 插入后自动接管：需管理员 `Disable-PnpDevice` 或物理拔光端点；当前账号非管理员。
- 采集模式正常出声、采集模式单路失败：本机启动采集固定返回 `E_ACCESSDENIED`。2026-12-12 定位到根因是**机器级策略**：`HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone` 的 `Value = Deny`（用户级 `HKCU` 同名键是 `Allow`）。这一层优先于所有按 App 的许可，桌面应用无法自行申请，需管理员在「设置 → 隐私和安全性 → 麦克风」或组策略里放开后才能复跑；本轮未改动系统隐私设置。
- 50 ms 长稳已补齐（2026-12-12，45 分钟）：50 ms 档、2 路（Realtek + Steam Streaming）、循环播放 `tone.wav`，12:33:36 → 13:17:40 逐分钟取样 45 条，两路「欠载 0.0 ms」全程零增长，状态栏全程「正在分发」；工作集 320.9 → 329.5 MB、私有内存 236.4 → 241.7 MB，无异常增长。取样 CSV 见 `docs/soak-50ms-windows-2026-12-12.csv`。

## 复跑入口

- 构建/单测：`dotnet build DuoCast.sln -c Release -warnaserror`、`dotnet test tests\DuoCast.Core.Tests\...`
- 长稳取样：`pwsh duocast\tools\soak-windows.ps1 -Minutes 45 -Exe <DuoCast.exe> -Play <tone.wav> -SettingsBackup <settings 备份>`（窗口须保持可见；不要枚举整个桌面 UIA 树，只查窗口子树）
- 设备变化：`tests\HotplugProbe\bin\Release\net8.0-windows\HotplugProbe.exe --seconds 20`
- 文件结束：设置 `mode=2`、`loopFile=false`，播放 3 秒 WAV，主状态栏应为「播放结束。」
- 输出自检：停止状态下点「输出自检」，两路单开与同时打开都要有帧数。
- 授权：删掉 `%AppData%\DuoCast\license.json` 后启动应自动领回同一到期日的 7 天试用；激活窗输入无效码应显示服务端映射文案；点「解绑本机」后 `license.json` 应为空租约 + `serverBlocked=true`，此时点「开始分发」或 `--play` 都应被拦下并自动弹激活窗。
- 显示器休眠停分发（v0.1.21）：启动 `--play <wav>` 进入「正在分发」后，用 `D:\Temp\DuoCast-v0.1.21-release\inject-tool`（`inject-tool.exe <hwnd> 0`）发合成 `WM_POWERBROADCAST(PBT_POWERSETTINGCHANGE, GUID_CONSOLE_DISPLAY_STATE, 0)`：界面应变「引擎待机」+「显示器已休眠，分发已停止。」，日志出现 `system event: 显示器已休眠` 与 `auto stop: 显示器已休眠`；`state=2/1` 或别的 GUID 不应停止；`scripts` 可参考 `verify-display-sleep.ps1`。




