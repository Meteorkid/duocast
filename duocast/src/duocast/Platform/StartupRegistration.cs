using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace DuoCast.Platform;

/// <summary>
/// 当前用户的开机自启项（HKCU\Software\Microsoft\Windows\CurrentVersion\Run）。
///
/// 不需要管理员，不写计划任务，也不碰 HKLM；便携版换目录后下次启动会
/// 用新路径覆盖同一个值，不会留下两条。
/// </summary>
internal static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DuoCast";

    /// <summary>取当前进程的 exe 路径；单文件发布与框架依赖发布都返回宿主 exe。</summary>
    public static string? ResolveExecutablePath()
    {
        var path = Environment.ProcessPath;

        if (!string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        try
        {
            return Process.GetCurrentProcess().MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 写入或删除启动项。失败时返回 false，并把原因放在 <paramref name="error"/>，
    /// 调用方必须把 UI/设置回滚，不能假装已经生效。
    /// </summary>
    public static bool TryApply(bool enabled, string? exePath, out string? error)
    {
        error = null;

        try
        {
            if (!enabled)
            {
                using var existing = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                existing?.DeleteValue(ValueName, throwOnMissingValue: false);
                return true;
            }

            if (string.IsNullOrWhiteSpace(exePath))
            {
                error = "取不到当前程序路径。";
                return false;
            }

            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key == null)
            {
                error = "无法打开当前用户的启动项。";
                return false;
            }

            key.SetValue(ValueName, StartupCommandLine.Build(exePath), RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>读取当前注册的命令，仅用于诊断/测试。</summary>
    public static string? ReadCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch
        {
            return null;
        }
    }
}
