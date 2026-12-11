using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DuoCast;

/// <summary>
/// 全局快捷键的默认值与显示格式。
/// 默认 Ctrl+Alt+Shift+D：mac 版是 ⌃⌥⌘D，Windows 上照搬三键组合，
/// 因为 Ctrl+Alt+D 在中文输入法、浏览器里都可能被抢走。
/// </summary>
public static class HotKeys
{
    public const uint ModAlt = HotKeyDefaults.ModAlt;
    public const uint ModControl = HotKeyDefaults.ModControl;
    public const uint ModShift = HotKeyDefaults.ModShift;
    public const uint ModWin = HotKeyDefaults.ModWin;
    public const uint ModNoRepeat = HotKeyDefaults.ModNoRepeat;

    public const uint DefaultModifiers = HotKeyDefaults.DefaultModifiers;
    public const uint DefaultKey = HotKeyDefaults.DefaultKey;
    public const string DefaultLabel = HotKeyDefaults.DefaultLabel;

    public static string Format(uint modifiers, uint key)
    {
        var parts = new System.Collections.Generic.List<string>();

        if ((modifiers & ModControl) != 0)
        {
            parts.Add("Ctrl");
        }

        if ((modifiers & ModAlt) != 0)
        {
            parts.Add("Alt");
        }

        if ((modifiers & ModShift) != 0)
        {
            parts.Add("Shift");
        }

        if ((modifiers & ModWin) != 0)
        {
            parts.Add("Win");
        }

        var name = key switch
        {
            >= 0x41 and <= 0x5A => ((char)key).ToString(),
            >= 0x30 and <= 0x39 => ((char)key).ToString(),
            >= 0x70 and <= 0x87 => "F" + (key - 0x6F),
            0x20 => "Space",
            _ => "0x" + key.ToString("X2")
        };

        parts.Add(name);
        return string.Join("+", parts);
    }
}

/// <summary>
/// 用 <c>RegisterHotKey</c> 注册系统级热键。不需要额外权限，也不需要驱动。
/// 热键消息挂在一个 0×0 的隐藏窗口上：主窗口最小化 / 关闭之后热键依然有效，
/// 这正是「关窗不退出、快捷键还能启停」的前提。
/// </summary>
public sealed class GlobalHotKey : IDisposable
{
    private const int WmHotKey = 0x0312;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly int _id = 0x4455;
    private HwndSource? _source;
    private IntPtr _handle;
    private bool _registered;

    /// <summary>热键被按下。回调在 UI 线程之外的消息泵里，调用方自己切 Dispatcher。</summary>
    public event Action? Pressed;

    public bool IsRegistered => _registered;

    /// <summary>注册失败时的 Win32 错误码（1409 = 已被其他程序占用）。</summary>
    public int LastError { get; private set; }

    /// <summary>
    /// 注册（或改注册）一个组合键。返回 false 表示组合已被别的程序占用，
    /// 调用方应保留原组合并提示用户。
    /// </summary>
    public bool Register(uint modifiers, uint key)
    {
        EnsureWindow();
        Unregister();

        if (_handle == IntPtr.Zero)
        {
            return false;
        }

        _registered = RegisterHotKey(_handle, _id, modifiers | HotKeys.ModNoRepeat, key);
        LastError = _registered ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        return _registered;
    }

    public void Unregister()
    {
        if (_registered && _handle != IntPtr.Zero)
        {
            UnregisterHotKey(_handle, _id);
        }

        _registered = false;
    }

    private void EnsureWindow()
    {
        if (_source != null)
        {
            return;
        }

        // 用一块 0×0、位置挪到屏幕外的 WS_POPUP 窗口，不创建可见窗体，
        // 也不放进 HWND_MESSAGE。实测把 ParentWindow 设成 HWND_MESSAGE(-3) 时
        // HwndSource 拿不到有效句柄（Handle == 0），于是 RegisterHotKey 根本不会被调用，
        // 表现为「热键静默失效、错误码 0」——最难查的那种失败。
        var parameters = new HwndSourceParameters("DuoCast.HotKeyWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = -32000,
            PositionY = -32000,
            WindowStyle = unchecked((int)0x80000000) // WS_POPUP，不带 WS_VISIBLE
        };

        _source = new HwndSource(parameters);
        _source.AddHook(Hook);
        _handle = _source.Handle;
    }

    /// <summary>隐藏窗口句柄，注册失败时用于排查（0 表示窗口没建起来）。</summary>
    public IntPtr Handle
    {
        get
        {
            EnsureWindow();
            return _handle;
        }
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam.ToInt32() == _id)
        {
            handled = true;
            Pressed?.Invoke();
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Unregister();

        if (_source != null)
        {
            _source.RemoveHook(Hook);
            _source.Dispose();
            _source = null;
        }

        _handle = IntPtr.Zero;
    }
}
