using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DuoCast.Audio;

namespace DuoCast;

/// <summary>
/// 10 段图示均衡器窗口。
///
/// 旧版把 A / B 两组各 10 根滑块写死在同一屏；通道数现在可以是 1–3，
/// 所以改成「通道页签 + 一组共用的十段滑块」：一次只调一路，纵向空间也够。
/// 滑块值直接写进对应 <see cref="ChannelOutput.Equalizer"/>，改完即生效。
/// </summary>
public partial class EqualizerWindow : Window
{
    private static readonly Brush WhiteBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
    private static readonly Brush GoldBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xC2, 0x68));
    private static readonly Brush MintBrush = new SolidColorBrush(Color.FromRgb(0x8F, 0xD6, 0xC0));
    private static readonly Brush IdleBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x85, 0x7F));
    private static readonly Brush QuietBrush = new SolidColorBrush(Color.FromRgb(0xC9, 0xC3, 0xBA));
    private static readonly Brush BypassBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xC2, 0x68));
    private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(0x6E, 0x68, 0x62));
    private static readonly Brush ActiveBorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private static readonly Brush IdleBorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ActiveTabBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x27, 0x24));

    private static readonly FontFamily MonoFont = new("Consolas");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly string[] FrequencyLabels = { "31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k" };
    private static readonly string[] Labels = { "A", "B", "C" };

    private static readonly float[] PresetFlat = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    private static readonly float[] PresetBass = { 6, 5, 3, 1, 0, 0, 0, 0, 0, 0 };
    private static readonly float[] PresetVocal = { -3, -2, -1, 0, 1, 2, 3, 2, 1, 0 };
    private static readonly float[] PresetBright = { 0, 0, 0, 0, -1, 0, 1, 2, 4, 5 };

    private const string NoProfile = "（不绑定）";

    private readonly AudioEngine _engine;
    private readonly AppSettings _settings;
    private readonly Action _changed;
    private readonly Slider[] _sliders = new Slider[TenBandEqualizer.BandCount];
    private readonly TextBlock[] _values = new TextBlock[TenBandEqualizer.BandCount];
    private readonly Button[] _tabs = new Button[AudioEngine.MaxChannels];

    private int _activeSlot;
    private bool _suppress;
    private bool _loadingProfiles;

    /// <summary>打开窗口时抓一次端点名。COM 枚举要几百毫秒，不能挂在每次切换页签上。</summary>
    private readonly System.Collections.Generic.Dictionary<string, string> _deviceNames =
        new(StringComparer.Ordinal);

    public EqualizerWindow(AudioEngine engine, AppSettings settings, Action changed)
    {
        InitializeComponent();

        _engine = engine;
        _settings = settings;
        _changed = changed;

        try
        {
            foreach (var device in Audio.Devices.Render())
            {
                _deviceNames[device.Id] = device.Name;
            }
        }
        catch
        {
            // 枚举失败只影响提示里的设备名，不影响均衡器本身。
        }

        BuildTabs();
        BuildBands();
        RefreshProfileList(null);
        SelectSlot(0);
        UpdateBypassVisual();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
            }
        };
    }

    private static Brush AccentOf(int slot) => slot switch
    {
        1 => GoldBrush,
        2 => MintBrush,
        _ => WhiteBrush
    };

    private void BuildTabs()
    {
        for (var i = 0; i < _engine.Channels.Count && i < AudioEngine.MaxChannels; i++)
        {
            var slot = i;
            var button = new Button
            {
                Content = "通道 " + Labels[i],
                Height = 28,
                Padding = new Thickness(14, 0, 14, 0),
                FontSize = 11,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 6, 0),
                Style = (Style)FindResource("GhostButton")
            };

            button.Click += (_, _) => SelectSlot(slot);
            TabHost.Children.Add(button);
            _tabs[i] = button;
        }
    }

    private void BuildBands()
    {
        for (var i = 0; i < TenBandEqualizer.BandCount; i++)
        {
            var index = i;

            var value = new TextBlock
            {
                Text = "0.0",
                Foreground = IdleBrush,
                FontSize = 9,
                FontFamily = MonoFont,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var slider = new Slider
            {
                Style = (Style)FindResource("EqSlider"),
                Foreground = WhiteBrush,
                Value = 0,
                Margin = new Thickness(0, 5, 0, 3)
            };

            slider.ValueChanged += (_, e) =>
            {
                if (_suppress)
                {
                    return;
                }

                var equalizer = CurrentEqualizer();
                if (equalizer == null)
                {
                    return;
                }

                equalizer.SetGain(index, (float)e.NewValue);
                UpdateValueVisual(index, e.NewValue);
                RememberEq();
                DetachProfileOnEdit();
                _changed();
            };

            var frequency = new TextBlock
            {
                Text = FrequencyLabels[index],
                Foreground = LabelBrush,
                FontSize = 9,
                FontFamily = MonoFont,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var column = new StackPanel { Width = 32 };
            column.Children.Add(value);
            column.Children.Add(slider);
            column.Children.Add(frequency);

            BandHost.Children.Add(column);

            _sliders[index] = slider;
            _values[index] = value;
        }
    }

    private TenBandEqualizer? CurrentEqualizer()
    {
        return _activeSlot >= 0 && _activeSlot < _engine.Channels.Count
            ? _engine.Channels[_activeSlot].Equalizer
            : null;
    }

    private void SelectSlot(int slot)
    {
        if (slot < 0 || slot >= _engine.Channels.Count)
        {
            return;
        }

        _activeSlot = slot;

        var accent = AccentOf(slot);
        var equalizer = CurrentEqualizer();

        BadgeText.Text = Labels[slot];
        BadgeText.Foreground = accent;
        ChannelName.Text = slot == 0 ? "主控通道" : "辅助通道";

        for (var i = 0; i < _tabs.Length; i++)
        {
            var tab = _tabs[i];

            if (tab == null)
            {
                continue;
            }

            var active = i == slot;
            tab.Background = active ? ActiveTabBrush : Brushes.Transparent;
            tab.BorderBrush = active ? ActiveBorderBrush : IdleBorderBrush;
            tab.Foreground = active ? accent : IdleBrush;
            tab.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        for (var i = 0; i < TenBandEqualizer.BandCount; i++)
        {
            var gain = equalizer?.GetGain(i) ?? 0f;

            _suppress = true;
            _sliders[i].Value = gain;
            _sliders[i].Foreground = accent;
            _suppress = false;

            UpdateValueVisual(i, gain);
        }

        SyncProfileSelection();
    }

    // ── EQ 档案 ────────────────────────────────────────────────

    private string? CurrentDeviceId =>
        _activeSlot >= 0 && _activeSlot < _settings.Channels.Count
            ? _settings.Channels[_activeSlot].DeviceId
            : null;

    private DeviceSettings? CurrentDeviceMemory()
    {
        var id = CurrentDeviceId;
        return id != null && _settings.Devices.TryGetValue(id, out var memory) ? memory : null;
    }

    /// <summary>档案下拉：第一项「不绑定」，其余按名字排序。会短暂压掉选中事件，避免误套用。</summary>
    private void RefreshProfileList(string? select)
    {
        _loadingProfiles = true;
        ProfileCombo.Items.Clear();
        ProfileCombo.Items.Add(NoProfile);

        foreach (var name in _settings.EqProfiles.Keys.OrderBy(key => key, StringComparer.CurrentCulture))
        {
            ProfileCombo.Items.Add(name);
        }

        ProfileCombo.SelectedItem = select != null && _settings.EqProfiles.ContainsKey(select)
            ? select
            : NoProfile;

        _loadingProfiles = false;
    }

    /// <summary>切通道时把下拉同步成「这台设备绑的档案」。</summary>
    private void SyncProfileSelection()
    {
        RefreshProfileList(CurrentDeviceMemory()?.EqProfile);
        UpdateProfileHint();
    }

    private void UpdateProfileHint()
    {
        var name = ProfileCombo.SelectedItem as string;
        var memory = CurrentDeviceMemory();
        var deviceName = _activeSlot < _settings.Channels.Count && _settings.Channels[_activeSlot].DeviceId != null
            ? DescribeCurrentDevice()
            : null;

        if (name == null || name == NoProfile)
        {
            ProfileHint.Text = deviceName == null
                ? "当前通道没有绑定设备。保存的档案会留在档案库里，绑上设备后再选它即可。"
                : "当前设备（" + deviceName + "）没有绑定档案，使用这台设备上次保存的曲线。";
            return;
        }

        ProfileHint.Text = deviceName == null
            ? "已选中档案「" + name + "」；当前通道没有绑定设备，不会自动套用。"
            : "档案「" + name + "」已绑定到「" + deviceName + "」：以后接入这台设备会自动套用这条曲线。";
    }

    private string DescribeCurrentDevice()
    {
        var id = CurrentDeviceId;

        if (id == null)
        {
            return "(未选择)";
        }

        return _deviceNames.TryGetValue(id, out var name) ? name : "(设备当前不在线)";
    }

    /// <summary>
    /// 手动改曲线就解除档案绑定：否则下次接入这台设备会自动套回档案，
    /// 用户刚拖出来的听感被静默覆盖，还找不到是谁改的。
    /// </summary>
    private void DetachProfileOnEdit()
    {
        var memory = CurrentDeviceMemory();

        if (memory?.EqProfile == null)
        {
            return;
        }

        memory.EqProfile = null;
        SyncProfileSelection();
        ProfileHint.Text = "改动了曲线，已解除档案绑定；点「保存」可把当前曲线写回档案。";
    }

    private void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProfiles)
        {
            return;
        }

        var name = ProfileCombo.SelectedItem as string;
        var memory = CurrentDeviceMemory();

        if (name == null || name == NoProfile)
        {
            // 「不绑定」只是解除绑定，不把曲线改回平直：用户可能正想保留当前听感。
            if (memory != null)
            {
                memory.EqProfile = null;
            }

            UpdateProfileHint();
            _changed();
            return;
        }

        if (!_settings.EqProfiles.TryGetValue(name, out var gains))
        {
            return;
        }

        var equalizer = CurrentEqualizer();

        if (equalizer != null)
        {
            equalizer.SetGains(gains);
            SyncSliders();
            RememberEq();
        }

        if (memory != null)
        {
            memory.EqProfile = name;
            memory.Eq = AppSettings.NormalizeBands(gains);
        }

        UpdateProfileHint();
        _changed();
    }

    private void BtnProfileSave_Click(object sender, RoutedEventArgs e)
    {
        var equalizer = CurrentEqualizer();

        if (equalizer == null)
        {
            return;
        }

        var name = (ProfileName.Text ?? string.Empty).Trim();

        if (name.Length == 0 && ProfileCombo.SelectedItem is string selected && selected != NoProfile)
        {
            name = selected;
        }

        if (name.Length == 0)
        {
            ProfileHint.Text = "先在输入框里给档案起个名字（最多 24 字），再点「保存」。";
            return;
        }

        if (name.Length > 24)
        {
            name = name[..24];
        }

        var existed = _settings.EqProfiles.ContainsKey(name);
        var gains = equalizer.GetGains();

        _settings.EqProfiles[name] = gains;

        var memory = CurrentDeviceMemory();

        if (memory != null)
        {
            memory.EqProfile = name;
            memory.Eq = gains.ToArray();
        }

        ProfileName.Text = string.Empty;
        RefreshProfileList(name);
        UpdateProfileHint();

        ProfileHint.Text = (existed ? "已覆盖档案「" : "已保存档案「") + name + "」"
            + (memory != null ? "，并绑定到当前设备。" : "。当前通道没有绑定设备，暂不会自动套用。");

        _changed();
    }

    private void BtnProfileDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileCombo.SelectedItem is not string name || name == NoProfile)
        {
            ProfileHint.Text = "先在下拉框里选中要删除的档案。";
            return;
        }

        _settings.EqProfiles.Remove(name);

        foreach (var memory in _settings.Devices.Values)
        {
            if (string.Equals(memory.EqProfile, name, StringComparison.OrdinalIgnoreCase))
            {
                memory.EqProfile = null;
            }
        }

        RefreshProfileList(null);
        UpdateProfileHint();
        ProfileHint.Text = "已删除档案「" + name + "」，引用它的设备已改回各自的临时曲线。";
        _changed();
    }

    private void UpdateValueVisual(int index, double gain)
    {
        var accent = AccentOf(_activeSlot);

        _values[index].Text = gain.ToString("+0.0;-0.0;0.0", Inv);
        _values[index].Foreground = Math.Abs(gain) >= 0.5 ? accent : IdleBrush;
    }

    private void RememberEq()
    {
        var equalizer = CurrentEqualizer();
        var state = _activeSlot < _settings.Channels.Count ? _settings.Channels[_activeSlot] : null;

        if (equalizer == null || state == null)
        {
            return;
        }

        state.Eq = equalizer.GetGains();

        if (state.DeviceId != null && _settings.Devices.TryGetValue(state.DeviceId, out var memory))
        {
            memory.Eq = state.Eq.ToArray();
        }
    }

    private void SyncSliders()
    {
        var equalizer = CurrentEqualizer();

        for (var i = 0; i < TenBandEqualizer.BandCount; i++)
        {
            var gain = equalizer?.GetGain(i) ?? 0f;

            _suppress = true;
            _sliders[i].Value = gain;
            _suppress = false;

            UpdateValueVisual(i, gain);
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
            // 鼠标在拖动开始前已释放，忽略。
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnBypass_Click(object sender, RoutedEventArgs e)
    {
        var next = !_engine.EqEnabled;

        _engine.EqEnabled = next;
        _settings.EqEnabled = next;

        UpdateBypassVisual();
        _changed();
    }

    private void UpdateBypassVisual()
    {
        var enabled = _engine.EqEnabled;

        BtnBypass.Content = enabled ? "旁通：关" : "旁通：开";
        BtnBypass.Foreground = enabled ? QuietBrush : BypassBrush;
        FooterText.Text = enabled
            ? "改动实时生效，参数按设备保留"
            : "均衡已旁通：所有通道直接跳过 10 段滤波。";
    }

    private void PresetFlat_Click(object sender, RoutedEventArgs e) => ApplyPreset(PresetFlat);

    private void PresetBass_Click(object sender, RoutedEventArgs e) => ApplyPreset(PresetBass);

    private void PresetVocal_Click(object sender, RoutedEventArgs e) => ApplyPreset(PresetVocal);

    private void PresetBright_Click(object sender, RoutedEventArgs e) => ApplyPreset(PresetBright);

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        CurrentEqualizer()?.Reset();
        SyncSliders();
        RememberEq();
        DetachProfileOnEdit();
        _changed();
    }

    private void ApplyPreset(float[] gains)
    {
        var equalizer = CurrentEqualizer();

        if (equalizer == null)
        {
            return;
        }

        equalizer.SetGains(gains);
        SyncSliders();
        RememberEq();
        DetachProfileOnEdit();
        _changed();
    }
}
