using System;
using System.IO;
using System.Text.Json;
using DuoCast.Licensing;

namespace DuoCast;

/// <summary>
/// 授权状态存 %AppData%\DuoCast\license.json，与 settings.json 分开：
/// 试用到期锁定只挡「开始分发」，永不删除或改写用户的设备/EQ 设置。
/// </summary>
public static class LicenseStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DuoCast", "license.json");

    public static LicenseState Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var state = JsonSerializer.Deserialize<LicenseState>(File.ReadAllText(FilePath), Options);
                if (state != null && !string.IsNullOrWhiteSpace(state.DeviceId))
                {
                    state.FirstSeenAt ??= DateTimeOffset.UtcNow;
                    return state;
                }
            }
        }
        catch
        {
            // 授权文件损坏不阻止启动：按新设备走 trial，设置文件不受影响。
        }

        var fresh = new LicenseState
        {
            DeviceId = Guid.NewGuid().ToString("N"),
            FirstSeenAt = DateTimeOffset.UtcNow
        };
        Save(fresh);
        return fresh;
    }

    public static void Save(LicenseState state)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, Options));
            File.Move(temporary, FilePath, true);
        }
        catch
        {
            // 写盘失败不影响正在进行的分发，下次启动会重新走 trial/refresh。
        }
    }
}
