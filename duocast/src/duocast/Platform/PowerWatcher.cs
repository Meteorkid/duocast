using System;
using Microsoft.Win32;

namespace DuoCast;

/// <summary>
/// 锁屏 / 休眠监听（对应 mac 的 <c>willSleep</c> + <c>screenIsLocked</c>）。
/// 规格 §3.7：锁屏或休眠时停止分发，**唤醒后不自动恢复**——
/// 用户离开电脑时不希望耳机里突然又开始放歌。
/// </summary>
public sealed class PowerWatcher : IDisposable
{
    private bool _disposed;

    public PowerWatcher()
    {
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    /// <summary>系统即将挂起，或会话被锁定。</summary>
    public event Action? Blocked;

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            Raise();
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect
            or SessionSwitchReason.RemoteDisconnect)
        {
            Raise();
        }
    }

    private void Raise()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            Blocked?.Invoke();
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
    }
}
