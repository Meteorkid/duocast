using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using NAudio.CoreAudioApi;

namespace AudioProbe;

/// <summary>
/// 音频会话探针：回答「现在到底有没有声音、声音在哪个端点」。
///
/// DuoCast 的系统回环采的是**默认输出端点**，所以电平一直为 0 时，
/// 要区分三种情况：没人放声音 / 声音走了别的端点 / 采集链路坏了。
/// 这个工具把每个 Render 端点的会话和峰值都列出来，一眼就能分清。
///
/// 用法: AudioProbe.exe [采样秒数，默认 6]
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        // 先处理静音指令：用来验证「静音会话后，进程回环还能不能采到声音」。
        if (args.Length >= 2 && (args[0] == "--mute" || args[0] == "--unmute")
            && int.TryParse(args[1], out var mutePid))
        {
            return SetMute(mutePid, args[0] == "--mute");
        }

        // 清场用：把所有 Render 端点上被静音的会话全部放开。
        // DuoCast 的「静音原输出」若在进程被强杀时没来得及恢复，就会留下这种状态，
        // 表现为「软件关了但播放器一直没声音」。
        if (args.Length >= 1 && args[0] == "--unmute-all")
        {
            return UnmuteAll();
        }

        var seconds = args.Length > 0 && int.TryParse(args[0], out var s) ? s : 6;

        using var enumerator = new MMDeviceEnumerator();
        var defaultId = string.Empty;

        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = def.ID;
            Console.WriteLine($"默认输出端点（Multimedia）：{def.FriendlyName}");
        }
        catch (Exception ex)
        {
            Console.WriteLine("取默认端点失败：" + ex.Message);
        }

        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .ToList();

        Console.WriteLine($"活动 Render 端点 {devices.Count} 个\n");

        var samples = new List<(string Device, string Session, float Peak, string State, bool Muted)>();
        var devicePeak = new Dictionary<string, float>();

        for (var round = 0; round < seconds; round++)
        {
            foreach (var device in devices)
            {
                float master;
                try
                {
                    master = device.AudioMeterInformation.MasterPeakValue;
                }
                catch
                {
                    master = -1;
                }

                if (!devicePeak.TryGetValue(device.ID, out var best) || master > best)
                {
                    devicePeak[device.ID] = master;
                }

                if (round != 0)
                {
                    device.Dispose();
                    continue;
                }

                var sessionCount = 0;
                try
                {
                    // NAudio 的 SessionCollection 没有 GetEnumerator，只能按索引取。
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        sessionCount++;
                        var name = "(系统声音)";
                        var state = "?";

                        try
                        {
                            var pid = (int)session.GetProcessID;
                            if (pid > 0)
                            {
                                try
                                {
                                    using var process = Process.GetProcessById(pid);
                                    name = process.ProcessName + " (pid " + pid + ")";
                                }
                                catch
                                {
                                    name = "pid " + pid;
                                }
                            }
                        }
                        catch
                        {
                            // 系统会话取不到 pid
                        }

                        try
                        {
                            state = session.State.ToString();
                        }
                        catch
                        {
                            // 会话可能刚失效
                        }

                        bool muted;
                        try { muted = session.SimpleAudioVolume.Mute; } catch { muted = false; }

                        samples.Add((device.FriendlyName, name, session.AudioMeterInformation.MasterPeakValue, state, muted));                    }
                }
                catch (Exception ex)
                {
                    samples.Add((device.FriendlyName, "(枚举失败: " + ex.Message + ")", -1, "?", false));
                }

                if (sessionCount == 0)
                {
                    samples.Add((device.FriendlyName, "(无会话)", 0, "-", false));
                }

                device.Dispose();
            }

            if (round == 0)
            {
                Console.WriteLine("会话清单（峰值取枚举瞬间）:");
                foreach (var (device, session, peak, state, muted) in samples)
                {
                    Console.WriteLine($"  [{device}] {session}  峰值 {peak:F4}  状态 {state}"
                        + (muted ? "  ★已静音" : string.Empty));
                }

                Console.WriteLine("\n开始逐秒采样各端点的 MasterPeakValue（端点混音后的总峰值）…");
            }

            if (round > 0)
            {
                Thread.Sleep(1000);
                var moving = devicePeak.Where(kv => kv.Value > 0.001f).ToList();
                Console.WriteLine($"  第 {round} 秒：最高 "
                    + $"{devicePeak.Values.DefaultIfEmpty(0).Max():F4}"
                    + (moving.Count > 0 ? "（有端点在有声音）" : "（全部端点静音）"));
            }
        }

        Console.WriteLine("\n各端点采样期间的最高峰值：");
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            var mark = device.ID == defaultId ? " ← 默认（DuoCast 采这个）" : string.Empty;
            devicePeak.TryGetValue(device.ID, out var peak);
            Console.WriteLine($"  {device.FriendlyName}：{peak:F4}{mark}");
            device.Dispose();
        }

        var loudest = devicePeak.OrderByDescending(kv => kv.Value).FirstOrDefault();
        Console.WriteLine();

        if (loudest.Value > 0.001f)
        {
            Console.WriteLine(loudest.Key == defaultId
                ? "结论：声音就在默认端点上，回环应该能采到；如果 DuoCast 电平仍是 0，问题在采集链路。"
                : "结论：声音走在**非默认**端点，DuoCast 采的是默认端点，所以电平为 0。");
        }
        else
        {
            Console.WriteLine("结论：采样期间所有端点都没有声音（没有任何程序在放音频，或播放器处于暂停）。");
        }

        return 0;
    }

    /// <summary>把所有 Render 端点上处于静音状态的会话放开。</summary>
    private static int UnmuteAll()
    {
        using var enumerator = new MMDeviceEnumerator();
        var changed = 0;

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            try
            {
                var sessions = device.AudioSessionManager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    if (!session.SimpleAudioVolume.Mute)
                    {
                        continue;
                    }

                    session.SimpleAudioVolume.Mute = false;
                    changed++;

                    var who = "pid " + (int)session.GetProcessID;
                    try
                    {
                        if ((int)session.GetProcessID > 0)
                        {
                            using var process = Process.GetProcessById((int)session.GetProcessID);
                            who = process.ProcessName + " (pid " + process.Id + ")";
                        }
                        else
                        {
                            who = "系统声音";
                        }
                    }
                    catch
                    {
                        // 进程已退出，保留 pid 描述
                    }

                    Console.WriteLine($"  [恢复] {device.FriendlyName} 上的 {who}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  枚举 {device.FriendlyName} 失败：{ex.Message}");
            }

            device.Dispose();
        }

        Console.WriteLine(changed == 0 ? "没有发现被静音的会话" : $"共恢复 {changed} 个会话");
        return 0;
    }

    /// <summary>静音 / 恢复某进程在所有 Render 端点上的音频会话。</summary>
    private static int SetMute(int pid, bool mute)
    {
        using var enumerator = new MMDeviceEnumerator();
        var changed = 0;

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            try
            {
                var sessions = device.AudioSessionManager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    if ((int)session.GetProcessID != pid)
                    {
                        continue;
                    }

                    session.SimpleAudioVolume.Mute = mute;
                    changed++;
                    Console.WriteLine($"  [{(mute ? "静音" : "恢复")}] {device.FriendlyName} 上的 pid {pid}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  枚举 {device.FriendlyName} 失败：{ex.Message}");
            }

            device.Dispose();
        }

        Console.WriteLine(changed == 0 ? $"pid {pid} 没有音频会话" : $"共处理 {changed} 个会话");
        return 0;
    }
}
