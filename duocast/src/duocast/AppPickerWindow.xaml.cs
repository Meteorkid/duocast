using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using DuoCast.Audio;

namespace DuoCast;

/// <summary>
/// 「采集：指定 App」的选择面板。
///
/// 与旧版 PID 级右键菜单的区别：
/// - 同一可执行文件的多个进程归并成一条，用户选的是 App，不是某个 PID；
/// - 选中状态按“可执行文件路径 + 显示名”返回，由调用方持久化，重启后按路径找回；
/// - 当前没有音频会话的已选项也会列出，避免用户以为它还在生效。
/// </summary>
public partial class AppPickerWindow : Window
{
    private static readonly Brush TitleBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xDD, 0xD5));
    private static readonly Brush QuietBrush = new SolidColorBrush(Color.FromRgb(0x7A, 0x74, 0x6C));
    private static readonly Brush PlayingBrush = new SolidColorBrush(Color.FromRgb(0x7D, 0xD9, 0xA6));

    private readonly HashSet<string> _checkedKeys;
    private readonly HashSet<string> _initialNames;
    private readonly Dictionary<string, string> _knownNames = new(StringComparer.OrdinalIgnoreCase);

    public AppPickerWindow(
        IEnumerable<AudioAppEntry> apps,
        IEnumerable<string> selectedKeys,
        IEnumerable<string> selectedNames)
    {
        InitializeComponent();

        _checkedKeys = new HashSet<string>(selectedKeys, StringComparer.OrdinalIgnoreCase);
        _initialNames = new HashSet<string>(selectedNames, StringComparer.OrdinalIgnoreCase);

        LoadApps(apps, firstLoad: true);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
            }
        };
    }

    /// <summary>用户点了「全部 App」。为 true 时忽略 <see cref="SelectedKeys"/>。</summary>
    public bool AllApps { get; private set; }

    /// <summary>确定后的 App 键（可执行文件路径，或进程名兜底）。</summary>
    public List<string> SelectedKeys { get; } = new();

    /// <summary>确定后的显示名，供状态栏与旧配置兜底。</summary>
    public List<string> SelectedNames { get; } = new();

    private void LoadApps(IEnumerable<AudioAppEntry> apps, bool firstLoad)
    {
        AppListHost.Children.Clear();
        _knownNames.Clear();

        var list = apps.ToList();

        foreach (var app in list)
        {
            var matchedByName = firstLoad
                && (_initialNames.Contains(app.Name) || _initialNames.Contains(app.Executable));

            if (matchedByName)
            {
                // 旧配置存的是进程名，迁移时用它找到了当前 App；把旧名字键丢掉，
                // 只保留稳定的可执行文件路径，避免同一条选择存两份。
                _checkedKeys.Remove(app.Name);
                _checkedKeys.Remove(app.Executable);
            }

            var selected = _checkedKeys.Contains(app.Key) || matchedByName;

            if (selected)
            {
                _checkedKeys.Add(app.Key);
            }

            _knownNames[app.Key] = app.Name;
            AppListHost.Children.Add(BuildRow(app.Key, app.Name, app.Detail, app.IsPlaying, selected));
        }

        // 已选但当前没有音频会话的 App：仍然显示出来，用户可以在这里取消。
        foreach (var key in _checkedKeys.Where(key => !_knownNames.ContainsKey(key)).ToList())
        {
            AppListHost.Children.Add(BuildRow(
                key,
                NameFromKey(key),
                "当前没有音频会话；开始分发前需要先让这个 App 播放声音",
                playing: false,
                isChecked: true));
        }

        EmptyPanel.Visibility = AppListHost.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private CheckBox BuildRow(string key, string name, string detail, bool playing, bool isChecked)
    {
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };

        if (playing)
        {
            titleRow.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = PlayingBrush,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        titleRow.Children.Add(new TextBlock
        {
            Text = name,
            Foreground = TitleBrush,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var detailText = new TextBlock
        {
            Text = detail,
            Foreground = playing ? PlayingBrush : QuietBrush,
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var content = new StackPanel();
        content.Children.Add(titleRow);
        content.Children.Add(detailText);

        var check = new CheckBox
        {
            Style = (Style)FindResource("AppCheck"),
            Tag = key,
            IsChecked = isChecked,
            Content = content
        };

        check.Checked += AppCheck_Changed;
        check.Unchecked += AppCheck_Changed;
        return check;
    }

    private void AppCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string key } check)
        {
            return;
        }

        if (check.IsChecked == true)
        {
            _checkedKeys.Add(key);
        }
        else
        {
            _checkedKeys.Remove(key);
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

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var check in AppListHost.Children.OfType<CheckBox>())
        {
            check.IsChecked = true;
        }
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var check in AppListHost.Children.OfType<CheckBox>())
        {
            check.IsChecked = false;
        }
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        // 刷新前把当前勾选带回；不传 firstLoad，避免旧的进程名再次把项勾上。
        LoadApps(ProcessAudio.ListApps(), firstLoad: false);
    }

    private void BtnAllApps_Click(object sender, RoutedEventArgs e)
    {
        AllApps = true;
        DialogResult = true;
    }

    private void BtnConfirm_Click(object sender, RoutedEventArgs e)
    {
        AllApps = _checkedKeys.Count == 0;

        if (!AllApps)
        {
            SelectedKeys.AddRange(_checkedKeys);
            SelectedNames.AddRange(_checkedKeys.Select(key =>
                _knownNames.TryGetValue(key, out var name) ? name : NameFromKey(key)));
        }

        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private static string NameFromKey(string key)
    {
        if (key.Contains('\\', StringComparison.Ordinal) || key.Contains('/', StringComparison.Ordinal))
        {
            var slash = key.LastIndexOfAny(new[] { '\\', '/' });
            return slash >= 0 && slash + 1 < key.Length ? key[(slash + 1)..] : key;
        }

        return key;
    }
}
