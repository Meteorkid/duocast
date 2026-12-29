using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading.Tasks;
using DuoCast.Audio;
using DuoCast.Licensing;
using DuoCast.Platform;
using DuoCast.ViewModels;
using Microsoft.Win32;

namespace DuoCast;

/// <summary>
/// 主窗口：输入源 + N 张通道卡片 + 状态栏。
///
/// 三条贯穿全窗口的规则（都来自 PARITY-SPEC）：
///   · 通道数可变（1–3），界面按数量动态生成卡片，不再把 A/B 写死在 XAML 里（§3.1）；
///   · 参数按**设备**记忆，只有槽位换到另一台设备时才重新加载，否则 20 Hz 的刷新会把滑杆拽回去（§3.6）；
///   · 热插拔只动受影响的那一路，不打断其他通道（§3.5）。
/// </summary>
public partial class MainWindow : Window
{
    private static readonly Brush ActiveSegBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x27, 0x24));
    private static readonly Brush IdleSegBrush = Brushes.Transparent;
    private static readonly Brush ActiveTextBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
    private static readonly Brush IdleTextBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x85, 0x7F));
    private static readonly Brush ReadyBrush = new SolidColorBrush(Color.FromRgb(0x7D, 0xD9, 0xA6));
    private static readonly Brush WarningBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xC2, 0x68));
    private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromRgb(0x6E, 0x68, 0x62));
    private static readonly Brush DangerBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0x8C, 0x7D));

    private static readonly string[] Labels = { "A", "B", "C" };

    private readonly AudioEngine _engine = new();
    private readonly AppStatusViewModel _status = new();
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _saveTimer;
    private readonly EndpointWatcher _watcher;
    private readonly GlobalHotKey _hotKey = new();
    private readonly TrayIcon _tray;
    private readonly PowerWatcher _power;
    private readonly List<ChannelCard> _cards = new();

    private List<DeviceEntry> _renderDevices = new();
    private List<DeviceEntry> _captureDevices = new();
    private HashSet<string> _knownDeviceIds = new(StringComparer.Ordinal);

    private DeviceEntry? _captureDevice;
    private bool _captureBindingReady;
    private bool _systemStopInProgress;
    private string? _filePath;

    private SettingsWindow? _settingsWindow;
    private readonly LicenseSession _license = CreateLicenseSession();
    private LicenseStatus _licenseStatus = new(
        LicenseStateKind.NeedsConnection, "trial", "正在确认试用状态…", null, null, 0, false, true);
    private LicenseWindow? _licenseWindow;
    private Task<LicenseActionResult>? _licenseStartTask;
    private DispatcherTimer? _licenseTimer;
    private DateTime _lastLicenseNetworkRefresh = DateTime.UtcNow;
    private bool _licenseRefreshInFlight;
    private string _readyText = "就绪。选择输出设备后点击「开始分发」。";
    private EqualizerWindow? _equalizer;

    private int _mode;
    private bool _uiRunning;
    private DateTime _startedAt;

    // 每路「设备是否真在拉数据」的跟踪（规格 §3.8）。
    // 不是启动后查一次就完：蓝牙链路可能跑了十分钟才被系统挂起，
    // 那时候界面必须自己变红，而不是等用户发现没声音。
    private readonly long[] _lastRendered = { -1, -1, -1 };
    private readonly DateTime[] _lastFrameAt = new DateTime[3];
    private readonly bool[] _starved = new bool[3];

    // 最近一次启动时没起来的输出路；自动重连成功后要把卡片改回「已恢复」。
    private readonly bool[] _startupFailed = new bool[3];

    // 采集端「在跑但全是零」的起点（对应 mac 的 silenceSince）。
    // 采集管线本身不会报错，用户只会看到一路绿灯却没声音，所以必须主动计时。
    private DateTime? _silenceSince;

    private DateTime _nextTraySummaryAt;

    // DUOCAST_DEBUG=1 时每秒往 stderr 打一行指标，格式与 mac 版一致（规格 §7）。
    private readonly bool _debugMetrics = Environment.GetEnvironmentVariable("DUOCAST_DEBUG") == "1";
    private DateTime _nextMetricsAt;

    // 界面线程健康探针（见 OnTick 开头）。
    private DateTime _lastTickAt = DateTime.Now;
    private readonly DateTime _createdAt = DateTime.Now;

    // 默认输出端点的比对节流（见 FollowDefaultEndpointIfChanged）。
    private DateTime _nextDefaultEndpointCheckAt = DateTime.MinValue;
    private bool _checkingDefaultEndpoint;

    // 设备枚举是否正在后台跑（见 RefreshDevicesAsync）。
    private bool _refreshingDevices;

    // 窗口宽度是否由 WidenForChannels 自动设置；用于区分用户手动拉宽。
    private double _autoWindowWidth = 1180;
    private int _autoChannelCount = 2;

    // 启动初始化是否只跑一次；异步 OnLoaded 可能被重复触发。
    private bool _startupLoaded;

    // 设置文件损坏时的启动提示（SettingsStore.LastLoadWarning）。
    private readonly string? _settingsWarning;

    // 启动时的默认输出端点（退出时用来恢复，见 RestoreDefaultEndpointOnExit）。
    private (string Id, string Name)? _defaultEndpointAtStartup;

    // 分发前把默认输出搬到「中转端点」时，原来的默认是什么（停止/退出时搬回去）。
    private (string Id, string Name)? _relayPreviousDefault;

    // 本次分发实际切过去的中转端点。设置页在分发中改不了它；单独记一份，
    // 防止设置对象被外部改写后，停止时分不清“现在该从哪个端点搬回去”。
    private string? _activeRelayDeviceId;

    // 满幅过载的起始时刻（见 OnTick 里的啸叫保护）。
    private DateTime _overloadSince = DateTime.MinValue;

    // 连续静音的起始时刻（见 UpdateIdleAutoStop）。
    private readonly IdleStopTracker _idleStop = new();
    private bool _idleStopInProgress;

    public MainWindow()
    {
        InitializeComponent();
        StatusText.DataContext = _status;

        _settings = SettingsStore.Load();
        _settingsWarning = SettingsStore.LastLoadWarning;
        RepairStartupRegistration();

        _engine.Log += OnEngineLog;
        _engine.StateChanged += OnEngineStateChanged;
        // BufferMs 只决定 WasapiOut 自己那层缓冲，固定 10 ms；
        // 用户看到并调节的「缓冲水位」才是端到端延迟。
        _engine.BufferMs = 10;
        _engine.QueueTargetMs = _settings.BufferMs;
        _engine.DriftCompensation = _settings.DriftCompensation;
        _engine.EqEnabled = _settings.EqEnabled;
        _engine.MuteOriginalOutput = _settings.MuteOriginal;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            Persist();
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        // 授权计时器：每 30 秒重算一次租约是否过期；到期立即停止分发，
        // 并每 6 小时联网续验一次（NeedsConnection/Expired 时 5 分钟重试）。
        _licenseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _licenseTimer.Tick += (_, _) => OnLicenseTick();
        _licenseTimer.Start();

        _tray = new TrayIcon();
        _tray.ToggleRequested += () => Dispatcher.BeginInvoke(new Action(ToggleDistribution));
        _tray.ShowRequested += () => Dispatcher.BeginInvoke(new Action(RestoreWindow));
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(new Action(ExitApplication));
        _tray.OpenLogsRequested += () => Dispatcher.BeginInvoke(new Action(OpenLogFolder));
        _tray.SetRunning(false, "待机");

        _hotKey.Pressed += () => Dispatcher.BeginInvoke(new Action(ToggleDistribution));
        if (!_hotKey.Register(_settings.HotKeyModifiers, _settings.HotKeyKey))
        {
            _settings.HotKeyLabel = "(未注册)";
            _status.Text = "全局快捷键被占用，已跳过注册。可在高级设置里改。";
        }

        // 注册之后再打印结果：先打印 IsRegistered 必然得到「未注册，错误码 0」。
        DebugSay("热键 " + _settings.HotKeyLabel + " → "
            + (_hotKey.IsRegistered ? "已注册" : "未注册，错误码 " + _hotKey.LastError)
            + " · hwnd " + _hotKey.Handle);

        _power = new PowerWatcher();
        // SystemEvents / 窗口消息的回调线程不同（会话事件在独立线程、WM_POWERBROADCAST 在 UI 线程）；
        // 统一回 Dispatcher 再碰 _engine/控件。
        _power.Blocked += reason =>
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() => OnSessionBlocked(reason)));
        };

        _watcher = new EndpointWatcher();
        _watcher.DevicesChanged += () => Dispatcher.BeginInvoke(new Action(() => RefreshDevicesAsync(true)));
        DebugSay("设备热插拔监听 → " + (_watcher.IsRegistered ? "已注册" : "退化为轮询"));

        Loaded += OnLoaded;

        // 收到 `--quit` 时走正常关闭流程（不是 Kill），这样 OnClosing 里恢复默认设备的逻辑才会执行。
        QuitSignal.Listen(() => Dispatcher.BeginInvoke(new Action(ExitApplication)));

        // 首帧到达的时间与渲染层级都落盘：以后遇到「窗口出来但一片黑」，
        // 日志能直接回答「是 WPF 从没画出第一帧，还是画了但被合成层吃掉」。
        ContentRendered += (_, _) =>
        {
            AppLog.Info("界面首帧已绘制（" + (DateTime.Now - _createdAt).TotalMilliseconds.ToString("F0")
                + " ms）· 渲染层级 " + (RenderCapability.Tier >> 16));
        };
    }

    // ── 启动 ───────────────────────────────────────────────────

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_startupLoaded)
        {
            return;
        }

        _startupLoaded = true;

        _engine.SetChannelCount(_settings.ChannelCount);
        BuildCards();

        // 启动阶段不要在 UI 线程做同步 COM 枚举：先让窗口可拖动、可重绘，
        // 设备列表就绪前禁用「开始分发」。
        BtnStart.IsEnabled = false;
        SetEngineState(false, "正在初始化…");
        _status.Text = "正在加载音频设备…";

        try
        {
            // 上次被强杀/崩溃时，系统默认可能还停在中转端点上。先搬回去，
            // 再拍启动快照，否则退出恢复会把这台“不出声”的设备当成用户原设备。
            try
            {
                RecoverRelayEndpointOnStartup();
            }
            catch (Exception ex)
            {
                AppLog.Warn("启动时恢复中转端点失败：" + ex.Message);
            }

            // 默认端点查询和设备枚举互不依赖，放到后台并行跑。
            var defaultTask = Task.Run(() => AudioEngine.QueryDefaultRenderEndpoint());

            await RefreshDevicesAsyncCore(false);

            try
            {
                _defaultEndpointAtStartup = await defaultTask;
            }
            catch (Exception ex)
            {
                AppLog.Warn("启动时查询默认输出失败：" + ex.Message);
            }

            SelectMode(_settings.Mode);

            _captureDevice = _settings.CaptureDeviceId == null
                ? null
                : _captureDevices.FirstOrDefault(device => device.Id == _settings.CaptureDeviceId);

            _captureBindingReady = true;
            EnsureCaptureDeviceSelected();
            BuildCaptureMenu();

            _filePath = _settings.LastFile != null && File.Exists(_settings.LastFile) ? _settings.LastFile : null;

            if (_filePath != null)
            {
                BtnPickFile.Content = Path.GetFileName(_filePath);
            }

            UpdateScopeButton();
            ApplyScopeToStatus();
            UpdateLoopButton();
            UpdateHotKeyText();
            UpdateBufferText();

            SetEngineState(false, "引擎待机");

            var readyText = _watcher.IsRegistered
                ? "就绪。选择输出设备后点击「开始分发」。"
                : "就绪。设备热插拔监听注册失败，已退化为 3 秒轮询。";
            _readyText = readyText;

            _status.Text = _settingsWarning == null
                ? readyText
                : _settingsWarning + " " + readyText;

            _tray.SetRunning(false, "待机");

            // 授权：先用磁盘里的签名租约同步判定（不卡启动），再后台联网刷新/领试用。
            _licenseStatus = _license.RefreshStatus();
            ApplyLicenseStatusToStatusBar(readyText);
            BeginLicenseStart();

            if (PendingOptions != null)
            {
                var options = PendingOptions;
                PendingOptions = null;
                ApplyCommandLine(options);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("启动初始化失败：" + ex.Message);
            _status.Text = "启动初始化失败：" + ex.Message;
            SetEngineState(false, "启动失败");
        }
        finally
        {
            BtnStart.IsEnabled = true;
            BtnStart.Content = _engine.IsRunning ? "停止分发" : "开始分发";
        }
    }

    /// <summary>由 App 在创建窗口时注入的命令行参数，OnLoaded 之后再执行。</summary>
    public CliOptions? PendingOptions { get; set; }

    /// <summary>命令行参数（--system / --play / --channels / --tap-apps / --close-window）。</summary>
    public void ApplyCommandLine(CliOptions options)
    {
        if (options.Channels is >= 1 and <= AudioEngine.MaxChannels && options.Channels.Value != _settings.ChannelCount)
        {
            SetChannelCount(options.Channels.Value, quiet: true);
        }

        if (options.TapApps.Count > 0)
        {
            _settings.TapScope = TapScope.Apps;
            _settings.TapPids = options.TapApps.ToList();
            _settings.TapAppKeys = options.TapApps
                .Select(ProcessAudio.KeyForPid)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _settings.TapAppNames = options.TapApps
                .Select(ProcessAudio.NameForPid)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _settings.TapProcessNames = options.TapApps.Select(DescribeProcess).OfType<string>().ToList();
            UpdateScopeButton();
        }
        else if (options.System)
        {
            // --system 的语义就是「采全部 App」。不覆盖的话，上一次界面里选的
            // 「选定 App」会被存档读回来，命令行看着在跑，实际只去采那几个进程
            // （一个都没在响时干脆什么都不采）——排障脚本会得到一堆假结论。
            _settings.TapScope = TapScope.All;
            _settings.TapPids = new List<int>();
            _settings.TapProcessNames = new List<string>();
            _settings.TapAppKeys = new List<string>();
            _settings.TapAppNames = new List<string>();
            UpdateScopeButton();
        }

        if (options.Play != null)
        {
            _filePath = options.Play;
            BtnPickFile.Content = Path.GetFileName(_filePath);
            SelectMode(2);
            Dispatcher.BeginInvoke(new Action(() => _ = StartDistributionAsync()));
        }
        else if (options.System || options.TapApps.Count > 0)
        {
            // --tap-apps 单独出现时也要真的开始采：只设范围不启动，
            // 命令行会静默退出，看起来像「选了 App 但没反应」。
            SelectMode(0);
            Dispatcher.BeginInvoke(new Action(() => _ = StartDistributionAsync()));
        }

        if (options.CloseWindowSeconds is > 0)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(options.CloseWindowSeconds.Value) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Close();
            };
            timer.Start();
        }
    }

    // ── 通道卡片 ───────────────────────────────────────────────

    private void BuildCards()
    {
        ChannelHost.Children.Clear();
        _cards.Clear();

        for (var i = 0; i < _settings.ChannelCount; i++)
        {
            var state = _settings.Channels[i];
            var card = new ChannelCard();

            card.Initialize(
                i,
                Labels[i],
                i == 0 ? "输出 A · 主控" : "输出 " + Labels[i] + " · 辅助",
                (int)Math.Round(state.Volume),
                state.DelayMs);

            // 通道数变化会重建卡片；静音是本次会话的运行态，必须从状态表恢复，
            // 否则引擎仍静音、界面却显示「静音」，用户会以为这一路坏了。
            card.SetMuted(state.Muted, raiseEvent: false);

            // 卡片之间留 16 px 间距，整行右侧也留同样的呼吸位。
            card.Margin = new Thickness(0, 0, 16, 0);
            card.DevicePickRequested += OnDevicePickRequested;
            card.VolumeChanged += OnVolumeChanged;
            card.DelayChanged += OnDelayChanged;
            card.MuteToggled += OnMuteToggled;
            card.RemoveRequested += OnRemoveRequested;

            ChannelHost.Children.Add(card);
            _cards.Add(card);
        }

        foreach (var card in _cards)
        {
            card.SetRemovable(_cards.Count > 1);
        }

        WidenForChannels(_cards.Count);
        UpdateChannelSegments();
        ApplyAllStateToEngine();
    }

    /// <summary>
    /// 通道变多时把窗口撑宽（与 mac 版的 widenWindowIfNeeded 同一思路）。
    /// 两路是基准宽度，每多一路加 380：三路挤在 1180 里时每张卡片只剩 ~360，电平条和延迟行就贴边了。
    /// 只自动加宽、不覆盖用户手动拉宽；但任何情况下都必须夹回当前工作区。
    /// </summary>
    private void WidenForChannels(int count)
    {
        var needed = 1180 + Math.Max(0, count - 2) * 380;
        var area = SystemParameters.WorkArea;

        // 记录上次由本方法自动设置的宽度：只有用户没手动改过时，减通道才允许缩回。
        var isAutoWidth = Math.Abs(Width - _autoWindowWidth) < 1.0;

        if (Width < needed || (isAutoWidth && count < _autoChannelCount))
        {
            Width = Math.Max(MinWidth, Math.Min(needed, area.Width));
            _autoWindowWidth = Width;
        }
        else if (Width > area.Width)
        {
            // 用户手动拉得比工作区还宽时也要收回来，否则右侧按钮永远点不到。
            Width = Math.Max(MinWidth, area.Width);
        }

        _autoChannelCount = count;
        _autoWindowWidth = Math.Min(Math.Max(Width, MinWidth), area.Width);

        Height = Math.Min(Height, area.Height);

        if (Left + Width > area.Right)
        {
            Left = Math.Max(area.Left, area.Right - Width);
        }

        if (Left < area.Left)
        {
            Left = area.Left;
        }

        if (Top + Height > area.Bottom)
        {
            Top = Math.Max(area.Top, area.Bottom - Height);
        }

        if (Top < area.Top)
        {
            Top = area.Top;
        }
    }

    /// <summary>卡片右上角的 ×：移除指定的一路（不是只截断末尾）。</summary>
    private void OnRemoveRequested(ChannelCard card)
    {
        if (_settings.Channels.Count <= 1)
        {
            return;
        }

        var removedLabel = Labels[card.SlotIndex];
        var wasRunning = _engine.IsRunning;

        SetChannelCount(_settings.ChannelCount - 1, removeIndex: card.SlotIndex);

        _status.Text = wasRunning
            ? "已移除通道 " + removedLabel + "，其余通道继续输出。"
            : "已移除通道 " + removedLabel + "。";
    }

    private void SetChannelCount(int count, bool quiet = false, int? removeIndex = null)
    {
        if (count == _settings.ChannelCount && removeIndex == null)
        {
            return;
        }

        var wasRunning = _engine.IsRunning;
        var previousCount = _settings.ChannelCount;

        // 移除指定的一路：先把那一项从槽位表里删掉，剩下的按顺序前移，
        // 这样删中间那一路不会像「截断末尾」那样把后面的设备分配甩掉。
        if (removeIndex is int index && index >= 0 && index < _settings.Channels.Count && _settings.Channels.Count > 1)
        {
            _settings.Channels.RemoveAt(index);
        }

        _settings.ChannelCount = Math.Clamp(count, 1, AudioEngine.MaxChannels);
        _settings.Normalize();

        // 新加出来的槽位必须当场补设备。之前只在启动时补一次，于是「2 路加到 3 路」
        // 新那一张卡永远是「空槽 · 选择输出设备」，用户以为功能坏了；
        // mac 版每次改通道数都会走一遍 assignDevices，这里对齐。
        if (_settings.ChannelCount > previousCount)
        {
            var filled = AutoAssignEmptySlots();

            if (filled > 0)
            {
                ApplyDeviceMemory();
            }
        }

        if (wasRunning)
        {
            // 运行中增删通道：采集与其它输出都不动，只加/减这一路。
            // 之前是「先 Stop 再 SetChannelCount」，用户只是想多开一路，
            // 正在听的另外两路会被整段掐断，体验上等于「改个数字就断播」。
            var deviceIds = _settings.Channels.Select(state => state.DeviceId).ToArray();

            if (!_engine.ApplyChannelsLive(_settings.ChannelCount, deviceIds, removeIndex ?? -1))
            {
                // 引擎已经不在跑（刚好被别处停下）：退回重建流程，保证状态一致。
                _engine.SetChannelCount(_settings.ChannelCount);
                ResetRuntimeState();
            }
            else
            {
                // 新通道的默认值是 0.8 / 0 dB / 平直，必须把槽位参数推下去。
                ApplyAllStateToEngine();
            }
        }
        else
        {
            _engine.SetChannelCount(_settings.ChannelCount);
        }

        BuildCards();
        RefreshDevicesAsync(false);

        // 卡片是重建的，运行态不会自己回来：不补这一步，正在出声的 A 会显示“未连接”，
        // 用户会以为增删通道把其它几路弄断了。
        if (wasRunning)
        {
            RestoreRunningCardStatuses();
        }

        if (!quiet)
        {
            _status.Text = wasRunning
                ? "通道数已改为 " + _settings.ChannelCount + "，其它通道未中断。"
                : "通道数已改为 " + _settings.ChannelCount + "。";
        }

        Persist();
    }

    /// <summary>重建卡片后把引擎的真实运行态贴回去（增删通道发生在分发中时用）。</summary>
    private void RestoreRunningCardStatuses()
    {
        for (var i = 0; i < _cards.Count && i < _engine.Channels.Count; i++)
        {
            var channel = _engine.Channels[i];

            if (channel.IsRunning)
            {
                _cards[i].SetRunningStatus("已连接 · " + channel.DeviceName);
            }
            else
            {
                _cards[i].SetStatus("空槽 · 未接入设备", IdleTextBrush);
            }
        }
    }

    private void UpdateChannelSegments()    {
        StyleSegment(Ch1, _settings.ChannelCount == 1);
        StyleSegment(Ch2, _settings.ChannelCount == 2);
        StyleSegment(Ch3, _settings.ChannelCount == 3);
    }

    private void ChannelCount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var count))
        {
            SetChannelCount(count);
        }
    }

    // ── 设备列表 ───────────────────────────────────────────────

    /// <summary>
    /// 后台枚举、回 UI 应用的刷新。启动、热插拔、手动刷新按钮、设备变更都走这条：
    /// `MMDeviceEnumerator` 的枚举是同步 COM，设备多或驱动慢时会阻塞几百毫秒，
    /// 挂在 UI 线程上就是用户能感觉到的「点一下卡一下」。
    /// </summary>
    private async void RefreshDevicesAsync(bool fromWatcher)
    {
        await RefreshDevicesAsyncCore(fromWatcher);
    }

    /// <summary>
    /// 后台枚举、回 UI 应用的刷新本体。启动路径会 await 它；
    /// 事件/按钮路径可以 fire-and-forget，但不能把 COM 枚举挂回 UI 线程。
    /// </summary>
    private async Task RefreshDevicesAsyncCore(bool fromWatcher)
    {
        if (_refreshingDevices)
        {
            return;
        }

        _refreshingDevices = true;

        try
        {
            var result = await Task.Run(() => (Render: Devices.Render(), Capture: Devices.Capture()));
            ApplyDeviceList(result.Render, result.Capture, fromWatcher);
        }
        catch (Exception ex)
        {
            _status.Text = "刷新设备列表失败：" + ex.Message;
        }
        finally
        {
            _refreshingDevices = false;
        }
    }

    private void ApplyDeviceList(List<DeviceEntry> render, List<DeviceEntry> capture, bool fromWatcher)
    {
        var previousIds = _knownDeviceIds;
        var currentIds = new HashSet<string>(render.Select(device => device.Id), StringComparer.Ordinal);

        _renderDevices = render;
        _captureDevices = capture;
        _knownDeviceIds = currentIds;

        // 首次启动时按存档绑定；之后只做「先断后接」。
        var initial = previousIds.Count == 0 && !fromWatcher;

        HandleRemovals(currentIds);
        HandleAdditions(previousIds, currentIds, initial);

        if (initial)
        {
            BindSavedDevices();
        }

        BuildAllDeviceMenus();
        BuildCaptureMenu();

        foreach (var card in _cards)
        {
            var state = _settings.Channels[card.SlotIndex];
            var entry = state.DeviceId == null ? null : render.FirstOrDefault(device => device.Id == state.DeviceId);
            card.SetDevice(state.DeviceId, entry?.DisplayName ?? "(空槽 · 选择输出设备)");
        }

        if (render.Count == 0)
        {
            _status.Text = "未检测到可用的音频输出设备。插入设备后会自动接管。";
        }
    }

    /// <summary>正在用的设备被拔掉：只断那一路，其他继续。</summary>
    private void HandleRemovals(HashSet<string> currentIds)
    {
        for (var i = 0; i < _settings.Channels.Count; i++)
        {
            var state = _settings.Channels[i];

            if (state.DeviceId == null || currentIds.Contains(state.DeviceId))
            {
                continue;
            }

            var name = state.DeviceId;
            state.DeviceId = null;

            _engine.DetachChannel(i);
            _startupFailed[i] = false;

            var card = _cards[i];
            card.SetDevice(null, "(空槽 · 等待设备接入)");
            card.SetStatus("设备已移除", WarningBrush);
            card.ResetMetrics();

            Persist();
            _ = name;

            if (_uiRunning)
            {
                _status.Text = "通道 " + Labels[i] + " 的设备已拔出，只断开这一路，其他通道继续。";
            }
        }
    }

    /// <summary>
    /// 新设备接入：有空槽就接住它，并且运行中直接接入，不打断其他通道。
    /// 只处理「这一轮才出现的设备」，这样用户手动留空的槽位不会被反复自动填满。
    /// </summary>
    private void HandleAdditions(HashSet<string> previousIds, HashSet<string> currentIds, bool initial)
    {
        // 只跳过「本次启动的首轮枚举」。不能因为上一轮设备数为 0 就跳过：
        // 用户先开 App、后插耳机时，previousIds 为空，这一轮正是首次接管。
        if (initial)
        {
            return;
        }

        var fresh = currentIds.Where(id => !previousIds.Contains(id)).ToList();

        if (fresh.Count == 0)
        {
            return;
        }

        foreach (var deviceId in fresh)
        {
            var emptySlot = _settings.Channels.FindIndex(state => state.DeviceId == null);

            if (emptySlot < 0)
            {
                break;
            }

            BindSlot(emptySlot, deviceId, applyMemory: true);

            var attached = !_engine.IsRunning;

            if (_engine.IsRunning)
            {
                try
                {
                    if (_engine.AttachChannel(emptySlot, deviceId))
                    {
                        _startupFailed[emptySlot] = false;
                        _cards[emptySlot].SetRunningStatus("已接入 · " + _engine.Channels[emptySlot].DeviceName);
                        attached = true;
                    }
                    else
                    {
                        _cards[emptySlot].SetStatus("引擎已停止 · 等待重新开始", WarningBrush);
                    }
                }
                catch (Exception ex)
                {
                    // mac 的 attachIdleChannels 在 attach 失败时会 scheduleRecovery；
                    // 不能只把卡片标红，否则新插入的设备永远接不回来。
                    MarkChannelRecovering(emptySlot, "接入失败", ex.Message);
                }
            }

            _status.Text = attached
                ? "已自动接管通道 " + Labels[emptySlot] + "：" + DescribeDevice(deviceId)
                : "通道 " + Labels[emptySlot] + " 接入失败，正在自动重试。";
        }
    }

    private void BindSavedDevices()
    {
        for (var i = 0; i < _settings.Channels.Count; i++)
        {
            var state = _settings.Channels[i];

            if (state.DeviceId != null && _renderDevices.All(device => device.Id != state.DeviceId))
            {
                state.DeviceId = null;
            }
        }

        AutoAssignEmptySlots();
        ApplyDeviceMemory();
        Persist();
    }

    /// <summary>
    /// 空槽按「默认设备优先」补满，且绝不重复绑定同一台设备。
    /// <see cref="_renderDevices"/> 已经按默认设备排在最前（见 Devices.Render），
    /// 所以新接入的蓝牙耳机通常会被系统设为默认输出，于是优先被空槽接住。
    /// 返回补上的数量。
    /// </summary>
    private int AutoAssignEmptySlots()
    {
        var assigned = 0;

        foreach (var device in _renderDevices)
        {
            if (_settings.Channels.Any(state => state.DeviceId == device.Id))
            {
                continue;
            }

            var emptySlot = _settings.Channels.FindIndex(state => state.DeviceId == null);

            if (emptySlot < 0)
            {
                break;
            }

            _settings.Channels[emptySlot].DeviceId = device.Id;
            assigned++;
        }

        return assigned;
    }

    /// <summary>
    /// 把「这台设备上次的音量 / 延迟 / EQ」推回槽位。键是 MMDevice.ID，
    /// 所以同一个耳机插到哪台机器上都记得；没见过的设备就用槽位当前值建一条记录。
    /// </summary>
    private void ApplyDeviceMemory()
    {
        for (var i = 0; i < _settings.Channels.Count; i++)
        {
            var state = _settings.Channels[i];

            if (state.DeviceId == null)
            {
                continue;
            }

            if (_settings.Devices.TryGetValue(state.DeviceId, out var memory))
            {
                state.Volume = memory.Volume;
                state.DelayMs = memory.DelayMs;
                state.Eq = ResolveDeviceEq(memory);
            }
            else
            {
                _settings.Devices[state.DeviceId] = new DeviceSettings
                {
                    Volume = state.Volume,
                    DelayMs = state.DelayMs,
                    Eq = state.Eq.ToArray()
                };
            }
        }
    }

    private void BuildAllDeviceMenus()
    {
        foreach (var card in _cards)
        {
            try
            {
                card.DeviceMenu = BuildDeviceMenu(card);
            }
            catch (Exception ex)
            {
                // 菜单是附属物。构造失败时只记日志：弹模态框会把正在播放的分发卡住，
                // 用户看到的就是「点了下设备就整屏卡死」。
                AppLog.Warn("构建设备菜单失败（通道 " + Labels[card.SlotIndex] + "）：" + ex.Message);
            }
        }
    }

    private ContextMenu BuildDeviceMenu(ChannelCard card)
    {
        var menu = CreateMenu();
        var slot = card.SlotIndex;

        foreach (var device in _renderDevices)
        {
            var usedBy = _settings.Channels.FindIndex(state => state.DeviceId == device.Id);
            var suffix = usedBy >= 0 && usedBy != slot ? "  · 已用于 " + Labels[usedBy] : string.Empty;

            var item = new MenuItem
            {
                Header = device.DisplayName + suffix,
                IsChecked = _settings.Channels[slot].DeviceId == device.Id
            };

            var target = device;
            item.Click += (_, _) => OnDevicePicked(slot, target.Id);
            menu.Items.Add(item);
        }

        if (_renderDevices.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "(无可用设备)", IsEnabled = false });
        }

        menu.Items.Add(NewSeparator());
        var clear = new MenuItem { Header = "留空（不使用这一路）", IsChecked = _settings.Channels[slot].DeviceId == null };
        clear.Click += (_, _) => OnDevicePicked(slot, null);
        menu.Items.Add(clear);

        // 与 mac 版设备菜单一致：热插拔监听失效时还能手动刷新。
        var refresh = new MenuItem { Header = "刷新设备列表" };
        refresh.Click += (_, _) =>
        {
            RefreshDevicesAsync(false);
            _status.Text = "正在刷新设备列表…";
        };
        menu.Items.Add(refresh);

        return menu;
    }

    private void OnDevicePickRequested(ChannelCard card)
    {
        var menu = BuildDeviceMenu(card);
        card.DeviceMenu = menu;
        menu.PlacementTarget = card;
        menu.IsOpen = true;
    }

    private void OnDevicePicked(int slot, string? deviceId)
    {
        var previous = _settings.Channels[slot].DeviceId;

        if (previous == deviceId)
        {
            return;
        }

        BindSlot(slot, deviceId, applyMemory: true);

        if (_engine.IsRunning)
        {
            try
            {
                if (deviceId == null)
                {
                    _engine.DetachChannel(slot);
                    _startupFailed[slot] = false;
                    _cards[slot].SetStatus("空槽 · 不使用这一路", IdleTextBrush);
                }
                else
                {
                    _engine.DetachChannel(slot);

                    if (_engine.AttachChannel(slot, deviceId))
                    {
                        _startupFailed[slot] = false;
                        _cards[slot].SetRunningStatus("已接入 · " + _engine.Channels[slot].DeviceName);
                    }
                    else
                    {
                        _cards[slot].SetStatus("引擎已停止 · 等待重新开始", WarningBrush);
                    }
                }
            }
            catch (Exception ex)
            {
                MarkChannelRecovering(slot, "切换失败", ex.Message);
            }
        }
        else
        {
            _cards[slot].SetStatus(deviceId == null ? "空槽 · 不使用这一路" : "已选择 · 未启动", IdleTextBrush);
        }
    }

    /// <summary>
    /// 运行中 attach/切换失败：卡片先标红，再把这一路交给通道级重连。
    /// 通道已经 Stop，必须显式 allowStopped，否则 RequestChannelRecovery
    /// 会因为 !IsRunning 直接返回，界面只会停在红色错误上。
    /// </summary>
    private void MarkChannelRecovering(int slot, string prefix, string message)
    {
        if (slot < 0 || slot >= _startupFailed.Length)
        {
            return;
        }

        _startupFailed[slot] = true;
        _cards[slot].SetStatus(prefix + " · 自动重试中：" + message, DangerBrush);
        _engine.RequestChannelRecovery(slot, prefix + "：" + message, allowStopped: true);
    }

    /// <summary>把某个槽位绑定到设备，并按「设备记忆」恢复参数。</summary>
    private void BindSlot(int slot, string? deviceId, bool applyMemory)
    {
        var state = _settings.Channels[slot];
        var previous = state.DeviceId;

        state.DeviceId = deviceId;

        if (deviceId != null && applyMemory && deviceId != previous)
        {
            if (_settings.Devices.TryGetValue(deviceId, out var memory))
            {
                state.Volume = memory.Volume;
                state.DelayMs = memory.DelayMs;
                state.Eq = ResolveDeviceEq(memory);
            }
            else
            {
                // 首次见到的设备：以该槽当前参数为初值，保证「先调后记」与「先记后调」收敛到同一状态。
                _settings.Devices[deviceId] = new DeviceSettings
                {
                    Volume = state.Volume,
                    DelayMs = state.DelayMs,
                    Eq = state.Eq.ToArray()
                };
            }

            ApplyStateToCard(slot);
            ApplyStateToEngine(slot);
        }

        var entry = deviceId == null ? null : _renderDevices.FirstOrDefault(device => device.Id == deviceId);
        _cards[slot].SetDevice(deviceId, entry?.DisplayName ?? "(空槽 · 选择输出设备)");

        Persist();
    }

    /// <summary>
    /// 设备绑了 EQ 档案就以档案曲线为准，否则用它上次的临时曲线。
    /// 档案是用户显式保存的「这台设备应该怎么调」，优先级高于临时状态。
    /// </summary>
    private float[] ResolveDeviceEq(DeviceSettings memory)
    {
        return DeviceEqResolver.Resolve(memory, _settings.EqProfiles);
    }

    private string DescribeDevice(string? deviceId)
    {
        // 设备已被拔掉时 _renderDevices 里查不到，退回原始 ID（至少还能对上存档）。
        return _renderDevices.FirstOrDefault(device => device.Id == deviceId)?.DisplayName
               ?? deviceId
               ?? "(未选择)";
    }

    // ── 参数 ───────────────────────────────────────────────────

    private void OnVolumeChanged(ChannelCard card, double percent)
    {
        var slot = card.SlotIndex;
        var state = _settings.Channels[slot];

        state.Volume = percent;
        _engine.Channels[slot].Volume = (float)(percent / 100.0);

        if (state.DeviceId != null && _settings.Devices.TryGetValue(state.DeviceId, out var memory))
        {
            memory.Volume = percent;
        }

        ScheduleSave();
    }

    private void OnDelayChanged(ChannelCard card, int milliseconds)
    {
        var slot = card.SlotIndex;
        var state = _settings.Channels[slot];

        state.DelayMs = milliseconds;
        _engine.Channels[slot].OffsetMs = milliseconds;

        if (state.DeviceId != null && _settings.Devices.TryGetValue(state.DeviceId, out var memory))
        {
            memory.DelayMs = milliseconds;
        }

        ScheduleSave();
    }

    private void OnMuteToggled(ChannelCard card, bool muted)
    {
        // 静音不持久化（规格 §3.2）：下次启动突然没声音，用户第一反应是「软件坏了」。
        // 但必须写入当前 ChannelState，通道数变化重建卡片时才能恢复同一个会话的静音。
        _settings.Channels[card.SlotIndex].Muted = muted;
        _engine.Channels[card.SlotIndex].Muted = muted;
        Persist();
    }

    private void ApplyStateToCard(int slot)
    {
        var state = _settings.Channels[slot];
        var card = _cards[slot];

        card.SetVolume(state.Volume, raiseEvent: false);
        card.SetDelay(state.DelayMs, raiseEvent: false);
    }

    private void ApplyStateToEngine(int slot)
    {
        if (slot < 0 || slot >= _engine.Channels.Count)
        {
            return;
        }

        var state = _settings.Channels[slot];
        var channel = _engine.Channels[slot];

        channel.Volume = (float)(state.Volume / 100.0);
        channel.OffsetMs = state.DelayMs;
        channel.Muted = state.Muted;
        channel.Equalizer.SetGains(state.Eq);
        channel.Equalizer.Enabled = _settings.EqEnabled;
    }

    private void ApplyAllStateToEngine()
    {
        for (var i = 0; i < _settings.Channels.Count; i++)
        {
            ApplyStateToEngine(i);
        }
    }

    // ── 输入源 ─────────────────────────────────────────────────

    private void Seg_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var mode))
        {
            SelectMode(mode);
        }
    }

    private void SelectMode(int mode)
    {
        if (mode != _mode && _engine.IsRunning)
        {
            _engine.Stop();
            ResetRuntimeState();
            _status.Text = "切换输入源已停止分发，请重新开始。";
        }

        _mode = mode;
        _settings.Mode = mode;

        StyleSegment(Seg0, mode == 0);
        StyleSegment(Seg1, mode == 1);
        StyleSegment(Seg2, mode == 2);

        BtnScope.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnCaptureDev.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
        BtnPickFile.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        BtnLoop.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCaptureFormatText();

        if (mode == 2)
        {
            UpdateLoopButton();
        }

        if (!_engine.IsRunning)
        {
            SourceText.Text = mode switch
            {
                0 => ScopeDescription(),
                1 => _captureDevice?.DisplayName ?? "采集设备 · 未选择",
                _ => _filePath == null ? "本地文件 · 未选择" : "本地文件 · " + Path.GetFileName(_filePath)
            };
        }

        Persist();
    }

    private static void StyleSegment(Button button, bool active)
    {
        button.Background = active ? ActiveSegBrush : IdleSegBrush;
        button.Foreground = active ? ActiveTextBrush : IdleTextBrush;
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void BtnCaptureDev_Click(object sender, RoutedEventArgs e)
    {
        if (BtnCaptureDev.ContextMenu == null)
        {
            return;
        }

        BtnCaptureDev.ContextMenu.PlacementTarget = BtnCaptureDev;
        BtnCaptureDev.ContextMenu.IsOpen = true;
    }

    private void BuildCaptureMenu()
    {
        EnsureCaptureDeviceSelected();
        var menu = CreateMenu();

        foreach (var device in _captureDevices)
        {
            var item = new MenuItem
            {
                Header = device.MenuLabel,
                IsChecked = _captureDevice?.Id == device.Id
            };

            var target = device;
            item.Click += (_, _) =>
            {
                var changed = _captureDevice?.Id != target.Id;
                var stoppedForChange = false;

                if (changed && _engine.IsRunning && _mode == 1)
                {
                    _engine.Stop();
                    ResetRuntimeState();
                    stoppedForChange = true;
                }

                _captureDevice = target;
                _settings.CaptureDeviceId = target.Id;
                BtnCaptureDev.Content = target.DisplayName;
                UpdateCaptureFormatText();

                if (!_engine.IsRunning && _mode == 1)
                {
                    SourceText.Text = target.DisplayName;
                }

                _status.Text = stoppedForChange
                    ? "采集设备已更改，分发已停止。请重新开始。"
                    : "采集设备已选择：" + target.Name;

                Persist();
            };

            menu.Items.Add(item);
        }

        if (_captureDevices.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "(无可用采集设备)", IsEnabled = false });
        }

        BtnCaptureDev.ContextMenu = menu;

        if (_captureDevice != null)
        {
            if (_captureDevices.All(device => device.Id != _captureDevice.Id))
            {
                _captureDevice = null;
                BtnCaptureDev.Content = "选择采集设备";
            }
            else
            {
                BtnCaptureDev.Content = _captureDevice.DisplayName;
            }
        }

        UpdateCaptureFormatText();

        if (!_engine.IsRunning && _mode == 1)
        {
            SourceText.Text = _captureDevice?.DisplayName ?? "采集设备 · 未选择";
        }
    }

    /// <summary>
    /// 采集设备与 mac 版一致：记住的设备拔掉后回退到系统默认输入，而不是留一个空选择。
    /// 启动早期的第一次枚举不能抢先覆盖存档，等 OnLoaded 完成绑定后再启用回退。
    /// </summary>
    private void EnsureCaptureDeviceSelected()
    {
        if (!_captureBindingReady)
        {
            return;
        }

        var wasRunning = _engine.IsRunning && _mode == 1;
        var previous = _captureDevice;
        var hadSaved = !string.IsNullOrEmpty(_settings.CaptureDeviceId);

        if (_captureDevices.Count == 0)
        {
            if (_captureDevice != null || _settings.CaptureDeviceId != null)
            {
                _settings.CaptureDeviceId = null;
                Persist();
            }

            _captureDevice = null;
            BtnCaptureDev.Content = "选择采集设备";
            UpdateCaptureFormatText();

            if (wasRunning)
            {
                _engine.Stop();
                ResetRuntimeState();
                _status.Text = "没有可用的采集设备；分发已停止，请重新开始。";
            }
            else if (_mode == 1)
            {
                SourceText.Text = "采集设备 · 未选择";
            }

            return;
        }

        // mac 的 refreshDevices：记住的设备还在就继续用；不在就退回系统默认输入。
        // 第一次启动没有存档时也选默认输入，而不是显示「未选择」。
        var saved = !string.IsNullOrEmpty(_settings.CaptureDeviceId)
            ? _captureDevices.FirstOrDefault(device => device.Id == _settings.CaptureDeviceId)
            : null;
        var candidate = saved
            ?? _captureDevices.FirstOrDefault(device => device.IsDefault)
            ?? _captureDevices[0];

        if (previous?.Id == candidate.Id)
        {
            BtnCaptureDev.Content = candidate.DisplayName;
            UpdateCaptureFormatText();

            if (_mode == 1 && !wasRunning)
            {
                SourceText.Text = candidate.DisplayName;
            }

            if (_settings.CaptureDeviceId != candidate.Id)
            {
                _settings.CaptureDeviceId = candidate.Id;
                Persist();
            }

            return;
        }

        _captureDevice = candidate;
        _settings.CaptureDeviceId = candidate.Id;
        BtnCaptureDev.Content = candidate.DisplayName;
        UpdateCaptureFormatText();

        if (wasRunning)
        {
            _engine.Stop();
            ResetRuntimeState();
            _status.Text = previous == null
                ? "采集设备已选择；分发已停止，请重新开始。"
                : "原采集设备不可用，已回退到默认输入；分发已停止，请重新开始。";
        }
        else if (_mode == 1)
        {
            SourceText.Text = candidate.DisplayName;

            if (previous != null)
            {
                _status.Text = "原采集设备不可用，已回退到默认输入：" + candidate.Name;
            }
            else if (hadSaved)
            {
                _status.Text = "已回退到默认输入：" + candidate.Name;
            }
        }

        Persist();
    }

    private void UpdateCaptureFormatText()
    {
        var format = _mode == 1 ? _captureDevice?.FormatText : null;
        CaptureFormatText.Text = format ?? string.Empty;
        CaptureFormatText.Visibility = string.IsNullOrEmpty(format)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void BtnPickFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要分发的音频文件",
            Filter = "音频文件|*.wav;*.mp3;*.aiff;*.aif;*.wma;*.m4a|所有文件|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            _filePath = dialog.FileName;
            _settings.LastFile = _filePath;
            BtnPickFile.Content = Path.GetFileName(_filePath);
            SourceText.Text = "本地文件 · " + Path.GetFileName(_filePath);
            Persist();
        }
    }

    // ── 采集范围 ───────────────────────────────────────────────

    private void BtnScope_Click(object sender, RoutedEventArgs e)
    {
        if (!ProcessLoopbackCapture.IsSupported)
        {
            MessageBox.Show(
                this,
                "按 App 采集需要 Windows 10 Build 20348 或更高版本。当前系统只支持「全部 App」。",
                "DuoCast",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var apps = ProcessAudio.ListApps();
        AppLog.Info("采集范围选择器：检测到 " + apps.Count + " 个有音频会话的 App。");

        var picker = new AppPickerWindow(
            apps,
            _settings.TapAppKeys,
            _settings.TapAppNames)
        {
            Owner = this
        };

        if (picker.ShowDialog() != true)
        {
            return;
        }

        if (picker.AllApps)
        {
            _settings.TapScope = TapScope.All;
            _settings.TapPids.Clear();
            _settings.TapProcessNames.Clear();
            _settings.TapAppKeys.Clear();
            _settings.TapAppNames.Clear();
        }
        else
        {
            _settings.TapScope = TapScope.Apps;
            _settings.TapAppKeys = picker.SelectedKeys.ToList();
            _settings.TapAppNames = picker.SelectedNames.ToList();
            _settings.TapPids = ProcessAudio.ResolvePids(_settings.TapAppKeys, _settings.TapAppNames).ToList();
            _settings.TapProcessNames = _settings.TapAppNames.ToList();
        }

        OnScopeChanged();
    }

    private void OnScopeChanged()
    {
        UpdateScopeButton();
        ApplyScopeToStatus();
        Persist();

        if (_engine.IsRunning)
        {
            _engine.Stop();
            ResetRuntimeState();
            _status.Text = "采集范围已改变，分发已停止。请重新开始。";
        }
    }

    private void UpdateScopeButton()
    {
        if (_settings.TapScope == TapScope.All)
        {
            BtnScope.Content = "采集：全部 App";
            return;
        }

        var count = _settings.TapAppKeys.Count > 0
            ? _settings.TapAppKeys.Count
            : _settings.TapPids.Count;

        BtnScope.Content = "采集：" + count + " 个 App";
    }

    private void ApplyScopeToStatus()
    {
        if (_mode == 0 && !_engine.IsRunning)
        {
            SourceText.Text = ScopeDescription();
        }
    }

    private string ScopeDescription()
    {
        if (_settings.TapScope == TapScope.All)
        {
            return "系统音频 · 全部 App";
        }

        var names = _settings.TapAppNames.Count > 0
            ? string.Join("、", _settings.TapAppNames.Take(3))
            : _settings.TapAppKeys.Count > 0
                ? string.Join("、", _settings.TapAppKeys.Take(3).Select(NameFromAppKey))
                : _settings.TapPids.Count + " 个进程";

        return "系统音频 · 仅 " + names;
    }

    private static string NameFromAppKey(string key)
    {
        var slash = key.LastIndexOfAny(new[] { '\\', '/' });
        return slash >= 0 && slash + 1 < key.Length ? key[(slash + 1)..] : key;
    }

    private static string? DescribeProcess(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.ProcessName + ".exe";
        }
        catch
        {
            return null;
        }
    }

    // ── 分发控制 ───────────────────────────────────────────────


    // ── 试用与激活（官方构建，Meteor Store MSL1 签名租约） ──────────

    private static LicenseSession CreateLicenseSession()
    {
        // 生产公钥内置在 SoftwareLicense.DefaultPublicKeyBase64（公钥不是密钥）；
        // 设备身份用 MachineGuid 的 SHA-256，换机/重装不会重置服务端试用记录。
        return new LicenseSession(
            new FileLicenseStore(),
            new SoftwareLicenseClient(),
            DeviceIdentity.GetDeviceId(),
            Environment.MachineName,
            SoftwareLicense.ResolvePublicKey());
    }

    private void BtnLicense_Click(object sender, RoutedEventArgs e) => OpenLicenseWindow();

    private void OpenLicenseWindow()
    {
        if (_licenseWindow != null)
        {
            _licenseWindow.Activate();
            return;
        }

        _licenseWindow = new LicenseWindow(_license, OnLicenseChanged) { Owner = this };
        _licenseWindow.Closed += (_, _) => _licenseWindow = null;
        _licenseWindow.Show();
    }

    private void OnLicenseChanged()
    {
        ApplyLicenseStatusToStatusBar();
    }

    /// <summary>
    /// 把授权状态写到状态栏：未配置公钥（开发/自建）或允许分发时保留就绪文案；
    /// 锁定/到期/需联网时显示授权提示。
    /// </summary>
    private void ApplyLicenseStatusToStatusBar(string? ready = null)
    {
        _licenseStatus = _license.Status;
        var status = _licenseStatus;
        if (status.State == LicenseStateKind.Unconfigured)
        {
            if (ready != null)
            {
                _status.Text = ready;
            }

            return;
        }

        _status.Text = status.Allowed && ready != null
            ? status.Message + " " + ready
            : status.Message;
    }

    /// <summary>启动时立刻做本地判定，再联网刷新/领试用；不阻塞窗口可交互。</summary>
    private void BeginLicenseStart()
    {
        _lastLicenseNetworkRefresh = DateTime.UtcNow;
        _licenseStartTask = _license.StartAsync();
        ObserveLicenseStartAsync(_licenseStartTask);
    }

    private async void ObserveLicenseStartAsync(Task<LicenseActionResult> task)
    {
        try
        {
            var result = await task;
            AppLog.Info("授权启动核验：" + result.Message);
            ApplyLicenseStatusToStatusBar(_readyText);
        }
        catch (Exception ex)
        {
            AppLog.Warn("授权启动核验失败：" + ex.Message);
        }
    }

    /// <summary>每 30 秒：重算有效期（到期即停分发）；每 6 小时（或未放行时 5 分钟）联网续验。</summary>
    private void OnLicenseTick()
    {
        var before = _licenseStatus;
        var now = _license.RefreshStatus();
        _licenseStatus = now;

        if (before.Allowed && !now.Allowed)
        {
            AppLog.Warn("授权已失效：" + now.Message);
            ApplyLicenseStatusToStatusBar();
            if (_engine.IsRunning)
            {
                _ = StopForLicenseAsync();
            }
            else
            {
                OpenLicenseWindow();
            }

            return;
        }

        var interval = now.State is LicenseStateKind.Trial or LicenseStateKind.Paid or LicenseStateKind.Unconfigured
            ? TimeSpan.FromHours(6)
            : TimeSpan.FromMinutes(5);
        if (_licenseRefreshInFlight || DateTime.UtcNow - _lastLicenseNetworkRefresh < interval)
        {
            return;
        }

        _licenseRefreshInFlight = true;
        _lastLicenseNetworkRefresh = DateTime.UtcNow;
        _ = RefreshLicenseInBackgroundAsync();
    }

    private async Task RefreshLicenseInBackgroundAsync()
    {
        try
        {
            var result = await _license.StartAsync();
            if (result.Ok)
            {
                AppLog.Info("授权续验成功：" + result.Status.Message);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("授权续验失败：" + ex.Message);
        }
        finally
        {
            _licenseRefreshInFlight = false;
            ApplyLicenseStatusToStatusBar(_licenseStatus.Allowed ? _readyText : null);
        }
    }

    private async Task StopForLicenseAsync()
    {
        await StopDistributionAsync("授权已到期或已失效，分发已停止。");
        ApplyLicenseStatusToStatusBar();
        OpenLicenseWindow();
    }

    private void BtnStart_Click(object sender, RoutedEventArgs e) => ToggleDistribution();

    private bool _starting;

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
            await StopDistributionAsync("已停止分发。");
            return;
        }

        await StartDistributionAsync();
    }

    /// <summary>停止分发并恢复中转端点。停止按钮与空闲自动停止共用这一条路径。</summary>
    private async Task StopDistributionAsync(string status)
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

        // 分发结束就把默认输出搬回用户原来那台设备，别让它一直停在中转端点。
        RestoreFromRelayEndpoint();

        _idleStop.Reset();
        _status.Text = status;
    }

    private async Task StartDistributionAsync()
    {
        if (_starting)
        {
            return;
        }

        // 试用/授权门：只挡开始分发，停止、设置与数据都不受影响；锁定后保留激活入口。
        // 首次启动（本地还没有租约）时启动核验可能还在路上，等它出结果再决定放不放行。
        if (!_licenseStatus.Allowed
            && _licenseStatus.State == LicenseStateKind.NeedsConnection
            && _licenseStartTask is { IsCompleted: false })
        {
            _status.Text = "正在确认授权…";
            try
            {
                await _licenseStartTask;
            }
            catch
            {
                // 核验异常按当前状态处理。
            }

            if (_starting)
            {
                return;
            }

            _licenseStatus = _license.RefreshStatus();
            ApplyLicenseStatusToStatusBar();
        }

        if (!_licenseStatus.Allowed)
        {
            _status.Text = _licenseStatus.Message;
            OpenLicenseWindow();
            return;
        }

        var deviceIds = _settings.Channels.Select(state => state.DeviceId).ToArray();

        if (deviceIds.All(string.IsNullOrEmpty))
        {
            _status.Text = "请先为至少一路输出选择设备。";
            return;
        }

        var bluetoothCount = deviceIds
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(DescribeDevice)
            .Count(Devices.LooksBluetooth);

        if (bluetoothCount >= 2)
        {
            var answer = MessageBox.Show(this,
                "两路以上都像是蓝牙端点。\n\n多数蓝牙控制器同一时刻只承载一路 A2DP 立体声流，" +
                "第二路很可能无声（即使日志显示已连接）。\n\n确定继续？",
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
            && _settings.TapAppKeys.Count == 0 && _settings.TapAppNames.Count == 0
            && _settings.TapPids.Count == 0 && _settings.TapProcessNames.Count == 0)
        {
            _status.Text = "采集范围是「选定 App」，但还没选。请点「采集」选好要采的 App，或改回「全部 App」。";
            return;
        }

        // 启动参数在 UI 线程一次性快照：后台只碰引擎，不读设置、不碰控件。
        var mode = _mode;
        var scope = _settings.TapScope;
        var savedPids = _settings.TapPids.ToArray();
        var savedNames = _settings.TapProcessNames.ToArray();
        var savedKeys = _settings.TapAppKeys.ToArray();
        var savedAppNames = _settings.TapAppNames.ToArray();
        var captureId = _captureDevice?.Id ?? _settings.CaptureDeviceId;
        var filePath = _filePath;
        var loopFile = _settings.LoopFile;

        _starting = true;
        SetBusyState(true, "正在连接输出设备…");

        // 配了「中转端点」就先把系统默认输出搬过去：播放器跟着默认走，
        // 声音不再落到要静默的那台设备上，而 DuoCast 采的正是中转端点。
        // 这一步不能靠用户手动改系统设置——实测几小时内就会被 Windows/驱动改回去。
        await SwitchToRelayEndpointAsync();

        // ── 回路闸门 ────────────────────────────────────────────────
        // 系统回环采的是「默认端点的混音」。如果某一路输出就指到这个端点，
        // DuoCast 播出去的声音会被自己采回来、再播出去：增益 < 1 时收敛到几倍音量
        // （削波失真），接近 1 时**啸叫**。实测现场是「响一下就没声」：
        // 啸叫触发了静音自检，自检把原输出静音，听起来就像被谁掐掉了。
        //
        // 而且 Windows 上没有 mac 的 mutedWhenTapped 等价物——实测静音会话后
        // 连回环数据一起变成 0（系统回环与进程回环都如此），所以「静音但仍采集」
        // 这条路是不通的。唯一安全的做法是：这一路直接不启动，并说清原因。
        var skippedByLoop = new List<int>();

        if (_mode == 0 && _settings.TapScope == TapScope.All)
        {
            var defaultEndpoint = _engine.GetDefaultRenderEndpoint();

            if (defaultEndpoint != null)
            {
                skippedByLoop = ApplySystemLoopGate(deviceIds, defaultEndpoint.Value.Id);
            }

            if (skippedByLoop.Count > 0 && deviceIds.All(string.IsNullOrEmpty))
            {
                _status.Text = "唯一的输出设备就是系统正在播放的那个设备，输出到它会形成回路啸叫，已阻止。"
                    + "请改用「选定 App」模式，或把播放器的输出设备改到另一个端点（如显示器 HDMI / 虚拟声卡）。";
                AppLog.Warn("启动被阻止：所有输出路都等于系统回环采集端点。");
                _starting = false;
                SetBusyState(false, null);
                return;
            }
        }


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
                            var pids = ResolveTapPids(savedPids, savedNames, savedKeys, savedAppNames);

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
                _status.Text = "端点初始化已超过 15 秒，可能被其他程序占用，仍在等待…";
            }

            await startTask;

            var startupFailures = _engine.StartupFailures;
            Array.Clear(_startupFailed, 0, _startupFailed.Length);

            foreach (var failure in startupFailures)
            {
                if (failure.Index >= 0 && failure.Index < _startupFailed.Length)
                {
                    _startupFailed[failure.Index] = true;
                }
            }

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

                if (skippedByLoop.Contains(i))
                {
                    // 这一路被回路闸门拦下了：必须让用户看到「为什么我选的设备没工作」。
                    _cards[i].SetStatus("已跳过 · 它就是系统正在播放的设备，输出到会啸叫", WarningBrush);
                }
                else if (startupFailures.FirstOrDefault(f => f.Index == i) is { } failure)
                {
                    // 单路失败不再把整场分发拖停；引擎已把它排进自动重连。
                    _cards[i].SetStatus("起步失败 · 自动重试中：" + failure.Reason, DangerBrush);
                }
                else if (channel.IsRunning)
                {
                    _cards[i].SetRunningStatus("已连接 · " + channel.DeviceName);
                }
                else
                {
                    _cards[i].SetStatus("空槽 · 不使用这一路", IdleTextBrush);
                }
            }

            SourceText.Text = _engine.SourceDescription;
            _status.Text = "正在分发：" + _engine.SourceDescription + " → "
                + deviceIds.Count(id => !string.IsNullOrEmpty(id)) + " 路输出。" + duplicateNote;

            if (startupFailures.Count > 0)
            {
                var detail = string.Join("；", startupFailures
                    .OrderBy(f => f.Index)
                    .Select(f => Labels[f.Index] + " " + f.Reason));

                _status.Text += " · 起步失败：" + detail + "（正在自动重试）";
                AppLog.Warn("起步失败：" + detail);
            }

            if (skippedByLoop.Count > 0)
            {
                var names = string.Join("、", skippedByLoop.Select(i => Labels[i]));

                _status.Text += " 已跳过 " + names + "：它就是系统回环的采集源，输出到它会形成回路啸叫。"
                    + "要让这台设备也出声，把播放器输出改到另一个端点（显示器 HDMI / 虚拟声卡），"
                    + "或改用「选定 App」模式。";

                AppLog.Warn("已跳过输出 " + names + "：与系统回环采集端点相同，避免回路啸叫。");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("启动失败（输入模式 " + _mode + "）：" + ex);
            DebugSay("启动失败：" + ex);
            _status.Text = (timedOut ? "等待过久，启动失败：" : "启动失败：") + ex.Message;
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

    /// <summary>
    /// 系统回环的回路闸门：把与采集端点相同的输出路置空，并返回被跳过的槽位。
    /// 手动开始和自动跟随必须共用这一份逻辑，否则跟随到某个输出设备时会自捕获。
    /// </summary>
    private static List<int> ApplySystemLoopGate(string?[] deviceIds, string? captureEndpointId)
    {
        var skipped = new List<int>();

        if (string.IsNullOrEmpty(captureEndpointId))
        {
            return skipped;
        }

        for (var i = 0; i < deviceIds.Length; i++)
        {
            if (deviceIds[i] == captureEndpointId)
            {
                skipped.Add(i);
                deviceIds[i] = null;
            }
        }

        return skipped;
    }

    /// <summary>
    /// 把系统默认输出搬到「中转端点」。没配中转端点时什么也不做。
    ///
    /// 为什么必须由程序来做：系统回环只能采默认端点，所以只要播放器还往扬声器播，
    /// 扬声器就必然出声（静音会连采集一起失掉，实测过）。手动把默认改到别的端点
    /// 在几小时内就会被 Windows/驱动改回去——用户看到的就是「静音又失效了」。
    /// </summary>
    private async Task SwitchToRelayEndpointAsync()
    {
        var relay = _settings.RelayDeviceId;

        if (string.IsNullOrEmpty(relay))
        {
            return;
        }

        var current = AudioEngine.QueryDefaultRenderEndpoint();

        if (current?.Id == relay)
        {
            return;   // 已经在中转端点上，不需要搬
        }

        if (!DefaultEndpoint.SetDefault(relay))
        {
            AppLog.Warn("切换到中转端点失败，本次分发会采当前默认设备（"
                + (current?.Name ?? "未知") + "）。");
            _relayPreviousDefault = null;
            return;
        }

        var previous = current ?? _defaultEndpointAtStartup;

        if (previous?.Id == relay)
        {
            previous = null;
        }

        _relayPreviousDefault = previous;
        _activeRelayDeviceId = relay;
        _settings.RelayPreviousDefaultId = previous?.Id;
        _settings.RelayPreviousDefaultName = previous?.Name;
        Persist();

        if (previous == null)
        {
            AppLog.Warn("切到了中转端点，但没能记下原默认输出；停止前请手动确认系统默认设备。");
        }
        AppLog.Info("分发前把默认输出搬到中转端点：「" + (current?.Name ?? "未知")
            + "」→「" + DescribeDevice(relay) + "」。停止或退出时会搬回去。");

        // 给系统一点时间让新默认真正生效，否则回环可能还挂在旧端点上。
        await Task.Delay(450);
    }

    /// <summary>把默认输出从中转端点搬回分发前的那台设备。</summary>
    private void RestoreFromRelayEndpoint()
    {
        var previous = _relayPreviousDefault;
        _relayPreviousDefault = null;
        var activeRelay = _activeRelayDeviceId;
        _activeRelayDeviceId = null;

        if (previous == null
            && !string.IsNullOrEmpty(_settings.RelayPreviousDefaultId))
        {
            previous = (_settings.RelayPreviousDefaultId, _settings.RelayPreviousDefaultName ?? "原默认设备");
        }

        // 没有“我们搬过”的记录就不要动系统默认：用户可能自己就把默认设成了中转端点。
        if (previous == null)
        {
            return;
        }

        var relay = activeRelay ?? _settings.RelayDeviceId;

        if (string.IsNullOrEmpty(relay))
        {
            ClearRelayRecovery();
            return;
        }

        var current = AudioEngine.QueryDefaultRenderEndpoint();

        // 只在默认仍然停在中转端点时才搬回：用户自己改到别处的，别覆盖他的选择。
        if (current == null || current.Value.Id != relay)
        {
            ClearRelayRecovery();
            return;
        }

        if (!string.IsNullOrEmpty(previous.Value.Id)
            && DefaultEndpoint.SetDefault(previous.Value.Id))
        {
            AppLog.Info("已把默认输出恢复为「" + previous.Value.Name + "」。");
            ClearRelayRecovery();
            return;
        }

        // 记账丢失或原设备已拔掉：退回第一路能出声的输出，再不行就任选一个非中转端点。
        var fallback = _settings.Channels
            .Where(channel => !string.IsNullOrEmpty(channel.DeviceId))
            .Select(channel => channel.DeviceId!)
            .FirstOrDefault(id => !string.Equals(id, relay, StringComparison.Ordinal));

        if (fallback != null && !DefaultEndpoint.SetDefault(fallback))
        {
            fallback = null;
        }

        if (fallback == null)
        {
            fallback = Devices.Render()
                .FirstOrDefault(device => !string.Equals(device.Id, relay, StringComparison.Ordinal))?.Id;
        }

        if (fallback != null && DefaultEndpoint.SetDefault(fallback))
        {
            AppLog.Info("已把默认输出从中转端点恢复到「" + DescribeDevice(fallback) + "」。");
        }
        else
        {
            AppLog.Warn("恢复默认输出失败，当前仍在" + DescribeDevice(relay)
                + "上。请在系统里手动选一个能出声的设备。");
        }

        ClearRelayRecovery();
    }

    /// <summary>
    /// 启动时处理上一次崩溃留下的中转端点记账。
    ///
    /// 正常停止/退出会走 <see cref="RestoreFromRelayEndpoint"/>；但进程被强杀时来不及，
    /// 系统默认会停在不出声的中转端点上。这里先看当前默认是不是中转端点，是就搬回去。
    /// </summary>
    private void RecoverRelayEndpointOnStartup()
    {
        var relay = _settings.RelayDeviceId;

        if (string.IsNullOrEmpty(relay))
        {
            ClearRelayRecovery();
            return;
        }

        var current = AudioEngine.QueryDefaultRenderEndpoint();

        if (current == null || current.Value.Id != relay)
        {
            // 默认已经不在中转端点：上次的记账已经没有用了，清掉避免下次误恢复。
            ClearRelayRecovery();
            return;
        }

        var previousId = _settings.RelayPreviousDefaultId;
        var previousName = _settings.RelayPreviousDefaultName ?? "原默认设备";

        // 没有“DuoCast 搬过去”的记账就不动：用户可能手动把默认设成了这个端点。
        if (string.IsNullOrEmpty(previousId))
        {
            return;
        }

        if (!string.Equals(previousId, relay, StringComparison.Ordinal)
            && DefaultEndpoint.SetDefault(previousId))
        {
            AppLog.Info("检测到上次未正常退出，已把默认输出从「" + current.Value.Name
                + "」恢复为「" + previousName + "」。");
            ClearRelayRecovery();
            return;
        }

        var fallback = _settings.Channels
            .Where(channel => !string.IsNullOrEmpty(channel.DeviceId))
            .Select(channel => channel.DeviceId!)
            .FirstOrDefault(id => !string.Equals(id, relay, StringComparison.Ordinal));

        if (fallback != null && DefaultEndpoint.SetDefault(fallback))
        {
            AppLog.Info("检测到上次未正常退出，已把默认输出从中转端点恢复到「"
                + DescribeDevice(fallback) + "」。");
        }
        else
        {
            AppLog.Warn("检测到默认输出仍停在已配置的中转端点，但找不到可恢复的设备；"
                + "请在系统里手动选一个能出声的输出。");
        }

        ClearRelayRecovery();
    }

    private void ClearRelayRecovery()
    {
        if (_settings.RelayPreviousDefaultId == null && _settings.RelayPreviousDefaultName == null)
        {
            return;
        }

        _settings.RelayPreviousDefaultId = null;
        _settings.RelayPreviousDefaultName = null;
        Persist();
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
            _status.Text = status;
        }
    }

    private static int[] ResolveTapPids(
        int[] savedPids,
        string[] savedNames,
        string[] savedKeys,
        string[] savedAppNames)
    {
        // 新版优先按 App 键/显示名恢复。PID 会被系统复用，不能把“还活着”当成
        // “还是同一个进程”；有稳定键时完全不碰旧 PID。
        if (savedKeys.Length > 0 || savedAppNames.Length > 0)
        {
            var resolved = ProcessAudio.ResolvePids(savedKeys, savedAppNames);

            if (resolved.Length > 0)
            {
                return resolved;
            }
        }

        // 只有旧配置的 PID/进程名时，至少校验 PID 仍对应保存的进程名；
        // 名字对不上就按名字重新找，避免 PID 复用后采到无关程序。
        var alive = savedPids
            .Where(pid =>
            {
                var currentName = DescribeProcess(pid);
                if (currentName == null)
                {
                    return false;
                }

                return savedNames.Length == 0
                    || savedNames.Contains(currentName, StringComparer.OrdinalIgnoreCase);
            })
            .ToArray();

        if (alive.Length > 0)
        {
            return alive;
        }

        return savedNames.Length > 0
            ? ProcessAudio.ResolvePids(savedNames)
            : Array.Empty<int>();
    }

    /// <summary>
    /// 规格 §3.8：某一路「流启动成功但设备从没来拉数据」时判为无数据流。
    /// 这比「流是否启动成功」可靠——蓝牙链路被系统挂起时 Play() 照样成功。
    ///
    /// 与 mac 版的 updateIOHealth 一致，这是**持续**判定而不是启动后查一次：
    /// 判据是渲染帧数是否还在增长，1.5 秒没动静才算挂起。
    /// </summary>
    private void ResetStarveTracking()
    {
        for (var i = 0; i < _starved.Length; i++)
        {
            _lastRendered[i] = -1;
            _lastFrameAt[i] = DateTime.Now;
            _starved[i] = false;
        }
    }

    private void UpdateChannelHealth()
    {
        var now = DateTime.Now;
        var starvedLabels = new List<string>();

        for (var i = 0; i < _cards.Count && i < _engine.Channels.Count; i++)
        {
            var channel = _engine.Channels[i];

            if (!channel.IsRunning)
            {
                // 重连过程中通道会短暂 Stop；不要在这里清掉 _starved，
                // 否则重开后帧数恢复时就不会把卡片从红色改回「已恢复」。
                continue;
            }

            var frames = channel.RenderedFrames;

            if (_startupFailed[i] && frames > 0 && !string.IsNullOrEmpty(channel.DeviceId))
            {
                // 自动重连已经真正把数据送起来了，卡片不能一直停在红色「起步失败」。
                // DeviceId 在 Start 末尾才写入，等它到位再改文案，避免抢在
                // 字段赋值前把设备名读成「(未选择)」。
                _startupFailed[i] = false;
                _cards[i].SetRunningStatus("已恢复 · " + channel.DeviceName);
                AppLog.Info("通道 " + Labels[i] + " 接入/起步失败后已自动恢复。");
            }

            if (frames != _lastRendered[i])
            {
                _lastRendered[i] = frames;
                _lastFrameAt[i] = now;

                if (_starved[i] && frames > 0)
                {
                    // 恢复也要说一声：否则卡片会一直红着，比不报警更误导。
                    // frames == 0 是重连后刚 Start 的瞬间，不能当成「已恢复」。
                    _starved[i] = false;
                    _cards[i].SetStarved(false, true);
                    _cards[i].SetRunningStatus("已恢复数据流 · " + channel.DeviceName);
                }

                continue;
            }

            if (_lastRendered[i] < 0)
            {
                _lastRendered[i] = frames;
                _lastFrameAt[i] = now;
                continue;
            }

            if (!_starved[i] && (now - _lastFrameAt[i]).TotalMilliseconds > 1500)
            {
                _starved[i] = true;
                _cards[i].SetStarved(true, true);
                starvedLabels.Add(Labels[i]);

                // 与 mac 0.2 一致：不仅报警，还把这一路送进自动重连状态机。
                // 蓝牙被系统挂起时流仍在跑但设备不拉数据，停掉再开更容易唤醒。
                _engine.RequestChannelRecovery(i);
            }
        }

        if (starvedLabels.Count > 0)
        {
            _status.Text = "输出 " + string.Join("、", starvedLabels) +
                              " 没有音频数据流：设备可能被系统挂起，换一路试试或重新插拔。";
        }
    }

    /// <summary>
    /// 空闲自动停止：连续 N 分钟没有音频就自己停下来。
    /// 典型场景是睡前戴着耳机、片尾放完人已经走了，分发却整夜占着几路输出。
    /// 默认关闭（0）；阈值只给 5 / 10 / 30 分钟，避免让人纠结「设几分钟合适」。
    /// </summary>
    private void UpdateIdleAutoStop()
    {
        // 正在停止时不要把计时器重新点着，等 StopDistributionAsync 收尾统一 Reset。
        if (_idleStopInProgress)
        {
            _idleStop.Reset();
            return;
        }

        if (!_idleStop.ShouldStop(_engine.PeakLevel, DateTime.UtcNow, _settings.IdleStopMinutes))
        {
            return;
        }

        _ = StopForIdleAsync(_settings.IdleStopMinutes);
    }

    private async Task StopForIdleAsync(int minutes)
    {
        if (_idleStopInProgress || !_engine.IsRunning)
        {
            return;
        }

        _idleStopInProgress = true;

        try
        {
            AppLog.Info("空闲 " + minutes + " 分钟无音频，自动停止分发。");
            await StopDistributionAsync("已连续 " + minutes + " 分钟没有音频，自动停止分发。");
        }
        catch (Exception ex)
        {
            AppLog.Warn("空闲自动停止失败：" + ex.Message);
        }
        finally
        {
            _idleStopInProgress = false;
        }
    }

    /// <summary>托盘首行摘要，与 mac 菜单栏的「运行中 · 2 路 · 全部 App」对齐。</summary>
    private string TraySummary()
    {
        var attached = _settings.Channels.Count(state => !string.IsNullOrEmpty(state.DeviceId));

        return "运行中 · " + attached + "/" + _settings.Channels.Count + " 路 · " + _engine.SourceDescription;
    }

    private void ResetRuntimeState()
    {
        _uiRunning = false;
        ResetStarveTracking();
        Array.Clear(_startupFailed, 0, _startupFailed.Length);
        ResetSilenceHint();

        BtnStart.Content = "开始分发";
        SetEngineState(false, "引擎待机");
        FormatText.Text = "—";
        ClockText.Text = "00:00";
        DriftText.Text = "漂移 —";

        foreach (var card in _cards)
        {
            card.ResetMetrics();
            var state = _settings.Channels[card.SlotIndex];
            card.SetStatus(state.DeviceId == null ? "空槽 · 未选择设备" : "已选择 · 未启动", IdleTextBrush);
        }

        _tray.SetRunning(false, "待机");
    }

    private void SetEngineState(bool running, string text)
    {
        EngineText.Text = text;
        EngineDot.Fill = running ? ReadyBrush : MutedBrush;
    }

    /// <summary>状态栏常驻显示当前快捷键（与 mac 版状态栏的「⌃⌥⌘D 切换」对齐）。</summary>
    private void UpdateHotKeyText()
    {
        var label = _settings.HotKeyLabel;

        HotKeyText.Text = string.IsNullOrEmpty(label) || label.StartsWith("(", StringComparison.Ordinal)
            ? "快捷键未注册"
            : label + " 切换";
    }

    /// <summary>状态栏常驻显示缓冲目标水位（与 mac 版状态栏的「缓冲 50 ms」对齐）。</summary>
    private void UpdateBufferText()
    {
        BufferText.Text = "缓冲 " + _settings.BufferMs + " ms";
    }

    /// <summary>
    /// 采集端「在跑但全是零」的提示（对应 mac 的 updatePermissionHint）。
    ///
    /// 为什么必须有：采集管线能建立、输出也一路绿灯，只是数据全是零，任何一层都不会报错；
    /// 用户看到的现状就是「软件说在分发，但耳机里没声音」，无从下手。
    /// mac 侧靠 3 秒静音计时把它点出来，Windows 侧原本完全没有这条检测。
    /// </summary>
    private void UpdateSilenceHint()
    {
        // 本地文件模式不提示：播不响是文件本身或通路的问题，页面上的「播放结束。」
        // 已经说清楚了，再叠一条静音提示只会互相打断。
        if (_mode == 2)
        {
            ResetSilenceHint();
            return;
        }

        if (_engine.SourceHasAudio)
        {
            // 一旦采到过真实信号就永久收起，避免用户暂停播放时反复弹条。
            ResetSilenceHint();
            return;
        }

        _silenceSince ??= DateTime.UtcNow;

        if ((DateTime.UtcNow - _silenceSince.Value).TotalSeconds < 3)
        {
            return;
        }

        var hint = _mode switch
        {
            1 => "已运行 3 秒，采集到的仍是数字静音。请确认这块采集设备没有被系统静音"
                + "（声音设置里该设备的音量不为 0），并且「设置 › 隐私和安全性 › 麦克风」里"
                + "已允许桌面应用访问麦克风。",
            _ when _settings.TapScope == TapScope.Apps
                => "已运行 3 秒，采到的仍是数字静音。选定的 App"
                + DescribeSelectedApps() + "当前没有音频活动，采不到声音。"
                + "请先让它播放，或把采集范围改回「全部 App」。",
            _ => "已运行 3 秒，采集到的仍是数字静音。系统声音模式采的是默认输出的混音，"
                + "请确认此刻确实有声音在播放，且播放器没有被静音、也没有切到独占模式。",
        };

        ShowHint(hint);
    }

    private string DescribeSelectedApps()
    {
        var names = _settings.TapAppNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Take(3)
            .ToList();

        if (names.Count == 0)
        {
            return string.Empty;
        }

        return "（" + string.Join("、", names)
            + (_settings.TapAppNames.Count > names.Count ? " 等" : string.Empty) + "）";
    }

    private void ShowHint(string text)
    {
        if (string.Equals(HintText.Text, text, StringComparison.Ordinal)
            && HintBar.Visibility == Visibility.Visible)
        {
            return;
        }

        HintText.Text = text;
        HintBar.Visibility = Visibility.Visible;
        AppLog.Warn("静音提示：" + text);
    }

    private void ResetSilenceHint()
    {
        _silenceSince = null;

        if (HintBar.Visibility != Visibility.Collapsed)
        {
            HintBar.Visibility = Visibility.Collapsed;
            HintText.Text = string.Empty;
        }
    }

    /// <summary>DUOCAST_DEBUG=1 时把诊断信息打到 stderr（命令行拉起时界面看不到）。</summary>
    private void DebugSay(string message)
    {
        if (!_debugMetrics)
        {
            return;
        }

        try
        {
            Console.Error.WriteLine("[debug] " + message);
            Console.Error.Flush();
        }
        catch
        {
            // 没有控制台时忽略。
        }
    }

    private void OnEngineStateChanged(AudioEngineState state)
    {
        // 状态事件可能来自 WASAPI 渲染线程或恢复任务，必须切回 UI 线程再碰 ViewModel。
        if (!Dispatcher.HasShutdownStarted)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_uiRunning && state == AudioEngineState.Reconnecting)
                {
                    _status.Text = "音频输出中断，正在自动重连…";
                }
                else if (_uiRunning && state == AudioEngineState.Degraded)
                {
                    _status.Text = "部分输出降级，正在尝试恢复…";
                }
                else if (_uiRunning && state == AudioEngineState.Faulted)
                {
                    _status.Text = "音频输出故障，自动重连失败，请检查设备后重新开始。";

                    for (var i = 0; i < _startupFailed.Length && i < _cards.Count; i++)
                    {
                        if (_startupFailed[i])
                        {
                            _cards[i].SetStatus("重连失败 · 请检查设备", DangerBrush);
                        }
                    }
                }
            });
        }
    }

    private void OnEngineLog(string message)
    {
        // 引擎日志一律落盘：托盘常驻程序出问题时，用户能给的就只有这份文件。
        AppLog.Info(message);

        // DUOCAST_DEBUG=1 时把引擎日志同时打到 stderr：
        // 用命令行拉起后，界面上的提示看不到，出问题时只能靠这一份。
        if (_debugMetrics)
        {
            try
            {
                Console.Error.WriteLine("[log] " + message);
                Console.Error.Flush();
            }
            catch
            {
                // 没有控制台时忽略。
            }
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            // 内部重启（开始/跟随）期间引擎会先 Stop 再 Start，日志里的「已停止」
            // 不是用户停止，不能用它复位 _uiRunning。_starting 会一直保持到重启完成。
            if (_starting)
            {
                return;
            }

            _status.Text = message;

            if (message.Contains("已停止", StringComparison.Ordinal) && _uiRunning && !_engine.IsRunning)
            {
                ResetRuntimeState();
            }
        }));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 显示器休眠（GUID_CONSOLE_DISPLAY_STATE → 0）只能通过窗口消息收到，必须等窗口句柄就绪后再挂。
        _power.AttachWindow(new WindowInteropHelper(this).Handle);
        AppLog.Info("显示器休眠监听 → " + (_power.IsDisplayStateRegistered ? "已注册" : "未注册"));
    }

    /// <summary>系统即将休眠 / 显示器已休眠 / 屏幕已锁定：与 mac stopForSystem 三类事件一一对应。</summary>
    private static string SystemStopLabel(SystemStopReason reason) => reason switch
    {
        SystemStopReason.Suspend => "系统即将休眠",
        SystemStopReason.DisplaySleep => "显示器已休眠",
        _ => "屏幕已锁定"
    };

    private async void OnSessionBlocked(SystemStopReason reason)
    {
        var label = SystemStopLabel(reason);
        AppLog.Info("system event: " + label + " (stopOnLock=" + _settings.StopOnLock + ", running=" + _engine.IsRunning + ")");

        if (!_settings.StopOnLock || !_engine.IsRunning || _systemStopInProgress)
        {
            return;
        }

        _systemStopInProgress = true;
        _status.Text = label + "，正在停止分发…";

        try
        {
            await Task.Run(() => _engine.Stop());
        }
        catch (Exception ex)
        {
            AppLog.Warn(label + "停止分发失败：" + ex.Message);
        }
        finally
        {
            _systemStopInProgress = false;
        }

        ResetRuntimeState();
        // 文案与 mac 一致；唤醒后不自动恢复。
        _status.Text = label + "，分发已停止。";
        AppLog.Info("auto stop: " + label);
    }

    /// <summary>
    /// 系统回环采的是「启动那一刻的默认输出端点」。默认设备之后被切走
    /// （蓝牙耳机断连、用户在系统托盘改了输出、插拔耳机）时，采集还挂在旧端点上，
    /// 表现就是**一直在跑、水位正常、但电平恒为 0**——用户只会说「没声音」。
    /// 这里每秒比对一次，发现默认端点变了就自动跟过去。
    /// </summary>
    private void FollowDefaultEndpointIfChanged()
    {
        if (!_uiRunning || !_engine.IsRunning)
        {
            return;
        }

        // 只有「系统音频回环」模式才有「默认输出」这个概念。
        if (_mode != 0 || _settings.TapScope != TapScope.All)
        {
            return;
        }

        if (DateTime.Now < _nextDefaultEndpointCheckAt)
        {
            return;
        }

        _nextDefaultEndpointCheckAt = DateTime.Now.AddSeconds(1);

        var capturedId = _engine.CurrentSystemCaptureDeviceId;

        if (string.IsNullOrEmpty(capturedId))
        {
            return;
        }

        // 查询放到后台：`GetDefaultAudioEndpoint` 是同步 COM，驱动慢的时候会阻塞近 1 秒，
        // 挂在 UI 线程上按秒查就是「界面一顿一顿」。这里只管发起，结果回 UI 处理。
        if (_checkingDefaultEndpoint)
        {
            return;
        }

        _checkingDefaultEndpoint = true;

        _ = Task.Run(() => AudioEngine.QueryDefaultRenderEndpoint())
            .ContinueWith(task =>
            {
                _checkingDefaultEndpoint = false;

                if (task.IsFaulted || task.IsCanceled)
                {
                    return;
                }

                var current = task.Result;

                if (current == null || current.Value.Id == capturedId)
                {
                    return;
                }

                if (!_engine.IsRunning || _starting)
                {
                    return;
                }

                // 中转模式：默认被改走（Windows 换设备、驱动重置、别的程序抢）就切回来。
                // 不切回去的话采集会跟到新设备上，那台设备立刻变成「原声 + 分发」双重出声，
                // 用户看到的就是「静音又失效了」——实测几小时内必然发生一次。
                var relay = _settings.RelayDeviceId;

                if (!string.IsNullOrEmpty(relay) && current.Value.Id != relay)
                {
                    if (DefaultEndpoint.SetDefault(relay))
                    {
                        AppLog.Warn("默认输出被改到「" + current.Value.Name
                            + "」，已切回中转端点「" + DescribeDevice(relay) + "」（否则它会重新出声）。");
                        return;
                    }

                    AppLog.Warn("默认输出被改到「" + current.Value.Name + "」，且切回中转端点失败，改为跟随采集。");
                }

                AppLog.Warn("默认输出已从「" + _engine.CurrentSystemCaptureName + "」切换到「"
                    + current.Value.Name + "」，自动跟随采集端点。");

                _status.Text = "默认输出已切到「" + current.Value.Name + "」，正在重新连接采集…";
                _ = FollowDefaultEndpointAsync(current.Value);
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// 啸叫保护：真正形成回路时，信号会在几百毫秒内冲到满幅并钉在那里。
    /// 即使配置出了意外（比如用虚拟声卡时路由没设对），也不能让它一直叫——
    /// 峰值贴满幅连续 2 秒就直接停分发，这比「让用户去点停止」可靠。
    /// </summary>
    private void GuardAgainstHowl()
    {
        if (!_uiRunning || !_engine.IsRunning || _starting)
        {
            _overloadSince = DateTime.MinValue;
            return;
        }

        var peak = _engine.PeakLevel;

        if (peak < 0.995f)
        {
            _overloadSince = DateTime.MinValue;
            return;
        }

        // 满幅不等于啸叫：合法的高增益/0 dBFS 素材也会贴满幅。
        // 只有当某一路输出确实指回系统回环采集端点时，才把持续满幅判为回路。
        if (!HasLoopRoute())
        {
            _overloadSince = DateTime.MinValue;
            return;
        }

        if (_overloadSince == DateTime.MinValue)
        {
            _overloadSince = DateTime.Now;
            return;
        }

        if ((DateTime.Now - _overloadSince).TotalSeconds < 2)
        {
            return;
        }

        _overloadSince = DateTime.MinValue;
        AppLog.Warn("峰值连续 2 秒贴满幅（" + peak.ToString("F3") + "），判定为回路啸叫，已停止分发。");
        _status.Text = "检测到持续满幅（疑似回路啸叫），已自动停止分发。请检查是否有输出路指向了正在采集的设备。";

        _ = Task.Run(() =>
        {
            try
            {
                _engine.Stop();
            }
            catch
            {
                // 停止失败也无所谓，下一次启动会重建。
            }
        });
    }

    /// <summary>当前是否有运行中的输出路指向系统回环采集端点。</summary>
    private bool HasLoopRoute()
    {
        var captureId = _engine.CurrentSystemCaptureDeviceId;

        if (string.IsNullOrEmpty(captureId))
        {
            return false;
        }

        return _engine.Channels.Any(channel =>
            channel.IsRunning
            && !string.IsNullOrEmpty(channel.DeviceId)
            && channel.DeviceId == captureId);
    }

    private async Task FollowDefaultEndpointAsync((string Id, string Name) endpoint)
    {
        if (_starting)
        {
            return;
        }

        _starting = true;

        try
        {
            var deviceIds = _settings.Channels.Select(state => state.DeviceId).ToArray();
            var skippedByLoop = ApplySystemLoopGate(deviceIds, endpoint.Id);

            if (skippedByLoop.Count > 0 && deviceIds.All(string.IsNullOrEmpty))
            {
                // 新默认端点本身就是所有输出路：继续跟随只会自捕获。
                await Task.Run(() => _engine.Stop());

                var names = string.Join("、", skippedByLoop.Select(i => Labels[i]));
                _status.Text = "默认输出已切到分发目标本身（" + names
                    + "），为避免回路啸叫，已停止分发。请改用「选定 App」模式，或把播放器输出改到另一个端点。";
                AppLog.Warn("跟随被阻止：新默认端点就是全部输出路，已停止分发。");
                ResetRuntimeState();
                return;
            }

            await Task.Run(() => _engine.StartSystem(deviceIds));

            SourceText.Text = _engine.SourceDescription;
            _status.Text = "已跟随默认输出：" + _engine.SourceDescription;

            if (skippedByLoop.Count > 0)
            {
                var names = string.Join("、", skippedByLoop.Select(i => Labels[i]));
                _status.Text += " · 已跳过 " + names + "：与采集端点是同一设备";
                AppLog.Warn("跟随默认输出时跳过 " + names + "：与系统回环采集端点相同，避免回路啸叫。");
            }

            AppLog.Info("已跟随默认输出，当前采集：" + _engine.SourceDescription);
        }
        catch (Exception ex)
        {
            AppLog.Warn("跟随默认输出失败：" + ex.Message);
            _status.Text = "跟随默认输出失败：" + ex.Message;
            ResetRuntimeState();
        }
        finally
        {
            _starting = false;
            SetBusyState(false, null);
        }
    }

    // ── 定时刷新 ───────────────────────────────────────────────

    private void OnTick()
    {
        // 界面线程卡顿探针：_timer 是 50 ms 的 DispatcherTimer，正常情况下间隔稳定。
        // 一旦某次 tick 晚了半秒以上，说明 UI 线程被同步 IO / COM / 设备初始化挡住了——
        // 这正是「窗口还在但一片黑、点不动」的成因。落盘后下次有据可查。
        var tickNow = DateTime.Now;
        var gap = (tickNow - _lastTickAt).TotalMilliseconds;
        _lastTickAt = tickNow;

        // 启动头几秒会叠着「加载设置 + 建卡片 + 首次渲染」，本来就会慢，
        // 那不是卡顿，别拿它污染日志（否则真正的卡顿会被淹没）。
        if (gap > 800 && gap < 60000 && (tickNow - _createdAt).TotalSeconds > 5)
        {
            AppLog.Warn("界面线程卡顿 " + gap.ToString("F0") + " ms"
                + (_uiRunning ? "（分发中）" : "（待机）"));
        }

        // 引擎正在重建（用户点了开始/停止，或下面在跟随默认设备）时，通道对象可能刚被
        // 释放又重建，这一拍不刷新，免得读到半截状态。
        //
        // 必须先判断 _starting：自动跟随重启时，引擎会短暂 Stop() 再 Start()，
        // 如果先命中「_uiRunning && !IsRunning」，就会把正常的内部重启当成
        // 用户停止，清掉 _uiRunning，随后 FollowDefaultEndpointIfChanged 永远不再运行。
        if (_starting)
        {
            return;
        }

        if (_uiRunning && !_engine.IsRunning)
        {
            ResetRuntimeState();

            // 与 mac 0.2 的 engine.onStopped 对齐：文件正常播完只说「播放结束。」，
            // 不能并到「设备异常」里——那会把一次正常收尾说成硬件故障。
            _status.Text = _engine.EndedNaturally
                ? "播放结束。"
                : "分发已停止：输入源结束或设备异常，请检查后重新开始。";
            return;
        }

        FollowDefaultEndpointIfChanged();
        GuardAgainstHowl();

        for (var i = 0; i < _cards.Count && i < _engine.Channels.Count; i++)
        {
            var channel = _engine.Channels[i];

            _cards[i].UpdateMetrics(
                channel.PeakLevel,
                channel.UnderrunMs,
                channel.CorrectionPpm,
                channel.IsRunning,
                _settings.DriftCompensation);
        }

        if (_engine.IsRunning)
        {
            ClockText.Text = (DateTime.Now - _startedAt).ToString(@"hh\:mm\:ss");

            DriftText.Text = _settings.DriftCompensation
                ? "漂移 " + string.Join(" ", _engine.Channels.Select((channel, index) =>
                    Labels[index] + " " + ChannelCard.FormatPpm(channel.CorrectionPpm)))
                : "漂移补偿已关闭";

            UpdateMuteBadge();
            UpdateChannelHealth();
            UpdateIdleAutoStop();
            UpdateSilenceHint();

            // 托盘文字不会自己跟着状态变，2 秒刷一次够用（改得太勤 Windows 会重绘图标）。
            if (DateTime.UtcNow >= _nextTraySummaryAt)
            {
                _nextTraySummaryAt = DateTime.UtcNow.AddSeconds(2);
                _tray.SetStatus(TraySummary());
            }

            EmitDebugMetrics();
        }
    }

    /// <summary>
    /// 规格 §5.1：Windows 回环采集不会「采集即静音」，原声会照旧从原设备出来。
    /// 方案 A 用会话静音兜底，但实测多数声卡上「静音会话」会连回环采集一起静音，
    /// 这时必须让用户一直看得见——否则他自己面对的是「三个设备都在响」或「全都安静」。
    /// 状态栏那行日志会被后续消息覆盖，所以这里做成常驻标记。
    /// </summary>
    private void UpdateMuteBadge()
    {
        if (_mode != 0)
        {
            return;
        }

        if (_engine.IsOriginalMuteUnavailable)
        {
            SourceText.Text = _engine.SourceDescription + " · 原输出未能静音（主设备会同时出声）";
        }
        else if (_engine.IsOriginalMuted)
        {
            SourceText.Text = _engine.SourceDescription + " · 原输出已静音";
        }
        else
        {
            SourceText.Text = _engine.SourceDescription;
        }
    }

    /// <summary>
    /// 与 mac 版同格式的一行指标：
    /// <c>metrics peak A 0.3196 B 0.1771 | underrun A 0.0 B 0.0 ms | drift A +116 B +20 ppm</c>
    /// </summary>
    private void EmitDebugMetrics()
    {
        if (!_debugMetrics || DateTime.UtcNow < _nextMetricsAt)
        {
            return;
        }

        _nextMetricsAt = DateTime.UtcNow.AddSeconds(1);

        var channels = _engine.Channels;

        var peaks = string.Join(" ", channels.Select((channel, index) =>
            Labels[index] + " " + channel.PeakLevel.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture)));

        var underruns = string.Join(" ", channels.Select((channel, index) =>
            Labels[index] + " " + channel.UnderrunMs.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)));

        var drifts = string.Join(" ", channels.Select((channel, index) =>
            Labels[index] + " " + ChannelCard.FormatPpm(channel.CorrectionPpm)));

        var levels = string.Join(" ", channels.Select((channel, index) =>
            Labels[index] + " " + channel.BufferedMs.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)));

        try
        {
            Console.Error.WriteLine("metrics peak " + peaks + " | underrun " + underruns + " ms | drift " + drifts
                + " | buffered " + levels + " / " + _engine.QueueTargetMs + " ms"
                + " | mute " + (_engine.IsOriginalMuteUnavailable ? "unavailable" : _engine.IsOriginalMuted ? "on" : "off"));
            Console.Error.Flush();
        }
        catch
        {
            // 没有控制台时写不出去，不影响分发。
        }
    }

    // ── 设备刷新 / 输出自检 / 循环 ─────────────────────────────

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshDevicesAsync(false);
        _status.Text = "正在刷新设备列表…";
    }

    private void UpdateLoopButton()
    {
        BtnLoop.Content = _settings.LoopFile ? "循环：开" : "循环：关";
        StyleSegment(BtnLoop, _settings.LoopFile);
    }

    private void BtnLoop_Click(object sender, RoutedEventArgs e)
    {
        _settings.LoopFile = !_settings.LoopFile;
        UpdateLoopButton();
        Persist();

        _status.Text = _settings.LoopFile
            ? "文件播完后会从头循环（下一轮分发生效）。"
            : "文件播完后停止分发（下一轮分发生效）。";
    }

    /// <summary>
    /// 输出自检（与 mac 版标题栏按钮等价）：跑一轮「设备到底会不会来拉数据」。
    /// 界面上有了这个入口，用户不必去命令行敲 --probe-outputs 才能回答「界面在跑、耳机没声」。
    /// </summary>
    private void BtnProbe_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsRunning)
        {
            _status.Text = "请先停止分发，再运行输出自检。";
            return;
        }

        var targets = new List<(string Label, DeviceEntry Device)>();

        for (var i = 0; i < _settings.Channels.Count && i < Labels.Length; i++)
        {
            var id = _settings.Channels[i].DeviceId;

            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var device = _renderDevices.FirstOrDefault(item => item.Id == id);

            if (device != null)
            {
                targets.Add((Labels[i], device));
            }
        }

        if (targets.Count == 0)
        {
            _status.Text = "请先为至少一路选择输出设备，再运行自检。";
            return;
        }

        BtnProbe.IsEnabled = false;
        _status.Text = "正在自检输出端点…";

        var devices = targets.Select(item => item.Device).ToList();

        Task.Run(() =>
        {
            var single = Probe.MeasureSelected(devices, 0.8);

            // 多路时再同时开一次：「单独都正常、同时只有一路出声」是蓝牙最常见的表现，
            // 只做单测会把这台机器的真实上限报成「全部正常」。
            var together = devices.Count > 1 ? Probe.MeasureTogether(devices, 1.2) : null;

            return (Single: single, Together: together);
        }).ContinueWith(task =>
        {
            BtnProbe.IsEnabled = true;

            if (task.IsFaulted)
            {
                _status.Text = "输出自检失败。";
                MessageBox.Show(this, "自检失败：" + task.Exception?.GetBaseException().Message,
                    "输出自检", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var (single, together) = task.Result;
            var lines = new List<string>();

            for (var i = 0; i < single.Count; i++)
            {
                lines.Add(targets[i].Label + "  " + single[i].Name);
                lines.Add("    " + DescribeProbe(single[i]));
            }

            if (together != null)
            {
                lines.Add(string.Empty);
                lines.Add("同时打开（1.2 s）：");

                for (var i = 0; i < together.Count; i++)
                {
                    var note = single[i].Ok && !together[i].Ok ? "（单独正常、同时无声）" : string.Empty;
                    lines.Add("    " + targets[i].Label + " " +
                              (together[i].Ok ? "✓ " + together[i].Frames + " 帧" : "✗ 无数据流") + note);
                }
            }

            if (single.Any(item => !item.Ok) || (together != null && together.Any(item => !item.Ok)))
            {
                lines.Add(string.Empty);
                lines.Add("端点没有数据流：检查线是否插好、是否被其他程序独占、采样率是否可用。");
                lines.Add("两路蓝牙通常只有一路能出声——多数蓝牙控制器同一时刻只承载一路 A2DP 立体声流。");
            }

            _status.Text = "输出自检完成。";
            MessageBox.Show(this, string.Join(Environment.NewLine, lines),
                "输出自检", MessageBoxButton.OK, MessageBoxImage.Information);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static string DescribeProbe(ProbeResult result)
    {
        if (result.Error != null)
        {
            return "✗ 打开失败 · " + result.Error;
        }

        return result.Ok ? "✓ 有数据流 · " + result.Frames + " 帧" : "✗ 无数据流 · 0 帧";
    }

    // ── 高级设置 / 均衡器 ──────────────────────────────────────

    private void BtnEq_Click(object sender, RoutedEventArgs e)
    {
        if (_equalizer != null)
        {
            _equalizer.Activate();
            return;
        }

        _equalizer = new EqualizerWindow(_engine, _settings, OnEqChanged)
        {
            Owner = this
        };

        _equalizer.Closed += (_, _) => _equalizer = null;
        _equalizer.Show();
    }

    private void OnEqChanged()
    {
        foreach (var state in _settings.Channels)
        {
            if (state.DeviceId != null && _settings.Devices.TryGetValue(state.DeviceId, out var memory))
            {
                var slot = _settings.Channels.IndexOf(state);
                memory.Eq = _engine.Channels[slot].Equalizer.GetGains();
            }
        }

        ScheduleSave();
    }

    private void OnEqEnabledChanged(bool enabled)
    {
        _settings.EqEnabled = enabled;
        _engine.EqEnabled = enabled;
        Persist();
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_engine, _settings, OnBufferChanged, OnDriftChanged, OnEqEnabledChanged)
        {
            Owner = this
        };

        // 热键冲突时保持原组合并提示：先撤掉旧的，注册失败再装回去。
        _settingsWindow.TryRegisterHotKey = (modifiers, key) =>
        {
            var previousModifiers = _settings.HotKeyModifiers;
            var previousKey = _settings.HotKeyKey;

            _hotKey.Unregister();

            if (_hotKey.Register(modifiers, key))
            {
                return null;
            }

            _hotKey.Register(previousModifiers, previousKey);
            return "该组合已被其他程序占用";
        };

        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            UpdateHotKeyText();
        };
        _settingsWindow.Show();
    }

    private void OnBufferChanged(int milliseconds)
    {
        _settings.BufferMs = milliseconds;
        _engine.QueueTargetMs = milliseconds;
        UpdateBufferText();

        _status.Text = _engine.IsRunning
            ? "缓冲水位目标已设为 " + milliseconds + " ms，正在按新水位重新预灌（不重建输出流）。"
            : "缓冲水位目标已设为 " + milliseconds + " ms。";

        Persist();
    }

    private void OnDriftChanged(bool enabled)
    {
        _settings.DriftCompensation = enabled;
        _engine.DriftCompensation = enabled;

        _status.Text = enabled
            ? "已开启 ASRC 漂移补偿。"
            : "已关闭 ASRC 漂移补偿：两块声卡时钟不同源时，长时间播放会一路快一路慢。";

        Persist();
    }

    // ── 常驻 ───────────────────────────────────────────────────

    /// <summary>
    /// 开机自启入口：窗口已经 Show 过（Loaded 会正常跑），这里只把它收进托盘。
    /// 保留托盘图标，用户双击就能恢复，不需要在登录时抢焦点。
    /// </summary>
    public void HideToTray()
    {
        ShowInTaskbar = false;
        WindowState = WindowState.Minimized;
        Hide();
        _tray.SetStatus("已在托盘启动，双击托盘图标打开控制面板");
    }

    private void RestoreWindow()
    {
        ShowInTaskbar = true;
        Show();

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void ExitApplication()
    {
        _exitRequested = true;
        Close();
    }

    /// <summary>
    /// 退出时把系统默认输出从「分发用的中转端点」挪回一个能听的设备。
    ///
    /// 为什么需要：要让「扬声器不出声」就得把默认设备指到一个不出声的中转端点
    /// （显示器 HDMI / 虚拟声卡）。用户关掉程序后，默认还停在那儿，就会出现
    /// 「软件关了、耳机一点声音都没有」——看起来像被程序搞坏了。
    ///
    /// 规则很简单：**只在当前默认仍然是我们采集的那个端点时才动手**，
    /// 目标是第一路输出设备（那本来就是用户想听的）。
    /// 用户自己切到别处的，一律不碰。
    /// </summary>
    private void RestoreDefaultEndpointOnExit()
    {
        var captured = _engine.LastSystemCaptureDeviceId;

        if (string.IsNullOrEmpty(captured))
        {
            return;
        }

        var current = AudioEngine.QueryDefaultRenderEndpoint();

        if (current == null || current.Value.Id != captured)
        {
            return;   // 默认已经不在采集端点上了，用户自己选的，别动
        }

        // 优先回到程序启动时的默认设备，而不是第一路输出。
        // 第一路可能是 Steam/VB-Cable 这类虚拟端点：退出后把默认切过去，
        // 用户会以为「关掉 DuoCast 后电脑没声音了」。启动默认才是用户原本在用的设备。
        var target = _defaultEndpointAtStartup?.Id;
        var targetName = _defaultEndpointAtStartup?.Name;

        if (target == null || target == captured)
        {
            // 没有启动快照，或启动默认本来就是采集端点：不要凭猜测改系统默认。
            return;
        }

        if (DefaultEndpoint.SetDefault(target))
        {
            AppLog.Info("退出时把默认输出从「" + current.Value.Name + "」恢复到启动时的「" + targetName
                + "」。");
        }
        else
        {
            AppLog.Warn("退出时没能把默认输出从「" + current.Value.Name
                + "」切走，请在系统里手动选一个能出声的设备。");
        }
    }

    /// <summary>托盘菜单「打开日志文件夹」：直接定位到当天的日志文件。</summary>
    private void OpenLogFolder()
    {
        try
        {
            var directory = AppLog.Directory;

            if (string.IsNullOrEmpty(directory) || !System.IO.Directory.Exists(directory))
            {
                _status.Text = "日志目录不可用（磁盘只读或权限不足）。";
                return;
            }

            var today = System.IO.Path.Combine(
                directory,
                "duocast-" + DateTime.Now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".log");

            // 有今天的日志就选中它，没有就只打开目录。
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = System.IO.File.Exists(today) ? today : directory,
                UseShellExecute = true
            });

            _status.Text = "已打开日志目录：" + directory;
        }
        catch (Exception ex)
        {
            _status.Text = "打开日志目录失败：" + ex.Message;
        }
    }

    private bool _exitRequested;

    /// <summary>
    /// 便携版被移动到新目录后，HKCU\...\Run 里仍是旧路径。设置开启时每次启动
    /// 重写一遍，用户不需要重新勾一次；失败只记日志，不阻止程序启动。
    /// </summary>
    private void RepairStartupRegistration()
    {
        if (!_settings.StartWithWindows)
        {
            return;
        }

        if (!StartupRegistration.TryApply(true, StartupRegistration.ResolveExecutablePath(), out var error))
        {
            AppLog.Warn("修复开机自启失败：" + error);
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 规格 §3.7：关窗口不退出进程，窗口只是控制面板。
        if (!_exitRequested)
        {
            e.Cancel = true;
            Hide();
            _tray.SetStatus("控制面板已隐藏，双击托盘图标恢复");
            return;
        }

        _timer.Stop();
        _saveTimer.Stop();
        _licenseTimer?.Stop();

        _settingsWindow?.Close();
        _equalizer?.Close();

        Persist();
        _engine.Dispose();

        // 先按「中转端点」的记账搬回去，再走兜底那一步（两者互斥，先恢复更准）。
        RestoreFromRelayEndpoint();
        RestoreDefaultEndpointOnExit();

        _watcher.Dispose();
        _hotKey.Dispose();
        _power.Dispose();
        _tray.Dispose();

        base.OnClosing(e);
    }

    private ContextMenu CreateMenu()
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1A, 0x17)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xDD, 0xD5)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        };

        // 不能用 ItemContainerStyle：它会被无条件套到每个容器上，包括 Separator，
        // 而 Separator 不是 MenuItem，WPF 会直接抛
        // 「用于类型“MenuItem”的样式不能应用于类型“Separator”」。
        // 改成按类型的隐式样式：只对 MenuItem 生效。
        menu.Resources.Add(typeof(MenuItem), FindResource("DarkMenuItem"));

        return menu;
    }

    /// <summary>分隔线显式套样式：隐式样式对直接加入的 Separator 不保证生效（实测 Height 仍是 NaN）。</summary>
    private Separator NewSeparator() => new() { Style = (Style)FindResource("DarkSeparator") };

    // ── 持久化 ─────────────────────────────────────────────────

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Persist()
    {
        try
        {
            _settings.ChannelCount = _settings.Channels.Count;
            SettingsStore.Save(_settings);
        }
        catch
        {
            // 存不上不影响分发。
        }
    }
}
