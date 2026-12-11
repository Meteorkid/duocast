using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DuoCast;

/// <summary>
/// 托盘常驻图标（规格 §3.7）。
/// WPF 没有内置托盘 API，这里用 WinForms 的 NotifyIcon（零额外依赖）；
/// 图标是运行时画出来的两个音箱柱：运行中实心、待机空心，靠视觉区分状态。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Icon _runningIcon;
    private readonly Icon _idleIcon;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _statusItem;

    private bool _running;
    private bool _disposed;

    public TrayIcon()
    {
        _runningIcon = RenderIcon(true);
        _idleIcon = RenderIcon(false);

        _statusItem = new ToolStripMenuItem("待机") { Enabled = false };
        _toggleItem = new ToolStripMenuItem("开始分发");
        _toggleItem.Click += (_, _) => ToggleRequested?.Invoke();

        var showItem = new ToolStripMenuItem("显示控制面板");
        showItem.Click += (_, _) => ShowRequested?.Invoke();

        // 托盘常驻程序「没声音」时的第一现场就是这份日志，给个直达入口，
        // 免得用户去 %AppData% 里翻。
        var logItem = new ToolStripMenuItem("打开日志文件夹");
        logItem.Click += (_, _) => OpenLogsRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("退出 DuoCast");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_toggleItem);
        menu.Items.Add(showItem);
        menu.Items.Add(logItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _icon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = "DuoCast · 待机",
            Visible = true,
            ContextMenuStrip = menu
        };

        // 双击托盘恢复窗口，这是 Windows 用户的肌肉记忆。
        _icon.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }

    public event Action? ToggleRequested;

    public event Action? ShowRequested;

    public event Action? ExitRequested;

    public event Action? OpenLogsRequested;

    public void SetRunning(bool running, string summary)
    {
        // 退出时引擎停止的通知可能晚一拍才到，那时托盘图标已经 Dispose 了。
        // 少了这个判断就会在「正常退出」时甩一条 NullReferenceException 崩溃记录。
        if (_disposed)
        {
            return;
        }

        _running = running;
        _icon.Icon = running ? _runningIcon : _idleIcon;
        _toggleItem.Text = running ? "停止分发" : "开始分发";
        SetStatus(summary);
    }

    public void SetStatus(string summary)
    {
        if (_disposed)
        {
            return;
        }

        _statusItem.Text = summary.Length > 60 ? summary[..60] : summary;

        // NotifyIcon.Text 上限 63 字符，超了会抛异常。
        var text = "DuoCast · " + (_running ? "运行中" : "待机");
        _icon.Text = text.Length > 63 ? text[..63] : text;
    }

    private static Icon RenderIcon(bool running)
    {
        const int size = 32;

        using var bitmap = new Bitmap(size, size);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);

            using var body = new SolidBrush(running ? Color.FromArgb(0xE8, 0xC2, 0x68) : Color.Transparent);
            using var edge = new Pen(Color.FromArgb(0xE8, 0xC2, 0x68), 2.2f);
            using var wave = new Pen(Color.FromArgb(0xF2, 0xF2, 0xF2), 2.2f);

            // 两个音箱柱 + 右侧声波
            var left = new Rectangle(5, 10, 7, 13);
            var right = new Rectangle(15, 6, 7, 21);

            if (running)
            {
                graphics.FillRectangle(body, left);
                graphics.FillRectangle(body, right);
            }
            else
            {
                graphics.DrawRectangle(edge, left);
                graphics.DrawRectangle(edge, right);
            }

            graphics.DrawLine(wave, 25, 12, 25, 20);
            graphics.DrawLine(wave, 29, 9, 29, 23);
        }

        var handle = bitmap.GetHicon();

        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _runningIcon.Dispose();
        _idleIcon.Dispose();
    }
}
