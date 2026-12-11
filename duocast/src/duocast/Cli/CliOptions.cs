using System;
using System.Collections.Generic;
using System.Globalization;

namespace DuoCast;

/// <summary>
/// 命令行入口（规格 §7）。不点界面也能跑，便于脚本化与排障。
/// </summary>
public sealed class CliOptions
{
    public bool System { get; private set; }

    public string? Play { get; private set; }

    public int? Channels { get; private set; }

    public List<int> TapApps { get; } = new();

    public bool ProbeOutputs { get; private set; }

    public int? CloseWindowSeconds { get; private set; }

    /// <summary>让已经在运行的实例优雅退出（走正常关闭流程，会恢复默认设备）。</summary>
    public bool Quit { get; private set; }

    /// <summary>由开机启动项拉起：只创建托盘，不主动弹出控制面板。</summary>
    public bool AutoStart { get; private set; }

    /// <summary>是否有需要在窗口里执行的动作（用于决定要不要 Show 之后自动开始）。</summary>
    public bool HasActions => System || Play != null || Channels != null || TapApps.Count > 0 || CloseWindowSeconds != null;

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--system":
                    options.System = true;
                    break;

                case "--probe-outputs":
                    options.ProbeOutputs = true;
                    break;

                case "--quit":
                    options.Quit = true;
                    break;

                case "--autostart":
                    options.AutoStart = true;
                    break;

                case "--play":
                    options.Play = Next(args, ref i);
                    break;

                case "--channels":
                    if (int.TryParse(Next(args, ref i), NumberStyles.Integer, CultureInfo.InvariantCulture, out var channels))
                    {
                        options.Channels = Math.Clamp(channels, 1, Audio.AudioEngine.MaxChannels);
                    }

                    break;

                case "--tap-apps":
                    var value = Next(args, ref i);

                    if (!string.IsNullOrEmpty(value))
                    {
                        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                            {
                                options.TapApps.Add(pid);
                            }
                        }
                    }

                    break;

                case "--close-window":
                    if (int.TryParse(Next(args, ref i), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
                    {
                        options.CloseWindowSeconds = seconds;
                    }

                    break;
            }
        }

        return options;
    }

    private static string? Next(string[] args, ref int index)
    {
        if (index + 1 >= args.Length)
        {
            return null;
        }

        index++;
        return args[index];
    }
}
