# Windows ↔ macOS 0.2 行为对照矩阵

> 基准：macOS 0.2（源码 `b3d160b`，快照 `a19c818`，2026-12-04）。2026-12-09 复核仓库 `duocast-mac` 最新提交仍是 `b3d160b5`，无更新。
> 口径：只比「用户可见行为」；平台内部实现不同不算差异。
> 状态：✅ 已对齐　➖ 平台差异（不修）　⏳ 环境未验证
> 最近更新：2026-12-09（Windows v0.1.16）

| 行为 | macOS 0.2 | Windows v0.1.15 | 状态 / 证据 |
| --- | --- | --- | --- |
| 系统声音（全部） | CoreAudio 进程 tap | WASAPI 回环 | ✅ 语义一致；原声处理见下 |
| 系统声音（选定 App） | `AudioProcessTap` 按 bundle ID | `ActivateAudioInterfaceAsync` 进程回环（Build 20348+） | ✅ 无会话时同样报错，不静默出静音 |
| 采集设备 | 可选输入、记 UID、丢失回退默认 | 同（v0.1.11） | ✅ 权限失败给可操作提示（v0.1.14） |
| 本地文件 | 支持循环、播完报「播放结束。」 | 同（v0.1.15） | ✅ 3 秒 48k/16bit 与 44.1k/24bit 均 0 欠载；`end-of-file-check.log` |
| 通道数 1–3、增删 | 停止分发 | 运行中不断流 | ➖ Windows 有意做成超集（用户要求）；真机 1→3 全接入，三路 50 ms 89 秒 0 欠载 |
| 每设备参数记忆 | volume / delay / EQ，按 UID | 同，按 endpoint ID | ✅ 真机 A：Realtek 100% ↔ Steam 30% 往返 |
| 静音 | 不持久化 | 不持久化 | ✅ 重启后回到「静音」 |
| 增益 / 延迟 | 0–120%、0–300 ms | 同 | ✅ |
| 10 段 EQ、4 组预设、总开关 | 有 | 有 | ✅ 预设数值逐项核对 |
| 缓冲档位 | 40/50/60/80/120，默认 50 | 同档位，默认 50（v0.1.16） | ✅ 12.7 分钟 50 ms 长稳零欠载 |
| 时钟漂移补偿 | 默认开，状态栏 ppm | 默认开，状态栏 ppm | ✅ |
| 欠载统计 | 卡片底部 | 卡片底部 | ✅ |
| 自动重连 | 1/2/5/10/30 秒 ×5、无数据流也重开 | 同（v0.1.9） | ✅ 真机注入 `0x8889000A` |
| 单路起步失败 | 其它路继续，失败路重连 | 同（v0.1.12） | ✅ |
| 设备变化状态机 | assign / attach / 取消重连 | 同（v0.1.13） | ✅ 真机矩阵 3/4 |
| 采集权限提示 | 录屏权限 hint | 麦克风隐私 / 独占提示 | ✅ v0.1.14 |
| 输出自检 | 逐路 0.8 s | 逐路 + 同时打开 | ✅ 真机 12480 / 13440 / 20160 帧 |
| 全局快捷键 | ⌃⌥⇧D，窗口关掉也有效 | Ctrl+Alt+Shift+D | ✅ |
| 菜单栏 / 托盘 | 4 项 | 托盘更多（超集） | ➖ |
| 锁屏停分发 | 有 | 有 | ✅ |
| 空闲自动停止 | 无 | 有（可关） | ➖ Windows 超集 |
| 设置持久化 | `settings.json` | `%AppData%\DuoCast\settings.json`（schema 5） | ✅ |
| 命令行 | `--channels/--tap-apps/--system/--play/--probe-outputs/--close-window` | 同 + `--quit` | ✅ |

## 平台差异（不修）

1. **原输出静音**：macOS 在 tap 时静音被采 App（`mutedWhenTapped`）；Windows 的回环采集在多数声卡上会把「静音会话」一起静音，因此默认保留原声，`MuteOriginal` 仅作实验开关并在状态栏常驻提示。
2. **通道增删**：mac 停止分发；Windows 从 v0.1.6 起支持运行中增删不断流（用户明确要求，保留）。
3. **托盘/菜单栏**：Windows 托盘是 mac 菜单栏的超集。

## 未验证（环境限制）

- 启动时零输出设备 → 插入后自动接管：需管理员 `Disable-PnpDevice` 或物理拔光端点；当前账号非管理员。
- 采集模式正常出声、采集模式单路失败：本机麦克风被 Windows 隐私设置拒绝（`E_ACCESSDENIED`），需用户手动打开「允许桌面应用访问麦克风」。
- 50 ms 长稳：2026-12-09 真机跑了 12.7 分钟循环播放（761 个采样秒），A/B 欠载均为 0.0 ms，最大水位 58.1 / 50 ms；45 分钟档仍未跑。日志见 `D:\Temp\DuoCast-v0.1.15-release\soak-50ms.err`。

## 复跑入口

- 构建/单测：`dotnet build DuoCast.sln -c Release -warnaserror`、`dotnet test tests\DuoCast.Core.Tests\...`
- 设备变化：`tests\HotplugProbe\bin\Release\net8.0-windows\HotplugProbe.exe --seconds 20`
- 文件结束：设置 `mode=2`、`loopFile=false`，播放 3 秒 WAV，主状态栏应为「播放结束。」
- 输出自检：停止状态下点「输出自检」，两路单开与同时打开都要有帧数。



