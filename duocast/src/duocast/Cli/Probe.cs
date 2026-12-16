using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using DuoCast.Audio;

namespace DuoCast;

/// <summary>一个端点的自检结果。</summary>
public sealed class ProbeResult
{
    public string Name { get; init; } = string.Empty;

    public long Frames { get; set; }

    public string? Error { get; init; }

    public bool Ok => Error == null && Frames > 0;
}

/// <summary>
/// 输出端点自检（规格 §7 / §3.8）。
///
/// 判据不是「流能不能启动」，而是「WASAPI 有没有真的来拉数据」——
/// 蓝牙链路被系统挂起时 WasapiOut 照样 Play() 成功，然后一次回调都不来，
/// 这正是「界面在跑、耳机没声」的成因。
///
/// 与 mac 版一致分两阶段：先逐个单独试，再把全部端点同时打开。
/// 单测通过只能说明端点本身正常；「两副耳机能不能同时出声」只有在同时打开时才暴露，
/// 所以第二阶段才是真正回答问题的那一步。
/// </summary>
public static class Probe
{
    /// <summary>界面按钮用：只测当前选中的那几路，逐个 0.8 秒。</summary>
    public static List<ProbeResult> MeasureSelected(IReadOnlyList<DeviceEntry> devices, double seconds = 0.8)
    {
        var results = new List<ProbeResult>();

        foreach (var device in devices)
        {
            results.Add(Measure(device, seconds));
        }

        return results;
    }

    /// <summary>
    /// CLI 用：两阶段，逐个 + 同时。
    /// 阶段 1 每路 0.6 秒、阶段 2 全部同时 1.2 秒，与 mac 的 OutputProbe.swift 相同；
    /// 界面按钮走 <see cref="MeasureSelected"/> 的 0.8 秒，与 mac 的 AppModel 自检按钮一致。
    /// </summary>
    public static int Run()
    {
        ConsoleBridge.Attach();

        var devices = Devices.Render();

        if (devices.Count == 0)
        {
            Console.WriteLine("[probe] 没有可用的输出端点。");
            return 1;
        }

        Console.WriteLine("[probe] 端点数量：" + devices.Count);

        var healthy = 0;

        Console.WriteLine("[probe] 阶段 1：逐个单独打开 0.6 s");

        var singles = new List<ProbeResult>();

        foreach (var device in devices)
        {
            var result = Measure(device, 0.6);
            singles.Add(result);

            if (result.Ok)
            {
                healthy++;
            }

            Console.WriteLine("[probe]   " + device.Name + " → " + Describe(result));
            // 顺带把端点 ID 打出来：配置按 MMDevice.ID 持久化，排查时要对得上号。
            Console.WriteLine("          id = " + device.Id);
        }

        Console.WriteLine("[probe] 阶段 2：全部端点同时打开 1.2 s");

        var together = MeasureTogether(devices, 1.2);

        for (var i = 0; i < devices.Count; i++)
        {
            var result = together[i];
            var single = singles[i];

            var note = single.Ok && !result.Ok
                ? "（单独正常、同时无声：多设备争用或蓝牙只维持一路 A2DP）"
                : string.Empty;

            Console.WriteLine("[probe]   " + devices[i].Name + " → " + Describe(result) + note);
        }

        var concurrent = 0;
        foreach (var result in together)
        {
            if (result.Ok)
            {
                concurrent++;
            }
        }

        Console.WriteLine("[probe] 结论：单独 " + healthy + "/" + devices.Count +
                          " 个端点真的在拉数据；同时 " + concurrent + "/" + devices.Count + " 个。");

        return healthy > 0 ? 0 : 2;
    }

    private static string Describe(ProbeResult result)
    {
        if (result.Error != null)
        {
            return "打开失败：" + result.Error;
        }

        return result.Ok ? "正常，拉取 " + result.Frames + " 帧" : "无数据流（设备被挂起或链路未建立）";
    }

    /// <summary>单独测一个端点。</summary>
    public static ProbeResult Measure(DeviceEntry device, double seconds)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var endpoint = enumerator.GetDevice(device.Id);

            var counter = new CountingProvider(48000, 2);
            using var output = new WasapiOut(endpoint, AudioClientShareMode.Shared, false, 100);
            output.Init(counter);
            output.Play();

            Thread.Sleep((int)(seconds * 1000));

            output.Stop();
            return new ProbeResult { Name = device.Name, Frames = counter.Frames };
        }
        catch (Exception ex)
        {
            return new ProbeResult { Name = device.Name, Error = ex.Message };
        }
    }

    /// <summary>
    /// 同时打开全部端点。先全部 Play 再统一计时，否则先开的那个已经把时间跑完了，
    /// 「同时」这个前提就不成立。
    /// </summary>
    public static List<ProbeResult> MeasureTogether(IReadOnlyList<DeviceEntry> devices, double seconds)
    {
        var results = new List<ProbeResult>(devices.Count);
        var open = new List<(WasapiOut Output, CountingProvider Counter, int Index)>();
        var enumerators = new List<MMDeviceEnumerator>();
        var endpoints = new List<MMDevice>();

        for (var i = 0; i < devices.Count; i++)
        {
            var device = devices[i];

            try
            {
                var enumerator = new MMDeviceEnumerator();
                var endpoint = enumerator.GetDevice(device.Id);
                var counter = new CountingProvider(48000, 2);
                var output = new WasapiOut(endpoint, AudioClientShareMode.Shared, false, 100);

                output.Init(counter);
                output.Play();

                enumerators.Add(enumerator);
                endpoints.Add(endpoint);
                open.Add((output, counter, i));
                results.Add(new ProbeResult { Name = device.Name });
            }
            catch (Exception ex)
            {
                results.Add(new ProbeResult { Name = device.Name, Error = ex.Message });
            }
        }

        Thread.Sleep((int)(seconds * 1000));

        foreach (var (output, counter, index) in open)
        {
            try
            {
                output.Stop();
            }
            catch
            {
                // 设备在自检途中被拔掉时 Stop 可能抛异常，帧数已经拿到了。
            }

            results[index].Frames = counter.Frames;

            output.Dispose();
        }

        foreach (var endpoint in endpoints)
        {
            endpoint.Dispose();
        }

        foreach (var enumerator in enumerators)
        {
            enumerator.Dispose();
        }

        return results;
    }

    private sealed class CountingProvider : IWaveProvider
    {
        private readonly byte[] _silence;
        private long _frames;

        public CountingProvider(int sampleRate, int channels)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _silence = new byte[WaveFormat.AverageBytesPerSecond / 50];
        }

        public WaveFormat WaveFormat { get; }

        public long Frames => Interlocked.Read(ref _frames);

        public int Read(byte[] buffer, int offset, int count)
        {
            var bytes = Math.Min(count, _silence.Length);
            Buffer.BlockCopy(_silence, 0, buffer, offset, bytes);
            Interlocked.Add(ref _frames, bytes / WaveFormat.BlockAlign);
            return bytes;
        }
    }
}

/// <summary>
/// WinExe 没有控制台。要让 <c>--probe-outputs</c> 能往调用方的终端打字，
/// 得先 AttachConsole 再显式重设 stdout。
/// </summary>
public static class ConsoleBridge
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    public static void Attach()
    {
        try
        {
            if (!AttachConsole(AttachParentProcess))
            {
                AllocConsole();
            }

            var stdout = Console.OpenStandardOutput();
            var writer = new StreamWriter(stdout, new UTF8Encoding(false)) { AutoFlush = true };
            Console.SetOut(writer);
        }
        catch
        {
            // 拿不到控制台就静默：探测结果不影响主流程。
        }
    }
}
