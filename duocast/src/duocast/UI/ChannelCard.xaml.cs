using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DuoCast;

/// <summary>
/// 单个通道卡片。三张卡片是同一个控件实例化的结果——规格 §3.1 要求通道数可增删，
/// 所以界面不能再像旧版那样把 A / B 两套控件写死在 XAML 里。
///
/// 卡片自己不持有任何业务状态（设备、参数都在 <see cref="ChannelState"/> 与引擎里），
/// 只负责显示 + 把用户操作抛回给 MainWindow。20 Hz 的指标刷新走 <see cref="UpdateMetrics"/>，
/// 刷新时不会回头改滑杆值，避免把用户正在拖的滑杆拽回去。
/// </summary>
public partial class ChannelCard : UserControl
{
    private static readonly Brush TotalBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
    private static readonly Brush GoldBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xC2, 0x68));
    private static readonly Brush MintBrush = new SolidColorBrush(Color.FromRgb(0x8F, 0xD6, 0xC0));
    private static readonly Brush ReadyBrush = new SolidColorBrush(Color.FromRgb(0x7D, 0xD9, 0xA6));
    private static readonly Brush WarningBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xC2, 0x68));
    private static readonly Brush DangerBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0x8C, 0x7D));
    private static readonly Brush QuietBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x85, 0x7F));
    private static readonly Brush ValueBrush = new SolidColorBrush(Color.FromRgb(0xC9, 0xC3, 0xBA));
    private static readonly Brush HairlineBrush = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private bool _suppressEvents;
    private bool _muted;
    private float _peakState;

    public ChannelCard()
    {
        InitializeComponent();
        Shell.Visibility = Visibility.Visible;
    }

    public event Action<ChannelCard>? DevicePickRequested;

    public event Action<ChannelCard, bool>? MuteToggled;

    public event Action<ChannelCard, double>? VolumeChanged;

    public event Action<ChannelCard, int>? DelayChanged;

    /// <summary>点了卡片右上角的 ×：移除这一路（与 mac 版一致，任意一路都能移除）。</summary>
    public event Action<ChannelCard>? RemoveRequested;

    /// <summary>槽位序号（0 = A）。</summary>
    public int SlotIndex { get; private set; }

    /// <summary>按槽位初始化。首路使用白色强调，第二路金色，第三路薄荷绿。</summary>
    public void Initialize(int slotIndex, string label, string title, int volumePercent, int delayMs)
    {
        SlotIndex = slotIndex;

        var accent = slotIndex switch
        {
            1 => GoldBrush,
            2 => MintBrush,
            _ => TotalBrush
        };

        BadgeText.Text = label;
        BadgeText.Foreground = accent;
        TitleText.Text = title;
        Meter.Fill = accent;
        VolumeSlider.Foreground = accent;

        SetVolume(volumePercent, raiseEvent: false);
        SetDelay(delayMs, raiseEvent: false);
        SetMuted(false, raiseEvent: false);
        SetDevice(null, "(空槽 · 选择输出设备)");
        SetStatus("未连接", QuietBrush);
    }

    // ── 设备 ───────────────────────────────────────────────────

    public void SetDevice(string? deviceId, string displayName)
    {
        DeviceName.Text = displayName;
        DeviceName.Foreground = string.IsNullOrEmpty(deviceId) ? QuietBrush : TotalBrush;
        DeviceName.FontStyle = string.IsNullOrEmpty(deviceId)
            ? FontStyles.Italic
            : FontStyles.Normal;
    }

    public ContextMenu? DeviceMenu
    {
        get => BtnDevice.ContextMenu;
        set => BtnDevice.ContextMenu = value;
    }

    /// <summary>只剩一路时隐藏 ×：通道数下限是 1，界面上不该给一个点了会报错的按钮。</summary>
    public void SetRemovable(bool removable)
    {
        BtnRemove.Visibility = removable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnRemove_Click(object sender, RoutedEventArgs e)
    {
        RemoveRequested?.Invoke(this);
    }

    private void BtnDevice_Click(object sender, RoutedEventArgs e)
    {
        var menu = BtnDevice.ContextMenu;

        if (menu == null)
        {
            DevicePickRequested?.Invoke(this);
            return;
        }

        menu.PlacementTarget = BtnDevice;
        menu.IsOpen = true;
    }

    // ── 状态 ───────────────────────────────────────────────────

    /// <summary>设备是否真在拉数据。启动 1 秒后渲染帧数仍为 0 即判定无数据流（规格 §3.8）。</summary>
    public void SetStarved(bool starved, bool running)
    {
        if (starved)
        {
            SetStatus("无数据流 · 设备可能被系统挂起", DangerBrush);
            Shell.BorderBrush = DangerBrush;
        }
        else if (running)
        {
            Shell.BorderBrush = HairlineBrush;
        }
    }

    public void SetStatus(string text, Brush? brush = null)
    {
        StatusText.Text = text;
        StatusText.Foreground = brush ?? QuietBrush;
    }

    public void SetRunningStatus(string text) => SetStatus(text, ReadyBrush);

    // ── 参数 ───────────────────────────────────────────────────

    public void SetVolume(double percent, bool raiseEvent)
    {
        _suppressEvents = !raiseEvent;

        var clamped = Math.Clamp(percent, 0, 120);
        VolumeSlider.Value = clamped;
        VolumeText.Text = ((int)Math.Round(clamped)).ToString(Inv);
        DbText.Text = ToDecibel(clamped);
        DbText.Foreground = clamped > 100 ? WarningBrush : QuietBrush;

        _suppressEvents = false;
    }

    public double Volume => VolumeSlider.Value;

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText == null || DbText == null)
        {
            return;
        }

        VolumeText.Text = ((int)Math.Round(e.NewValue)).ToString(Inv);
        DbText.Text = ToDecibel(e.NewValue);
        DbText.Foreground = e.NewValue > 100 ? WarningBrush : QuietBrush;

        if (_suppressEvents)
        {
            return;
        }

        VolumeChanged?.Invoke(this, e.NewValue);
    }

    public int DelayMs { get; private set; }

    public void SetDelay(int milliseconds, bool raiseEvent)
    {
        DelayMs = Math.Clamp(milliseconds, 0, 300);
        DelayText.Text = DelayMs.ToString(Inv) + " ms";

        if (raiseEvent)
        {
            DelayChanged?.Invoke(this, DelayMs);
        }
    }

    private void BtnDelayMinus_Click(object sender, RoutedEventArgs e)
    {
        SetDelay(DelayMs - 5, raiseEvent: true);
        UpdateDelayHint();
    }

    private void BtnDelayPlus_Click(object sender, RoutedEventArgs e)
    {
        SetDelay(DelayMs + 5, raiseEvent: true);
        UpdateDelayHint();
    }

    private void UpdateDelayHint()
    {
        // 规格 §3.2：延迟的语义是「给这一路额外增加延迟」，方向提示必须写对。
        if (DelayMs > 0)
        {
            SetStatus("已加 " + DelayMs + " ms · 用于对齐更慢的一路", ValueBrush);
        }
    }

    public bool IsMuted => _muted;

    public void SetMuted(bool muted, bool raiseEvent)
    {
        _muted = muted;
        BtnMute.Content = muted ? "已静音" : "静音";
        BtnMute.Foreground = muted ? WarningBrush : ValueBrush;

        if (raiseEvent)
        {
            MuteToggled?.Invoke(this, muted);
        }
    }

    private void BtnMute_Click(object sender, RoutedEventArgs e)
    {
        SetMuted(!_muted, raiseEvent: true);
    }

    // ── 指标 ───────────────────────────────────────────────────

    /// <summary>20 Hz 刷新。做峰值回落与仪表宽度计算，不碰滑杆。</summary>
    public void UpdateMetrics(float peak, double underrunMs, double ppm, bool running, bool compensationOn)
    {
        var parent = Meter.Parent as FrameworkElement;
        var width = parent?.ActualWidth ?? 0;

        _peakState = Math.Max(peak, _peakState * 0.86f);

        if (_peakState < 0.0005f)
        {
            _peakState = 0;
        }

        Meter.Width = Math.Min(width, width * _peakState);
        PeakText.Text = _peakState <= 0
            ? "—"
            : (20 * Math.Log10(_peakState)).ToString("0.0", Inv) + " dBFS";

        UnderrunText.Text = "欠载 " + underrunMs.ToString("0.0", Inv) + " ms";
        UnderrunText.Foreground = underrunMs > 1 ? WarningBrush : QuietBrush;

        if (!running)
        {
            Meter.Width = 0;
            PeakText.Text = "—";
        }
    }

    public void ResetMetrics()
    {
        _peakState = 0;
        Meter.Width = 0;
        PeakText.Text = "—";
        UnderrunText.Text = "欠载 0 ms";
        Shell.BorderBrush = HairlineBrush;
    }

    private static string ToDecibel(double percent)
    {
        if (percent <= 0.5)
        {
            return "-∞ dB";
        }

        var db = 20 * Math.Log10(percent / 100.0);
        return db.ToString("+0.0;-0.0;0.0", Inv) + " dB";
    }

    /// <summary>漂移读数的文字形式，给状态栏汇总用。</summary>
    public static string FormatPpm(double ppm)
    {
        if (double.IsNaN(ppm) || double.IsInfinity(ppm))
        {
            return "—";
        }

        var sign = ppm >= 0 ? "+" : "-";
        return sign + Math.Abs(ppm).ToString("0.0", Inv) + "ppm";
    }
}
