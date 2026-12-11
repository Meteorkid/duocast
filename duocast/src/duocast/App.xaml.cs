using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace DuoCast;

public partial class App : Application
{
    private bool _ownsSingleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var options = CliOptions.Parse(e.Args);

        // 需要在终端里看到输出的场景（--probe-outputs / DUOCAST_DEBUG=1）先挂上父进程的控制台。
        if (options.ProbeOutputs || Environment.GetEnvironmentVariable("DUOCAST_DEBUG") == "1")
        {
            ConsoleBridge.Attach();
        }

        AppLog.Initialize();
        InstallCrashHandlers();

        // --probe-outputs 是纯自检：开窗没意义，跑完就退。也不参与单实例判定，
        // 因为它只短暂占用端点（共享模式），主界面在跑的时候照样可以自检。
        if (options.ProbeOutputs)
        {
            Shutdown(Probe.Run());
            return;
        }

        // --quit：让已经运行的实例走正常关闭流程（会恢复默认输出设备）。
        // 不参与单实例判定，否则会被「已有实例」这条路径直接吞掉。
        if (options.Quit)
        {
            var delivered = QuitSignal.Request();
            AppLog.Info(delivered
                ? "已向运行中的实例发送退出请求（--quit）。"
                : "收到 --quit，但当前没有运行中的实例。");

            Shutdown(delivered ? 0 : 2);
            return;
        }

        if (!SingleInstance.Acquire())
        {
            // 已有实例：上面的 Acquire 已经把它的窗口叫到前台，这里安静退出。
            Shutdown(0);
            return;
        }

        _ownsSingleInstance = true;
        AppLog.Info("启动 v" + typeof(App).Assembly.GetName().Version
            + " · Windows " + Platform.WindowsVersion.Describe()
            + " · 日志目录 " + AppLog.Directory);

        var window = new MainWindow { PendingOptions = options };
        MainWindow = window;

        if (options.AutoStart)
        {
            // 先按隐藏/最小化配置好再 Show，减少登录时的一帧窗口闪烁。
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.WindowState = WindowState.Minimized;
        }

        window.Show();

        // 开机自启只把控制面板收进托盘：登录后不应该突然弹一个窗口，
        // 也不应该自动开始分发（那会在用户还没坐好时直接出声）。
        if (options.AutoStart)
        {
            window.HideToTray();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstance)
        {
            AppLog.Info("退出，代码 " + e.ApplicationExitCode);
            SingleInstance.Release();
        }

        base.OnExit(e);
    }

    /// <summary>
    /// 三个入口都要挂：界面线程异常 / 后台线程异常 / 忘记 await 的任务异常。
    /// 前两个是致命的，必须落盘再走；任务异常只记录，不让它把进程带走。
    /// </summary>
    private void InstallCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            var path = AppLog.Crash("界面线程", args.Exception);
            args.Handled = true;
            ReportCrash(path, args.Exception);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
            {
                AppLog.Crash("后台线程" + (args.IsTerminating ? "（进程将结束）" : string.Empty), exception);
            }
            else
            {
                AppLog.Crash("后台线程", new Exception(args.ExceptionObject?.ToString() ?? "(未知)"));
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Crash("未观察的任务", args.Exception);
            args.SetObserved();
        };
    }

    private static void ReportCrash(string? path, Exception exception)
    {
        try
        {
            var detail = path == null
                ? "（日志目录不可写，未能保存详情）"
                : "详情已保存到：\n" + path;

            MessageBox.Show(
                "发生未处理的异常，本次操作已中止：\n\n"
                + exception.GetType().Name + "：" + exception.Message
                + "\n\n" + detail,
                "DuoCast",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch
        {
            // 连弹窗都失败就别再折腾了。
        }
    }
}
