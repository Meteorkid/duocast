using System;
using System.Runtime.InteropServices;

namespace DuoCast.Platform;

/// <summary>
/// 真实 Windows 版本号。
///
/// 不能用 <c>Environment.OSVersion</c> / <c>OperatingSystem.IsWindowsVersionAtLeast</c>：
/// 没有在应用程序清单里声明 supportedOS 时，系统会把版本号兼容性伪装成 6.2.9200（Build 9200）。
/// 于是「按 App 采集需要 Build 20348+」这条门槛在所有机器上都会判成不支持——
/// 功能明明可用却被自己挡在门外。<c>RtlGetVersion</c> 不受这层伪装影响。
///
/// 这条判据直接决定 F6 是否报错，所以单独拎出来，别散落在各处。
/// </summary>
public static class WindowsVersion
{
    private static readonly Lazy<(int Major, int Minor, int Build)> Current =
        new(Query, isThreadSafe: true);

    public static int Build => Current.Value.Build;

    public static bool AtLeast(int build) => Build >= build;

    /// <summary>「10.0.26100」这样的版本串，写日志与崩溃记录用。</summary>
    public static string Describe()
    {
        var value = Current.Value;
        return value.Major + "." + value.Minor + "." + value.Build;
    }

    private static (int Major, int Minor, int Build) Query()
    {
        try
        {
            var info = new OsVersionInfoEx { Size = Marshal.SizeOf<OsVersionInfoEx>() };

            if (RtlGetVersion(ref info) == 0)
            {
                return (info.Major, info.Minor, info.Build);
            }
        }
        catch
        {
            // 拿不到就退化，下面用托管 API 兜底。
        }

        var fallback = Environment.OSVersion.Version;
        return (fallback.Major, fallback.Minor, fallback.Build);
    }

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int RtlGetVersion(ref OsVersionInfoEx versionInfo);

    /// <summary>RTL_OSVERSIONINFOEXW。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OsVersionInfoEx
    {
        public int Size;
        public int Major;
        public int Minor;
        public int Build;
        public int PlatformId;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string ServicePack;

        public short ServicePackMajor;
        public short ServicePackMinor;
        public short SuiteMask;
        public byte ProductType;
        public byte Reserved;
    }
}
