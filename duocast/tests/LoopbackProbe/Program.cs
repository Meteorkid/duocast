using System;
using System.Linq;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LoopbackProbe;

/// <summary>
/// 系统回环对照实验：用 NAudio 自带的 WasapiLoopbackCapture 采默认端点，
/// 看能不能拿到真实电平。DuoCast 的 Audio/LoopbackCapture 是自写的（为了把
/// 100 ms 缓冲压到 10–20 ms），如果这里能采到、那边采不到，问题就在自写实现里。
///
/// 用法: LoopbackProbe.exe [秒数，默认 4]
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var seconds = args.Length > 0 && int.TryParse(args[0], out var s) ? s : 4;

        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        Console.WriteLine($"默认端点：{device.FriendlyName}");
        Console.WriteLine($"端点混音峰值（开始前）：{device.AudioMeterInformation.MasterPeakValue:F4}");
        Console.WriteLine($"端点格式：{device.AudioClient.MixFormat}");

        var peak = 0f;
        var frames = 0L;
        var callbacks = 0;

        using var capture = new WasapiLoopbackCapture(device);
        Console.WriteLine($"采集格式：{capture.WaveFormat}");

        capture.DataAvailable += (_, e) =>
        {
            callbacks++;
            frames += e.BytesRecorded / (capture.WaveFormat.BitsPerSample / 8) / capture.WaveFormat.Channels;

            if (capture.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                for (var i = 0; i + 3 < e.BytesRecorded; i += 4)
                {
                    var v = Math.Abs(BitConverter.ToSingle(e.Buffer, i));
                    if (v > peak) peak = v;
                }
            }
            else if (capture.WaveFormat.BitsPerSample == 16)
            {
                for (var i = 0; i + 1 < e.BytesRecorded; i += 2)
                {
                    var v = Math.Abs(BitConverter.ToInt16(e.Buffer, i) / 32768f);
                    if (v > peak) peak = v;
                }
            }
        };

        capture.StartRecording();
        var start = DateTime.Now;

        while ((DateTime.Now - start).TotalSeconds < seconds)
        {
            Thread.Sleep(250);
            var endpointPeak = device.AudioMeterInformation.MasterPeakValue;
            Console.WriteLine($"  t={(DateTime.Now - start).TotalSeconds:F1}s  "
                + $"回调 {callbacks}  帧 {frames}  采集峰值 {peak:F4}  端点峰值 {endpointPeak:F4}");
        }

        capture.StopRecording();
        Thread.Sleep(300);

        Console.WriteLine();
        Console.WriteLine($"合计：回调 {callbacks} 次，{frames} 帧，采样峰值 {peak:F4}");

        if (peak > 0.01f)
        {
            Console.WriteLine("结论：NAudio 自带回环能采到真实声音 → DuoCast 的自写 LoopbackCapture 有问题。");
        }
        else
        {
            Console.WriteLine("结论：NAudio 自带回环也采不到 → 是端点/驱动层的问题，不是实现问题。");
        }

        return 0;
    }
}
