using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace DuoCast;

/// <summary>
/// 切换系统默认输出端点。
///
/// 用的 `IPolicyConfig` 是未文档化接口，但十多年来一直是切默认设备的事实标准
/// （AudioSwitcher 之类都这么做）。副作用是它绕过系统设置界面，所以调用方必须自己
/// 判断「该不该切」——见 MainWindow.OnClosing 里的恢复逻辑。
/// </summary>
public static class DefaultEndpoint
{
    /// <summary>把指定端点设为默认（Console / Multimedia / Communications 三个角色都设）。</summary>
    public static bool SetDefault(string deviceId)
    {
        try
        {
            var policy = (IPolicyConfig)new CPolicyConfigClient();
            var ok = true;

            for (var role = 0; role <= 2; role++)
            {
                var hr = policy.SetDefaultEndpoint(deviceId, role);
                if (hr != 0)
                {
                    ok = false;
                }
            }

            return ok;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>按名字关键字找端点 id（设备 id 会变，名字相对稳定）。</summary>
    public static string? FindByName(string keyword)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    if (device.FriendlyName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    {
                        return device.ID;
                    }
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch
        {
            // 枚举失败就当作没找到
        }

        return null;
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        int GetDeviceFormat(string pszDeviceName, bool bDefault, IntPtr ppFormat);
        int ResetDeviceFormat(string pszDeviceName);
        int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        int GetProcessingPeriod(string pszDeviceName, bool bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        int GetShareMode(string pszDeviceName, IntPtr pMode);
        int SetShareMode(string pszDeviceName, IntPtr pMode);
        int GetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        int SetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        int SetDefaultEndpoint(string pszDeviceName, int role);
        int SetEndpointVisibility(string pszDeviceName, bool bVisible);
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class CPolicyConfigClient
    {
    }
}
