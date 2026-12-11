import io

path = r"C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\DuoCast-Windows-Dev-2026-11-05\duocast\MainWindow.xaml.cs"
src = io.open(path, encoding="utf-8").read()

start_marker = "    private void ToggleDistribution()"
end_marker = "    private int[] ResolveTapPids()"

i = src.index(start_marker)
j = src.index(end_marker)

new_block = '''    private bool _starting;

    /// <summary>
    /// 开始 / 停止分发。
    ///
    /// **设备的初始化与释放都不能跑在 UI 线程上**，这是「双击打开只有黑屏、点不动」的根因：
    /// `WasapiOut.Init()` 在端点被别的程序占用、蓝牙链路正在重连、或驱动卡住时会阻塞
    /// 几秒到几十秒。同步跑在 UI 线程时，窗口标题栏出来了但客户区一片黑，
    /// Windows 随后记一条 Application Hang（「停止与 Windows 交互并已关闭」）。
    /// 所以整段音频初始化丢进线程池，界面只负责显示「正在连接…」。
    /// </summary>
    private async void ToggleDistribution()
    {
        if (_starting)
        {
            return;
        }

        if (_engine.IsRunning)
        {
            SetBusyState(true, "正在停止…");
            try
            {
                // Stop() 里要等 12 ms 淡出并释放端点，同样不能占用 UI 线程。
                await Task.Run(() => _engine.Stop());
            }
            finally
            {
                ResetRuntimeState();
                SetBusyState(false, null);
            }

            StatusText.Text = "已停止分发。";
            return;
        }

        await StartDistributionAsync();
    }

    private async Task StartDistributionAsync()
    {
        if (_starting)
        {
            return;
        }

        var deviceIds = _settings.Channels.Select(state => state.DeviceId).ToArray();

        if (deviceIds.All(string.IsNullOrEmpty))
        {
            StatusText.Text = "请先为至少一路输出选择设备。";
            return;
        }

        var bluetoothCount = deviceIds
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(DescribeDevice)
            .Count(Devices.LooksBluetooth);

        if (bluetoothCount >= 2)
        {
            var answer = MessageBox.Show(this,
                "两路以上都像是蓝牙端点。\\n\\n多数蓝牙控制器同一时刻只承载一路 A2DP 立体声流，" +
                "第二路很可能无声（即使日志显示已连接）。\\n\\n确定继续？",
                "蓝牙输出限制", MessageBoxButton.OKCancel, MessageBoxImage.Warning);

            if (answer != MessageBoxResult.OK)
            {
                return;
            }
        }

        // 与 mac 版一致：同一台设备绑到两路不会出错，但声音会在同一副耳机里叠一遍。
        var duplicates = deviceIds
            .Where(id => !string.IsNullOrEmpty(id))
            .GroupBy(id => id!)
            .Where(group => group.Count() > 1)
            .Select(group => DescribeDevice(group.Key))
            .ToList();

        var duplicateNote = duplicates.Count > 0
            ? " · 提示：同一设备被分配给多路（" + string.Join("、", duplicates) + "），声音会叠加"
            : string.Empty;

        // 与 mac 版一样区分「还没选」和「选了但当前没声音」：
        // 前者是配置没做完，后者才是目标 App 此刻没有音频会话。
        if (_mode == 0 && _settings.TapScope == TapScope.Apps
            && _settings.TapPids.Count == 0 && _settings.TapProcessNames.Count == 0)
        {
            StatusText.Text = "采集范围是「选定 App」，但还没选。请点「采集」选好要采的 App，或改回「全部 App」。";
            return;
        }

        // 启动参数在 UI 线程一次性快照：后台只碰引擎，不读设置、不碰控件。
        var mode = _mode;
        var scope = _settings.TapScope;
        var savedPids = _settings.TapPids.ToArray();
        var savedNames = _settings.TapProcessNames.ToArray();
        var captureId = _captureDevice?.Id ?? _settings.CaptureDeviceId;
        var filePath = _filePath;
        var loopFile = _settings.LoopFile;

        _starting = true;
        SetBusyState(true, "正在连接输出设备…");

        // 引擎启动后置位，供超时提示区分「慢」和「失败」。
        var timedOut = false;

        try
        {
            ApplyAllStateToEngine();

            var startTask = Task.Run(() =>
            {
                switch (mode)
                {
                    case 0:
                        if (scope == TapScope.Apps)
                        {
                            var pids = ResolveTapPids(savedPids, savedNames);

                            DebugSay("scope=Apps 解析到 pid " + string.Join(",", pids));

                            if (pids.Length == 0)
                            {
                                // 规格 §3.4：选定 App 无会话时直接报错，不得静默输出静音。
                                throw new InvalidOperationException(
                                    "选定的 App 当前没有音频活动。请先在目标 App 里播放声音，或改回「全部 App」。");
                            }

                            _engine.StartProcesses(pids, deviceIds);
                        }
                        else
                        {
                            _engine.StartSystem(deviceIds);
                        }

                        break;

                    case 1:
                        if (string.IsNullOrEmpty(captureId))
                        {
                            throw new InvalidOperationException("请先选择采集设备。");
                        }

                        _engine.StartCaptureDevice(captureId, deviceIds);
                        break;

                    default:
                        if (string.IsNullOrEmpty(filePath))
                        {
                            throw new InvalidOperationException("请先选择音频文件。");
                        }

                        _engine.StartFile(filePath, deviceIds, loopFile);
                        break;
                }
            });

            // 15 秒还没回来就先给个交代，别让状态栏停在「正在连接」上像卡死。
            if (await Task.WhenAny(startTask, Task.Delay(TimeSpan.FromSeconds(15))) != startTask)
            {
                timedOut = true;
                StatusText.Text = "端点初始化已超过 15 秒，可能被其他程序占用，仍在等待…";
            }

            await startTask;

            _uiRunning = true;
            _startedAt = DateTime.Now;
            ResetStarveTracking();
            _nextTraySummaryAt = DateTime.MinValue;
            _tray.SetRunning(true, TraySummary());

            EngineText.Text = "引擎运行中 · " + _engine.SampleRate + " Hz";
            EngineDot.Fill = ReadyBrush;
            FormatText.Text = _engine.SampleRate + " Hz / float32";
            BtnStart.Content = "停止分发";

            for (var i = 0; i < _cards.Count; i++)
            {
                var channel = _engine.Channels[i];

                if (channel.IsRunning)
                {
                    _cards[i].SetRunningStatus("已连接 · " + channel.DeviceName);
                }
                else
                {
                    _cards[i].SetStatus("空槽 · 不使用这一路", IdleTextBrush);
                }
            }

            SourceText.Text = _engine.SourceDescription;
            StatusText.Text = "正在分发：" + _engine.SourceDescription + " → " +
                              deviceIds.Count(id => !string.IsNullOrEmpty(id)) + " 路输出。" + duplicateNote;
        }
        catch (Exception ex)
        {
            DebugSay("启动失败：" + ex);
            StatusText.Text = (timedOut ? "等待过久，启动失败：" : "启动失败：") + ex.Message;
            SetEngineState(false, "引擎报错");
            _tray.SetRunning(false, "引擎报错");

            try
            {
                await Task.Run(() => _engine.Stop());
            }
            catch
            {
                // 启动失败后的清理再失败，也只能让下一次启动自己收拾。
            }

            ResetRuntimeState();
        }
        finally
        {
            _starting = false;
            SetBusyState(false, null);
        }
    }

    /// <summary>连接期间禁用主按钮，避免连点导致两次初始化抢同一批端点。</summary>
    private void SetBusyState(bool busy, string? status)
    {
        BtnStart.IsEnabled = !busy;
        BtnStart.Content = busy
            ? "连接中…"
            : _engine.IsRunning ? "停止分发" : "开始分发";

        if (busy && status != null)
        {
            StatusText.Text = status;
        }
    }

'''

src = src[:i] + new_block + src[j:]

# ResolveTapPids 改为接受快照，避免从后台线程读 _settings
old_resolve = '''    private int[] ResolveTapPids()
    {
        // PID 存活就直接用；否则按进程名重新匹配（重启后 PID 会变）。
        var alive = _settings.TapPids.Where(pid => DescribeProcess(pid) != null).ToArray();

        if (alive.Length > 0)
        {
            return alive;
        }

        return ProcessAudio.ResolvePids(_settings.TapProcessNames);
    }'''

new_resolve = '''    private static int[] ResolveTapPids(int[] savedPids, string[] savedNames)
    {
        // PID 存活就直接用；否则按进程名重新匹配（重启后 PID 会变）。
        var alive = savedPids.Where(pid => DescribeProcess(pid) != null).ToArray();

        if (alive.Length > 0)
        {
            return alive;
        }

        return ProcessAudio.ResolvePids(savedNames);
    }'''

assert old_resolve in src, "ResolveTapPids 未匹配"
src = src.replace(old_resolve, new_resolve)

io.open(path, "w", encoding="utf-8", newline="").write(src)
print("已替换分发控制逻辑与 ResolveTapPids")
