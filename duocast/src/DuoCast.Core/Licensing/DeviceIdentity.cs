using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DuoCast.Licensing;

/// <summary>
/// 本机设备身份（与 XNook Windows 一致）：优先取
/// <c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c> 的 SHA-256 十六进制哈希；
/// 取不到时在本地保存随机 UUID 再哈希，不能每次启动重新生成。
/// 原始硬件标识不离开机器，上传给服务端的只有 64 位小写十六进制哈希。
/// </summary>
public static class DeviceIdentity
{
    public static string GetDeviceId(string? fallbackDirectory = null)
    {
        try
        {
            var machineGuid = ReadMachineGuid();
            if (!string.IsNullOrWhiteSpace(machineGuid))
            {
                return HashHex(machineGuid.ToLowerInvariant());
            }
        }
        catch
        {
            // 读不到注册表就走本地持久化标识。
        }

        try
        {
            var directory = fallbackDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DuoCast");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "device-id");
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path, Encoding.UTF8);
                if (!string.IsNullOrWhiteSpace(existing))
                {
                    return HashHex(existing.Trim());
                }
            }

            var fresh = Guid.NewGuid().ToString("D");
            File.WriteAllText(path, fresh, Encoding.UTF8);
            return HashHex(fresh);
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string HashHex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string? ReadMachineGuid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var value = Microsoft.Win32.Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null);
        return value as string;
    }
}