using System;
using System.IO;
using System.Text;
using System.Text.Json;
using DuoCast.Licensing;

namespace DuoCast;

/// <summary>
/// 授权记录存 %AppData%\DuoCast\license.json，与 settings.json 分开：
/// 试用到期锁定只挡「开始分发」，永不删除或改写用户的设备/EQ 设置。
/// 记录里只有服务端签发的 MSL1 租约字符串、设备令牌与最近观测时间；
/// 是否放行由 Ed25519 验签决定，改这个文件里的时间没有用。
/// </summary>
public sealed class FileLicenseStore : ILicenseStore
{
    private const long MaxFileBytes = SoftwareLicense.MaxResponseBytes;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DuoCast", "license.json");

    public LicenseLoadResult Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new LicenseLoadResult(null, null);
            }

            var info = new FileInfo(FilePath);
            if (info.Length > MaxFileBytes)
            {
                return new LicenseLoadResult(null, "授权状态文件过大，已阻止读取。");
            }

            var text = File.ReadAllText(FilePath, Encoding.UTF8);
            var record = JsonSerializer.Deserialize<LicenseRecord>(text, Options);
            return record == null
                ? new LicenseLoadResult(null, "授权状态格式无效。")
                : new LicenseLoadResult(record, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new LicenseLoadResult(null, "授权状态读取失败：" + ex.Message);
        }
    }

    public string? Save(LicenseRecord record)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(record, Options), Encoding.UTF8);
            File.Move(temporary, FilePath, true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "授权状态保存失败：" + ex.Message;
        }
    }
}