using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace DuoCast.Audio;

/// <summary>
/// 一个「App」的音频会话集合。同一可执行文件的多个进程（浏览器渲染进程、Electron helper）
/// 归并成一条，采集时把组内所有 PID 都交给进程回环。
/// </summary>
public sealed class AudioAppEntry
{
    public AudioAppEntry(string key, string name, string executable, IReadOnlyList<int> pids, float peak)
    {
        Key = key;
        Name = name;
        Executable = executable;
        Pids = pids;
        Peak = peak;
    }

    /// <summary>稳定键：可执行文件完整路径（小写）；路径不可读时退回进程名。</summary>
    public string Key { get; }

    /// <summary>给用户看的名字，优先文件版本信息里的 FileDescription / ProductName。</summary>
    public string Name { get; }

    /// <summary>可执行文件名，如 chrome.exe；用于旧配置按进程名兜底匹配。</summary>
    public string Executable { get; }

    /// <summary>当前属于这个 App 的所有进程；进程回环会按 PID 逐个采集再求和。</summary>
    public IReadOnlyList<int> Pids { get; }

    public float Peak { get; }

    public bool IsPlaying => Peak > 0.0005f;

    public string Display => IsPlaying ? Name + " · 正在出声" : Name;

    public string Detail
    {
        get
        {
            var processText = Pids.Count > 1 ? Pids.Count + " 个进程" : Executable;
            return IsPlaying ? processText + " · 正在出声" : processText;
        }
    }
}

/// <summary>
/// 当前有音频会话的 App 列表。
///
/// 枚举范围是**全部 Active 输出端点**，不是只枚举默认端点：一个 App 的输出可能被用户
/// 留在蓝牙耳机上，而系统默认是扬声器；只看默认端点会漏掉它。
/// 选定 App 若当前没有会话，进程回环会启不来，规格要求启动前直接报错，
/// 而不是静默输出静音（见 <see cref="AnyHasSession"/>）。
/// </summary>
public static class ProcessAudio
{
    private const float PlayingThreshold = 0.0005f;

    public static List<AudioAppEntry> ListApps()
    {
        var groups = new Dictionary<string, MutableApp>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var session in Sessions.EnumerateAllRender())
            {
                using (session)
                {
                    var pid = session.ProcessId;
                    if (pid <= 0 || pid == Environment.ProcessId)
                    {
                        continue;
                    }

                    var identity = Identify(pid);
                    if (identity == null)
                    {
                        continue;
                    }

                    if (!groups.TryGetValue(identity.Key, out var group))
                    {
                        group = new MutableApp(identity.Key, identity.Name, identity.Executable);
                        groups.Add(identity.Key, group);
                    }

                    group.Pids.Add(pid);

                    if (session.Peak > group.Peak)
                    {
                        group.Peak = session.Peak;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // 会话层不可用时返回空列表，界面会提示「当前没有音频活动」。
            DuoCast.AppLog.Warn("枚举 App 音频会话失败：" + ex.GetType().Name + " " + ex.Message);
        }

        return groups.Values
            .Select(group => new AudioAppEntry(
                group.Key,
                group.Name,
                group.Executable,
                group.Pids.OrderBy(pid => pid).ToArray(),
                group.Peak))
            .OrderByDescending(entry => entry.IsPlaying)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>兼容旧调用点：按 App 归并后的列表。</summary>
    public static List<AudioAppEntry> List() => ListApps();

    /// <summary>
    /// 这些 PID 里是否至少有一个在任意输出端点上还有音频会话。
    ///
    /// 这条判据是规格 F6 的硬要求：进程回环对「没有会话的进程」会照样激活成功，
    /// 然后一声不响地输出静音——用户看到界面在跑、耳机没声，无从判断。
    /// 所以启动前必须先问一句「它到底有没有会话」，没有就直接报错。
    /// </summary>
    public static bool AnyHasSession(IEnumerable<int> processIds)
    {
        var wanted = new HashSet<int>(processIds);

        if (wanted.Count == 0)
        {
            return false;
        }

        try
        {
            var seen = new List<string>();

            foreach (var session in Sessions.EnumerateAllRender())
            {
                using (session)
                {
                    seen.Add(session.ProcessId + ":" + session.Peak.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));

                    if (wanted.Contains(session.ProcessId))
                    {
                        return true;
                    }
                }
            }

            if (Environment.GetEnvironmentVariable("DUOCAST_DEBUG") == "1")
            {
                Console.Error.WriteLine("[debug] 会话列表 " + string.Join(", ", seen) + " / 期望 " + string.Join(",", wanted));
            }
        }
        catch
        {
            // 会话层不可用时不做否决：宁可放行（由饿死检测兜底），也不要误伤。
            return true;
        }

        return false;
    }

    /// <summary>
    /// 按持久化的 App 键恢复当前 PID。键优先匹配可执行文件路径；
    /// 旧配置只有进程名时，再按显示名/可执行名兜底。
    /// </summary>
    public static int[] ResolvePids(IEnumerable<string> keys, IEnumerable<string> names)
    {
        var wantedKeys = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        var wantedNames = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var pids = new List<int>();

        foreach (var app in ListApps())
        {
            var matches = wantedKeys.Contains(app.Key)
                || wantedNames.Contains(app.Name)
                || wantedNames.Contains(app.Executable);

            if (matches)
            {
                pids.AddRange(app.Pids);
            }
        }

        return pids.Distinct().OrderBy(pid => pid).ToArray();
    }

    /// <summary>旧版只按进程名恢复；保留给命令行与兼容路径。</summary>
    public static int[] ResolvePids(IEnumerable<string> names)
    {
        return ResolvePids(Array.Empty<string>(), names);
    }

    /// <summary>PID → 稳定 App 键。命令行 --tap-apps 与运行态迁移用。</summary>
    public static string? KeyForPid(int pid) => Identify(pid)?.Key;

    /// <summary>PID → 显示名。命令行 --tap-apps 与日志用。</summary>
    public static string? NameForPid(int pid) => Identify(pid)?.Name;

    private static AppIdentity? Identify(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var processName = process.ProcessName;

            string? path = null;

            try
            {
                path = process.MainModule?.FileName;
            }
            catch
            {
                // 保护进程/权限不足时拿不到路径，退回进程名。
            }

            var key = !string.IsNullOrWhiteSpace(path)
                ? path.Trim().ToLowerInvariant()
                : processName.ToLowerInvariant();

            var executable = !string.IsNullOrWhiteSpace(path)
                ? Path.GetFileName(path)
                : processName + ".exe";

            var name = FriendlyName(path, processName);
            return new AppIdentity(key, name, executable);
        }
        catch
        {
            // 进程刚好退出，或没有权限读取。
            return null;
        }
    }

    private static string FriendlyName(string? path, string processName)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);

                foreach (var candidate in new[] { info.FileDescription, info.ProductName })
                {
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        return candidate.Trim();
                    }
                }
            }
            catch
            {
                // 文件版本信息读不到时退回进程名。
            }
        }

        return processName;
    }

    private sealed class AppIdentity
    {
        public AppIdentity(string key, string name, string executable)
        {
            Key = key;
            Name = name;
            Executable = executable;
        }

        public string Key { get; }

        public string Name { get; }

        public string Executable { get; }
    }

    private sealed class MutableApp
    {
        public MutableApp(string key, string name, string executable)
        {
            Key = key;
            Name = name;
            Executable = executable;
        }

        public string Key { get; }

        public string Name { get; }

        public string Executable { get; }

        public HashSet<int> Pids { get; } = new();

        public float Peak { get; set; }
    }
}
