using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace DuoCast;

/// <summary>
/// 落盘日志 + 崩溃记录。
///
/// 为什么需要它：这是个托盘常驻程序。用户的典型反馈是「界面在跑，但没声音」，
/// 而界面上那行状态文字会被下一条消息覆盖，命令行 metrics 又只有开发者会开。
/// 留一份按天滚动的日志，出问题时能直接看「几点、哪一路、报了什么」。
///
/// 位置与 settings.json 同级：<c>%AppData%\DuoCast\logs\</c>。
/// 所有写入都吞异常——日志系统本身绝不能成为崩溃源。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly int KeepDays = 7;

    private static string _directory = string.Empty;
    private static bool _initialized;

    public static string Directory
    {
        get
        {
            if (!_initialized)
            {
                Initialize();
            }

            return _directory;
        }
    }

    public static void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        try
        {
            _directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DuoCast",
                "logs");

            System.IO.Directory.CreateDirectory(_directory);
            PruneOldFiles();
        }
        catch
        {
            _directory = string.Empty;
        }

        _initialized = true;
    }

    public static void Info(string message) => Write("info", message);

    public static void Warn(string message) => Write("warn", message);

    /// <summary>追加一行。按天分文件，失败静默。</summary>
    public static void Write(string level, string message)
    {
        Initialize();

        if (string.IsNullOrEmpty(_directory))
        {
            return;
        }

        try
        {
            var stamp = DateTime.Now;
            var file = Path.Combine(_directory, "duocast-" + stamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
            var line = stamp.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + " [" + level + "] "
                + "t" + Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture) + " "
                + message
                + Environment.NewLine;

            lock (Gate)
            {
                File.AppendAllText(file, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 磁盘满 / 无权限：日志写不进去就算了。
        }
    }

    /// <summary>
    /// 记录一次未处理异常，返回落盘路径（写不进去时返回 null，由调用方决定怎么提示）。
    /// 文件名带毫秒时间戳，同一次会话里崩多次不会互相覆盖。
    /// </summary>
    public static string? Crash(string source, Exception exception)
    {
        Initialize();

        if (string.IsNullOrEmpty(_directory))
        {
            return null;
        }

        try
        {
            var stamp = DateTime.Now;
            var file = Path.Combine(
                _directory,
                "crash-" + stamp.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".txt");

            var builder = new StringBuilder();
            builder.AppendLine("DuoCast 崩溃记录");
            builder.AppendLine("时间：" + stamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            builder.AppendLine("来源：" + source);
            builder.AppendLine("版本：" + typeof(AppLog).Assembly.GetName().Version);
            builder.AppendLine("系统：" + Platform.WindowsVersion.Describe());
            builder.AppendLine("进程：" + Environment.ProcessId + " · 64 位进程：" + Environment.Is64BitProcess);
            builder.AppendLine("运行时：" + Environment.Version);
            builder.AppendLine();
            builder.AppendLine(exception.ToString());

            lock (Gate)
            {
                File.WriteAllText(file, builder.ToString(), Encoding.UTF8);
            }

            Warn("未处理异常（" + source + "）：" + exception.GetType().Name + " " + exception.Message + " → " + file);

            return file;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>只保留最近 <see cref="KeepDays"/> 天的日志，避免常驻程序把盘写满。</summary>
    private static void PruneOldFiles()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-KeepDays);

            foreach (var path in System.IO.Directory.EnumerateFiles(_directory, "*.log"))
            {
                if (File.GetLastWriteTime(path) < cutoff)
                {
                    File.Delete(path);
                }
            }
        }
        catch
        {
            // 清理失败不影响写日志。
        }
    }
}

/// <summary>
/// 单实例守卫。
///
/// 两个进程同时跑会各自持有同一批端点：两路都在抢设备，表现为「声音忽大忽小、
/// 一路欠载」，而界面上两个窗口看起来都正常。用命名互斥量挡在启动处，
/// 第二个实例把已运行的主窗口叫到前台就退出。
/// </summary>
public static class SingleInstance
{
    private const string MutexName = @"Local\DuoCast.SingleInstance";
    private const string WindowTitle = "DuoCast · 多路音频分发器";

    private static Mutex? _mutex;

    /// <summary>拿到所有权返回 true。false 表示已有实例在跑（此时已尝试唤起它）。</summary>
    public static bool Acquire()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);

                if (createdNew)
                {
                    return true;
                }

                // 已有实例。先判断它还能不能用：卡死的实例（界面线程被设备初始化挡住、
                // 窗口一片黑、点不动）唤起多少次都还是那个黑窗口，对用户就等于「双击没反应」。
                // 这种情况下结束它，让本次启动接管——宁可重启一次，也不要「打不开」。
                if (attempt == 0 && TryTakeOverFromHungInstance())
                {
                    _mutex.Dispose();
                    _mutex = null;
                    Thread.Sleep(600);
                    continue;
                }

                ActivateExisting();
                return false;
            }
            catch
            {
                // 互斥量建不出来（极少见）时放行，总比打不开程序好。
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 旧实例卡死则结束它，由新实例接管。返回 true 表示已经清场、可以重试拿互斥量。
    ///
    /// 判定用 SendMessageTimeout(WM_NULL)：正常窗口处理它是微秒级，2 秒还没回来就是真卡死。
    /// 不用 IsHungAppWindow——它只在「队列里有消息且超时」时才为 true，
    /// 界面线程被同步 IO 直接钉住（没有新消息进来）时反而会返回 false，正是我们要抓的那种情况。
    /// 连测两次都失败才动手，避免把「恰好在忙一秒」的正常实例误杀。
    /// </summary>
    private static bool TryTakeOverFromHungInstance()
    {
        var handle = FindExistingWindow();

        if (handle == IntPtr.Zero || IsResponsive(handle))
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(handle, out var rawPid);

        if (rawPid == 0)
        {
            return false;
        }

        AppLog.Warn("已运行的实例无响应（pid " + rawPid + "，连续两次 2 秒内没处理 WM_NULL），"
            + "按「双击就该能打开」处理：结束它，由本次启动接管。");

        try
        {
            using var process = Process.GetProcessById((int)rawPid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>连续两次 2 秒内都应答，才算活着。</summary>
    private static bool IsResponsive(IntPtr handle)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (NativeMethods.SendMessageTimeout(handle, NativeMethods.WmNull, IntPtr.Zero, IntPtr.Zero,
                    NativeMethods.SmtoNormal, 2000, out _) != IntPtr.Zero)
            {
                return true;
            }

            Thread.Sleep(400);
        }

        return false;
    }

    private static IntPtr FindExistingWindow()
    {
        var handle = NativeMethods.FindWindow(null, WindowTitle);
        return handle != IntPtr.Zero ? handle : FindByProcess();
    }

    public static void Release()
    {
        try
        {
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch
        {
            // 没持有所有权时 Release 会抛，忽略。
        }

        _mutex = null;
    }

    private static void ActivateExisting()
    {
        try
        {
            var handle = FindExistingWindow();

            if (handle == IntPtr.Zero)
            {
                return;
            }

            NativeMethods.ShowWindow(handle, NativeMethods.SwRestore);
            NativeMethods.SetForegroundWindow(handle);
        }
        catch
        {
            // 唤起失败只是「没跳到前台」，不影响「已有实例在跑」这个事实。
        }
    }

    private static IntPtr FindByProcess()
    {
        foreach (var process in Process.GetProcessesByName("DuoCast"))
        {
            if (process.Id == Environment.ProcessId)
            {
                continue;
            }

            if (process.MainWindowHandle != IntPtr.Zero)
            {
                return process.MainWindowHandle;
            }
        }

        return IntPtr.Zero;
    }

    private static class NativeMethods
    {
        public const int SwRestore = 9;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        public static extern IntPtr FindWindow(string? className, string? windowName);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr handle, int command);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr handle);

        /// <summary>USER32 的「这个窗口 5 秒没处理消息」判定。</summary>
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool IsHungAppWindow(IntPtr handle);

        public const uint WmNull = 0x0000;
        public const uint SmtoNormal = 0x0000;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out IntPtr result);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    }
}

/// <summary>
/// 退出请求通道：`--quit` 让已经在跑的实例**优雅退出**。
///
/// 为什么需要：强制结束（任务管理器 / taskkill /F）不会执行 OnClosing，
/// 也就不会把默认输出从「采集用的中转端点」挪回去，用户下次开机听着音乐却没声音。
/// 走这条通道就会执行完整的关闭流程。
/// </summary>
public static class QuitSignal
{
    private const string EventName = @"Local\DuoCast.QuitRequested";

    private static EventWaitHandle? _handle;

    /// <summary>请求已运行实例退出。返回 false 表示没有实例在跑。</summary>
    public static bool Request()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(EventName, out var handle))
            {
                return false;
            }

            using (handle)
            {
                handle.Set();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>在本进程里监听退出请求（后台线程，不阻止进程退出）。</summary>
    public static void Listen(Action onQuit)
    {
        if (_handle != null)
        {
            return;
        }

        try
        {
            _handle = new EventWaitHandle(false, EventResetMode.ManualReset, EventName);
        }
        catch
        {
            return;
        }

        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    _handle.WaitOne();
                    _handle.Reset();
                    onQuit();
                }
                catch
                {
                    return;
                }
            }
        })
        {
            IsBackground = true,
            Name = "quit-signal"
        };

        thread.Start();
    }
}
