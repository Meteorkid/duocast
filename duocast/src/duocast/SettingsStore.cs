using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DuoCast;

/// <summary>
/// settings.json 的读写。路径固定在 %AppData%\DuoCast\。
/// 写入走「临时文件 + 覆盖改名」，避免断电/崩溃时留下半个文件把下次启动搞坏。
/// 任何异常都吞掉：设置读不到只是回到默认值，不应该阻止程序启动。
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DuoCast",
        "settings.json");

    /// <summary>上次 Load 的损坏提示；供启动界面显示。正常读取时为 null。</summary>
    public static string? LastLoadWarning { get; private set; }

    public static AppSettings Load(string? path = null)
    {
        LastLoadWarning = null;
        var filePath = path ?? FilePath;

        try
        {
            if (!File.Exists(filePath))
            {
                var fresh = new AppSettings();
                fresh.Normalize();
                return fresh;
            }

            var json = File.ReadAllText(filePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch (Exception ex)
        {
            // 解析失败时保留现场：把损坏文件改名备份，再回退默认。
            // 直接覆盖会让用户永远找不回原来的音量/设备配置。
            string? backup = null;

            try
            {
                if (File.Exists(filePath))
                {
                    var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    backup = filePath + ".corrupt-" + stamp;
                    var suffix = 1;

                    while (File.Exists(backup))
                    {
                        backup = filePath + ".corrupt-" + stamp + "-" + suffix++;
                    }

                    File.Move(filePath, backup);
                }
            }
            catch
            {
                backup = null;
            }

            LastLoadWarning = backup != null
                ? "设置文件损坏，已备份为 " + Path.GetFileName(backup) + "，并恢复默认设置。"
                : "设置文件损坏，已恢复默认设置（原文件备份失败）。";

            try
            {
                AppLog.Warn("读取设置失败：" + ex.Message + "；" + LastLoadWarning);
            }
            catch
            {
                // 日志失败不能反过来影响启动。
            }

            var fallback = new AppSettings();
            fallback.Normalize();
            return fallback;
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        try
        {
            var filePath = path ?? FilePath;
            var directory = Path.GetDirectoryName(filePath);

            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(settings, Options);
            var temporary = filePath + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, filePath, true);
        }
        catch
        {
            // 设置写盘失败不影响正在进行的分发。
        }
    }
}
