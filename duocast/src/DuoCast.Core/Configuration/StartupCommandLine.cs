using System;

namespace DuoCast;

/// <summary>
/// 开机自启命令行。单独放在 Core 里，路径带空格、带引号这类边界可以单测，
/// 不用真的去写注册表。
/// </summary>
public static class StartupCommandLine
{
    /// <summary>托盘启动参数：窗口只创建到托盘，不主动弹到前台。</summary>
    public const string AutostartArgument = "--autostart";

    /// <summary>
    /// 生成 HKCU\...\Run 里的命令行。exe 路径必须带引号，
    /// 否则 <c>C:\Program Files\DuoCast\DuoCast.exe</c> 会被拆成两个参数。
    /// </summary>
    public static string Build(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new ArgumentException("程序路径不能为空。", nameof(exePath));
        }

        var path = exePath.Trim();

        // Windows 文件名不能包含双引号；这里只做防御，避免手改配置把命令拼坏。
        if (path.Contains('"'))
        {
            throw new ArgumentException("程序路径不能包含双引号。", nameof(exePath));
        }

        return "\"" + path + "\" " + AutostartArgument;
    }
}
