using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DuoCast.Audio;
using DuoCast.Platform;

namespace DuoCast;

/// <summary>中转端点下拉项。Id 为 null 表示不启用。</summary>
public sealed class RelayChoice
{
    public RelayChoice(string? id, string name)
    {
        Id = id;
        Name = name;
    }

    public string? Id { get; }

    public string Name { get; }

    public override string ToString() => Id == null ? Name : Name + "  ·  " + Id[..Math.Min(18, Id.Length)];
}

/// <summary>
/// 高级设置面板。
/// 承载「分发过程中也可能想改」的全局项：渲染缓冲、ASRC 漂移补偿、EQ 总开关、
/// 锁屏行为、全局快捷键，以及每路的实时读数（水位 / 欠载 / 漂移 / 已渲染帧）。
/// 所有改动立即回调给 MainWindow 并下发到引擎，没有「保存」概念。
/// </summary>
public partial class SettingsWindow : Window
{
    private static readonly Brush ActiveSegBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x27, 0x24));
    private static readonly Brush IdleSegBrush = Brushes.Transparent;
    private static readonly Brush ActiveTextBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
    private static readonly Brush IdleTextBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x85, 0x7F));
    private static readonly Brush OnBrush = new SolidColorBrush(Color.FromRgb(0x7D, 0xD9, 0xA6));
    private static readonly Brush QuietBrush = new SolidColorBrush(Color.FromRgb(0xC9, 0xC3, 0xBA));
    private static readonly Brush ValueBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xDD, 0xD5));
    private static readonly Brush WarningGold = new SolidColorBrush(Color.FromRgb(0xE8, 0xC2, 0x68));
    private static readonly Brush ActiveBorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private static readonly Brush IdleBorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] Labels = { "A", "B", "C" };

    private readonly AudioEngine _engine;
    private readonly AppSettings _settings;
    private readonly Action<int> _bufferChanged;
    private readonly Action<bool> _driftChanged;
    private readonly Action<bool> _eqChanged;
    private readonly DispatcherTimer _timer;

    private readonly TextBlock[] _readouts = new TextBlock[AudioEngine.MaxChannels];

    private bool _drift;
    private bool _eq;
    private bool _lock;
    private bool _capturingHotKey;
    private bool _loadingRelay;
    private string? _startupError;

    public SettingsWindow(
        AudioEngine engine,
        AppSettings settings,
        Action<int> bufferChanged,
        Action<bool> driftChanged,
        Action<bool> eqChanged)
    {
        InitializeComponent();

        _engine = engine;
        _settings = settings;
        _bufferChanged = bufferChanged;
        _driftChanged = driftChanged;
        _eqChanged = eqChanged;

        _drift = settings.DriftCompensation;
        _eq = settings.EqEnabled;
        _lock = settings.StopOnLock;

        BuildReadouts();
        LoadRelayDevices();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => UpdateLiveReadout();
        _timer.Start();

        PreviewKeyDown += (_, e) =>
        {
            if (_capturingHotKey)
            {
                CaptureHotKey(e);
                return;
            }

            if (e.Key == Key.Escape)
            {
                Close();
            }
        };

        HotKeyText.Text = settings.HotKeyLabel;
        PathText.Text = SettingsStore.FilePath;
        HotKeyHint.Text = "默认 Ctrl+Alt+Shift+D。Ctrl+Alt+D 在中文输入法、浏览器里都可能被抢走，所以默认用三键组合。";

        ApplyVisualState();
        UpdateLiveReadout();
    }

    /// <summary>由 MainWindow 注入：尝试注册新组合，返回 null 表示成功，否则返回失败原因。</summary>
    public Func<uint, uint, string?>? TryRegisterHotKey { get; set; }

    private void BuildReadouts()
    {
        for (var i = 0; i < _engine.ChannelCount; i++)
        {
            var label = new TextBlock
            {
                Text = "通道 " + Labels[i],
                Foreground = ValueBrush,
                FontSize = 10.5,
                Width = 54
            };

            var readout = new TextBlock
            {
                Text = "—",
                Foreground = IdleTextBrush,
                FontSize = 10.5,
                FontFamily = new FontFamily("Consolas")
            };

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(2, 0, 0, 6)
            };

            row.Children.Add(label);
            row.Children.Add(readout);

            ReadoutHost.Children.Add(row);
            _readouts[i] = readout;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标已在拖动开始前释放，忽略。
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void BufferSeg_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, NumberStyles.Integer, Inv, out var ms))
        {
            return;
        }

        if (ms == _settings.BufferMs)
        {
            return;
        }

        _settings.BufferMs = ms;
        ApplyVisualState();
        _bufferChanged?.Invoke(ms);
    }

    private void BtnDrift_Click(object sender, RoutedEventArgs e)
    {
        _drift = !_drift;
        _settings.DriftCompensation = _drift;
        ApplyVisualState();
        _driftChanged?.Invoke(_drift);
    }

    private void BtnEq_Click(object sender, RoutedEventArgs e)
    {
        _eq = !_eq;
        _settings.EqEnabled = _eq;
        ApplyVisualState();
        _eqChanged?.Invoke(_eq);
    }

    private void BtnLock_Click(object sender, RoutedEventArgs e)
    {
        _lock = !_lock;
        _settings.StopOnLock = _lock;
        ApplyVisualState();
    }

    private void BtnStartup_Click(object sender, RoutedEventArgs e)
    {
        var next = !_settings.StartWithWindows;
        _startupError = null;

        if (!StartupRegistration.TryApply(next, StartupRegistration.ResolveExecutablePath(), out var error))
        {
            _startupError = string.IsNullOrWhiteSpace(error) ? "写入启动项失败。" : error;
            ApplyVisualState();
            return;
        }

        _settings.StartWithWindows = next;
        SettingsStore.Save(_settings);
        ApplyVisualState();
    }

    private void IdleSeg_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, NumberStyles.Integer, Inv, out var minutes))
        {
            return;
        }

        if (minutes == _settings.IdleStopMinutes)
        {
            return;
        }

        _settings.IdleStopMinutes = minutes;
        SettingsStore.Save(_settings);
        ApplyVisualState();
    }

    private void BtnHotKey_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotKey = !_capturingHotKey;
        BtnHotKey.Content = _capturingHotKey ? "按键…" : "重设";
        HotKeyHint.Text = _capturingHotKey
            ? "现在按下想要的组合键（必须含 Ctrl / Alt / Shift 中至少一个）。Esc 取消。"
            : "默认 Ctrl+Alt+Shift+D。";

        if (!_capturingHotKey)
        {
            HotKeyText.Text = _settings.HotKeyLabel;
        }
    }

    private void CaptureHotKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _capturingHotKey = false;
            BtnHotKey.Content = "重设";
            HotKeyText.Text = _settings.HotKeyLabel;
            HotKeyHint.Text = "已取消。";
            e.Handled = true;
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        var modifiers = Keyboard.Modifiers;
        uint flags = 0;

        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            flags |= HotKeys.ModControl;
        }

        if (modifiers.HasFlag(ModifierKeys.Alt))
        {
            flags |= HotKeys.ModAlt;
        }

        if (modifiers.HasFlag(ModifierKeys.Shift))
        {
            flags |= HotKeys.ModShift;
        }

        if (modifiers.HasFlag(ModifierKeys.Windows))
        {
            flags |= HotKeys.ModWin;
        }

        if (flags == 0)
        {
            HotKeyHint.Text = "组合键里至少要有一个修饰键（Ctrl / Alt / Shift / Win）。";
            e.Handled = true;
            return;
        }

        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        var label = HotKeys.Format(flags, vk);
        var error = TryRegisterHotKey?.Invoke(flags, vk);

        if (error != null)
        {
            // 冲突时保持原组合并提示（规格 §3.7）。
            HotKeyText.Text = _settings.HotKeyLabel;
            HotKeyHint.Text = "注册失败：" + error + "，已保留原组合 " + _settings.HotKeyLabel + "。";
        }
        else
        {
            _settings.HotKeyModifiers = flags;
            _settings.HotKeyKey = vk;
            _settings.HotKeyLabel = label;
            HotKeyText.Text = label;
            HotKeyHint.Text = "已生效：" + label + "（任何 App 在前台都有效）。";
        }

        _capturingHotKey = false;
        BtnHotKey.Content = "重设";
        e.Handled = true;
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsStore.FilePath);

            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                Process.Start("explorer.exe", directory);
            }
        }
        catch (Exception ex)
        {
            PathText.Text = "打开失败：" + ex.Message;
        }
    }

    private void LoadRelayDevices()
    {
        var saved = _settings.RelayDeviceId;
        var devices = Devices.Render();

        _loadingRelay = true;
        RelayCombo.Items.Clear();

        var none = new RelayChoice(null, "不使用中转端点");
        RelayCombo.Items.Add(none);

        RelayChoice? selected = none;

        foreach (var device in devices)
        {
            var choice = new RelayChoice(device.Id, device.Name + (device.IsDefault ? "（当前默认）" : ""));
            RelayCombo.Items.Add(choice);

            if (!string.IsNullOrEmpty(saved) && string.Equals(device.Id, saved, StringComparison.Ordinal))
            {
                selected = choice;
            }
        }

        if (!string.IsNullOrEmpty(saved) && selected == none)
        {
            var missing = new RelayChoice(saved, "已配置（当前不可用）");
            RelayCombo.Items.Add(missing);
            selected = missing;
        }

        RelayCombo.SelectedItem = selected;
        _loadingRelay = false;

        UpdateRelayHint();
    }

    private void BtnRelayRefresh_Click(object sender, RoutedEventArgs e)
    {
        LoadRelayDevices();
    }

    private void RelayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingRelay || RelayCombo.SelectedItem is not RelayChoice choice)
        {
            return;
        }

        // 分发中改中转端点会让“当前默认停在哪”和设置里的新值对不上，
        // 停止时可能恢复错设备。这里直接拒绝，等停止后再改。
        if (_engine.IsRunning)
        {
            _loadingRelay = true;
            RelayCombo.SelectedItem = RelayCombo.Items
                .OfType<RelayChoice>()
                .FirstOrDefault(item => string.Equals(item.Id, _settings.RelayDeviceId, StringComparison.Ordinal));
            _loadingRelay = false;
            RelayHint.Text = "分发运行中不能改中转端点；请先停止分发，再回来修改。";
            return;
        }

        var next = choice.Id;

        if (string.Equals(_settings.RelayDeviceId, next, StringComparison.Ordinal))
        {
            UpdateRelayHint();
            return;
        }

        _settings.RelayDeviceId = next;
        SettingsStore.Save(_settings);
        UpdateRelayHint();
    }

    private void UpdateRelayHint()
    {
        if (RelayCombo.SelectedItem is not RelayChoice choice || choice.Id == null)
        {
            RelayHint.Text = "未启用。系统回环采默认输出，播放器往扬声器播时扬声器会同时出声；需要静默原声时再选一个不出声的中转端点。";
            return;
        }

        var isOutput = _settings.Channels.Any(channel =>
            !string.IsNullOrEmpty(channel.DeviceId)
            && string.Equals(channel.DeviceId, choice.Id, StringComparison.Ordinal));

        var text = "开始分发时把系统默认输出切到「" + choice.Name + "」，停止或退出时恢复原设备。"
            + "推荐显示器 HDMI 或虚拟声卡；不要选要出声的耳机/音箱。";

        if (isOutput)
        {
            text = "警告：这个端点同时也是输出通道正在用的设备。系统回环会把分发出去的声音再采回来，"
                + "可能啸叫。请换一个不出声的中转端点。";
        }

        if (_engine.IsRunning)
        {
            text += " 当前正在分发，改动会在下次开始分发时生效。";
        }

        RelayHint.Text = text;
    }

    private void ApplyVisualState()
    {
        StyleSegment(Buf40, _settings.BufferMs == 40);
        StyleSegment(Buf50, _settings.BufferMs == 50);
        StyleSegment(Buf60, _settings.BufferMs == 60);
        StyleSegment(Buf80, _settings.BufferMs == 80);
        StyleSegment(Buf120, _settings.BufferMs == 120);

        BtnDrift.Content = _drift ? "开启" : "关闭";
        BtnDrift.Foreground = _drift ? OnBrush : IdleTextBrush;

        BtnEq.Content = _eq ? "开启" : "旁通";
        BtnEq.Foreground = _eq ? OnBrush : IdleTextBrush;

        BtnLock.Content = _lock ? "开启" : "关闭";
        BtnLock.Foreground = _lock ? OnBrush : IdleTextBrush;

        BtnStartup.Content = _settings.StartWithWindows ? "开启" : "关闭";
        BtnStartup.Foreground = _settings.StartWithWindows ? OnBrush : IdleTextBrush;

        if (_startupError != null)
        {
            StartupHint.Foreground = WarningGold;
            StartupHint.Text = "设置失败：" + _startupError + " 启动项保持原状。";
        }
        else
        {
            StartupHint.Foreground = IdleTextBrush;
            StartupHint.Text = _settings.StartWithWindows
                ? "已注册当前用户启动项。登录后只启动到托盘，不会自动开始分发；移动程序目录后下次启动会自动修正路径。"
                : "关闭。开启后登录 Windows 时自动启动到托盘，不自动开始分发。";
        }

        StyleSegment(Idle0, _settings.IdleStopMinutes == 0);
        StyleSegment(Idle5, _settings.IdleStopMinutes == 5);
        StyleSegment(Idle10, _settings.IdleStopMinutes == 10);
        StyleSegment(Idle30, _settings.IdleStopMinutes == 30);

        DriftHint.Text = _drift
            ? "补偿开启：各路输出流各自跟踪缓冲水位，长期播放不会出现一路快一路慢。"
            : "补偿已关闭：按 1:1 速率读取。两块声卡时钟不同源时水位会单向漂移，最终撞到缓冲边界，表现为周期性爆音或断流。";
    }

    private static void StyleSegment(Button button, bool active)
    {
        button.Background = active ? ActiveSegBrush : IdleSegBrush;
        button.Foreground = active ? ActiveTextBrush : IdleTextBrush;
        button.BorderBrush = active ? ActiveBorderBrush : IdleBorderBrush;
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void UpdateLiveReadout()
    {
        for (var i = 0; i < _readouts.Length; i++)
        {
            var text = _readouts[i];

            if (text == null)
            {
                continue;
            }

            if (i >= _engine.ChannelCount)
            {
                text.Text = "—";
                continue;
            }

            var channel = _engine.Channels[i];

            if (!_engine.IsRunning)
            {
                text.Text = "—";
                text.Foreground = IdleTextBrush;
                continue;
            }

            text.Text = "水位 " + FormatMs(channel.BufferedMs) +
                        " · 欠载 " + FormatMs(channel.UnderrunMs) +
                        " · 漂移 " + FormatPpm(channel.CorrectionPpm) +
                        " · 帧 " + channel.RenderedFrames.ToString("N0", Inv);

            text.Foreground = channel.UnderrunMs > 1 ? WarningGold
                : channel.RenderedFrames == 0 ? WarningGold
                : QuietBrush;
        }
    }

    private static string FormatPpm(double ppm)
    {
        if (double.IsNaN(ppm) || double.IsInfinity(ppm))
        {
            return "—";
        }

        var sign = ppm >= 0 ? "+" : "-";
        return sign + Math.Abs(ppm).ToString("0.0", Inv) + " ppm";
    }

    private static string FormatMs(double ms)
    {
        if (double.IsNaN(ms) || double.IsInfinity(ms))
        {
            return "—";
        }

        return ms.ToString("0.0", Inv) + " ms";
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
