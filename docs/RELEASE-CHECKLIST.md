# DuoCast 发布门禁（Release Checklist）

发布前逐项打勾；**没有通过的项目必须写进发布说明**，不能默认“应该没问题”。

## 1. 代码与构建

- [ ] `dotnet restore DuoCast.sln --locked-mode` 通过
- [ ] `dotnet build DuoCast.sln -c Release` 为 0 warning / 0 error
- [ ] `dotnet test DuoCast.sln -c Release --no-build` 全部通过（当前基线 130 个）
- [ ] `dotnet list package --vulnerable --include-transitive` 无已知漏洞
- [ ] `packaging/Build-Portable.ps1` 成功产出 zip / SHA / manifest
- [ ] `packaging/Verify-Portable.ps1` 校验通过

## 2. 冒烟（每版必跑）

- [ ] 冷启动窗口在 2 秒内出现，首帧日志正常
- [ ] `DuoCast.exe --quit` 返回 0；有实例时能优雅退出
- [ ] 两路系统回环：默认输出在 A，B 为另一端点，电平/状态正常
- [ ] 默认输出切换一次，A/B 跟随；全部输出等于新默认时停止并提示
- [ ] 三路窗口在当前工作区内完整可见，关键按钮可点
- [ ] B 静音后改通道数、重启，静音状态仍正确
- [ ] 关闭应用后默认输出恢复为启动时设备（不是首通道/虚拟设备）
- [ ] 高级设置开启/关闭「开机时启动」：HKCU Run 值与 `settings.json` 同步增删
- [ ] `DuoCast.exe --autostart` 只进托盘，不自动开始分发；`--quit` 能退出
- [ ] 高级设置切到 50 ms，双路 `--play` 30 秒 metrics 目标为 `50`，A/B 欠载为 0
- [ ] 「采集设备」菜单项显示 `Hz · ch` 格式；某个设备被独占时不崩、只是省略格式

## 3. 故障与恢复

- [ ] 起播空 WAV：提示“0 帧”，不忙等、不崩溃
- [ ] 满幅 0 dBFS + 120% 音量：不误触发啸叫停机
- [ ] 输出端点失效/被占用：状态进入 degraded/reconnecting，5 次退避（1/2/5/10/30 秒）内恢复或明确 faulted
- [ ] 无数据流：流仍在跑但渲染帧数 1.5 秒不增长时，该路自动停掉重开；其它通道不中断
- [ ] 停止分发：所有 pending 重连被取消，不出现“停止后又自己启动”
- [ ] 损坏 settings.json：生成 `.corrupt-*` 备份，启动回退默认并提示

## 4. 长稳

- [ ] 45 分钟 60ms 水位：0 欠载（或记录每次欠载的时间、通道、毫秒）
- [ ] 8 小时：进程存活、无崩溃、无错误日志、内存/句柄无单调泄漏
- [ ] 长稳报告记录 CPU、私有内存、句柄、线程、欠载、漂移

## 5. 发布材料

- [ ] zip 与 manifest 的 SHA256 一致
- [ ] exe 文件版本与 manifest 一致
- [ ] 签名有效（`signtool verify /pa /v`）；未签名包不得标“正式版”
- [ ] 发布说明列出：版本、变更、已知限制、回滚方式
- [ ] 需要真实硬件验证的项目明确标注“未覆盖”


