using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;

namespace DuoCast;

/// <summary>触发「停止分发」的系统事件，三种原因与 mac 的 stopForSystem 一一对应。</summary>
public enum SystemStopReason
{
    /// <summary>系统即将挂起（mac：willSleepNotification）。</summary>
    Suspend,

    /// <summary>显示器已休眠 / 关闭（mac：screensDidSleepNotification）。</summary>
    DisplaySleep,

    /// <summary>会话被锁定（mac：com.apple.screenIsLocked）。</summary>
    SessionLock
}

/// <summary>
/// 锁屏 / 休眠 / 显示器休眠监听（对应 mac 的 <c>willSleep</c> + <c>screensDidSleep</c> + <c>screenIsLocked</c>）。
/// 规格 §3.7：锁屏或休眠时停止分发，**唤醒后不自动恢复**——
/// 用户离开电脑时不希望耳机里突然又开始放歌。
///
/// 系统休眠、锁屏走 <see cref="SystemEvents"/>；「显示器关闭」不在 SystemEvents 里，
/// 需要窗口调 <c>RegisterPowerSettingNotification(GUID_CONSOLE_DISPLAY_STATE)</c> 收 <c>WM_POWERBROADCAST</c>，
/// 所以在主窗口 <c>OnSourceInitialized</c> 之后调 <see cref="AttachWindow"/>。
/// </summary>
public sealed class PowerWatcher : IDisposable
{
    private const int WmPowerBroadcast = 0x0218;
    private const int PbtPowerSettingChange = 0x8013;
    private const int DeviceNotifyWindowHandle = 0;

    private bool _disposed;
    private HwndSource? _source;
    private IntPtr _displayNotify;

    public PowerWatcher()
    {
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    /// <summary>系统即将挂起、显示器已休眠，或会话被锁定。</summary>
    public event Action<SystemStopReason>? Blocked;

    /// <summary>显示器状态通知是否注册成功（日志与验收用）。</summary>
    public bool IsDisplayStateRegistered => _displayNotify != IntPtr.Zero;

    /// <summary>
    /// 绑定主窗口句柄，接收 WM_POWERBROADCAST 的显示器状态变化。
    /// 只在数据为 0（显示器关闭）时触发；1（点亮）与 2（变暗）不触发——
    /// 与 mac 一致：只有「已休眠」才停分发，变暗不算。
    /// </summary>
    public void AttachWindow(IntPtr hwnd)
    {
        if (_disposed || hwnd == IntPtr.Zero || _source != null)
        {
            return;
        }

        _source = HwndSource.FromHwnd(hwnd);
        if (_source == null)
        {
            return;
        }

        _source.AddHook(WndProc);

        var guid = PowerSettingParser.ConsoleDisplayState;
        _displayNotify = RegisterPowerSettingNotification(hwnd, ref guid, DeviceNotifyWindowHandle);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmPowerBroadcast
            && wParam.ToInt64() == PbtPowerSettingChange
            && lParam != IntPtr.Zero)
        {
            // POWERBROADCAST_SETTING { GUID PowerSetting; DWORD DataLength; BYTE Data[1]; }
            // 解析规则（显示器 GUID / DataLength / 状态 0/1/2）在 Core 的 PowerSettingParser，已单测覆盖。
            var payload = new byte[PowerSettingParser.DisplayStatePayloadSize];
            Marshal.Copy(lParam, payload, 0, payload.Length);
            if (PowerSettingParser.IsDisplaySleep(payload))
            {
                Raise(SystemStopReason.DisplaySleep);
            }
        }

        return IntPtr.Zero;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            Raise(SystemStopReason.Suspend);
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect
            or SessionSwitchReason.RemoteDisconnect)
        {
            Raise(SystemStopReason.SessionLock);
        }
    }

    private void Raise(SystemStopReason reason)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            Blocked?.Invoke(reason);
        }
        catch
        {
            // 系统事件回调里不能把异常抛回 Windows。
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;

        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }

        if (_displayNotify != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(_displayNotify);
            _displayNotify = IntPtr.Zero;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(
        IntPtr hRecipient,
        ref Guid powerSettingGuid,
        int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}