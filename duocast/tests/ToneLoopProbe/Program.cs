using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ToneLoopProbe;

/// <summary>
/// 受控回环实验：向**默认输出端点**播一个已知正弦波，同时用 WASAPI 回环采这个端点。
/// 这能明确回答「端点上有声音时，回环能不能采到」——
/// 不依赖任何外部播放器、不依赖用户是否正在放歌。
///
/// 用法: ToneLoopProbe.exe [秒数]
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var seconds = args.Length > 0 && int.TryParse(args[0], out var s) ? s : 8;

        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        Console.WriteLine($"默认端点：{device.FriendlyName}");
        Console.WriteLine($"端点格式：{device.AudioClient.MixFormat}");

        // 1) 播 440 Hz 正弦波（-10 dBFS），共享模式
        var tone = new SignalGenerator(48000, 2)
        {
            Gain = 0.3,
            Frequency = 440,
            Type = SignalGeneratorType.Sin
        };

        var player = new WasapiOut(device, AudioClientShareMode.Shared, false, 100);
        player.Init(tone.ToWaveProvider());

        // 2) 同时回环采这个端点
        var peak = 0f;
        var frames = 0L;
        var callbacks = 0;

        using var capture = new WasapiLoopbackCapture(device);
        capture.DataAvailable += (_, e) =>
        {
            callbacks++;
            frames += e.BytesRecorded / 4 / capture.WaveFormat.Channels;

            for (var i = 0; i + 3 < e.BytesRecorded; i += 4)
            {
                var v = Math.Abs(BitConverter.ToSingle(e.Buffer, i));
                if (v > peak) peak = v;
            }
        };

        player.Play();
        capture.StartRecording();

        Console.WriteLine();
        Console.WriteLine("  时间   端点峰值   回环峰值   回调   帧数");
        var start = DateTime.Now;

        while ((DateTime.Now - start).TotalSeconds < seconds)
        {
            Thread.Sleep(500);
            var endpointPeak = device.AudioMeterInformation.MasterPeakValue;
            Console.WriteLine($"  {(DateTime.Now - start).TotalSeconds:F1}s"
                + $"    {endpointPeak:F4}"
                + $"     {peak:F4}"
                + $"    {callbacks}"
                + $"  {frames}");
        }

        capture.StopRecording();
        player.Stop();
        Thread.Sleep(300);

        Console.WriteLine();
        Console.WriteLine($"回环采样峰值 {peak:F4}，回调 {callbacks} 次，{frames} 帧");

        if (peak > 0.05f)
        {
            Console.WriteLine("结论：回环能采到默认端点上的声音（采集通路正常）。");
            return 0;
        }

        Console.WriteLine("结论：端点明明在出声（端点峰值 > 0），回环却采不到 —— 采集通路有问题。");
        return 1;
    }
}
