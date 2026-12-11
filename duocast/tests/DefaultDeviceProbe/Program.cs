using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;

namespace DefaultDeviceProbe;

/// <summary>
/// 切换系统默认输出设备（IPolicyConfig::SetDefaultEndpoint）。
/// 用来验证 DuoCast 的「默认端点变了自动跟随采集」。
///
/// 用法:
///   DefaultDeviceProbe.exe --list
///   DefaultDeviceProbe.exe --to 2        切到列表里的第 2 个端点
/// </summary>
internal static class Program
{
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

    private static int Main(string[] args)
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        var index = 1;

        if (args.Length == 0 || args[0] == "--list")
        {
            foreach (var device in devices)
            {
                var isDefault = IsDefault(enumerator, device.ID);
                Console.WriteLine($"  [{index}] {device.FriendlyName}{(isDefault ? "   ← 当前默认" : string.Empty)}");
                Console.WriteLine($"       id = {device.ID}");
                index++;
            }

            Console.WriteLine();
            Console.WriteLine("用法: DefaultDeviceProbe.exe --to <序号>");
            return 0;
        }

        if (args[0] != "--to" || args.Length < 2 || !int.TryParse(args[1], out var target))
        {
            Console.WriteLine("参数不对。用 --list 看序号，--to N 切换。");
            return 1;
        }

        index = 1;
        MMDevice? chosen = null;
        foreach (var device in devices)
        {
            if (index == target)
            {
                chosen = device;
                break;
            }

            index++;
        }

        if (chosen == null)
        {
            Console.WriteLine("序号超出范围。");
            return 1;
        }

        Console.WriteLine($"切换默认输出 → {chosen.FriendlyName}");

        var policy = (IPolicyConfig)new CPolicyConfigClient();

        // 0 = eConsole, 1 = eMultimedia, 2 = eCommunications
        for (var role = 0; role <= 2; role++)
        {
            var hr = policy.SetDefaultEndpoint(chosen.ID, role);
            Console.WriteLine($"  role {role}: 0x{hr:X8}");
        }

        Thread.Sleep(800);
        Console.WriteLine("切换后默认：" + enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName);
        return 0;
    }

    private static bool IsDefault(MMDeviceEnumerator enumerator, string id)
    {
        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID == id;
        }
        catch
        {
            return false;
        }
    }
}
