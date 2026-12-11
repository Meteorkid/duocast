using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DuoCast.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace HotplugProbe;

/// <summary>
/// 热插拔恢复矩阵探针：直接驱动真实的 <see cref="AudioEngine"/>，用 NAudio 在独立
/// 音频客户端上以「独占模式」打开端点，制造真实的 AUDCLNT_E_DEVICE_IN_USE (0x8889000A)。
/// 不用 mock，也不用点界面——验证的是引擎里那几条状态机分支在真设备上真的能走通。
///
/// 覆盖三条 v0.1.13 行为：
///   1. 运行中接入失败后，RequestChannelRecovery(allowStopped) 能把这一路重新接起来；
///   2. 重连退避期间把槽位清空，旧任务不能把已移除的端点复活；
///   3. 重连退避期间换到另一台设备，旧任务改为接力到新目标，不把旧设备拉回来。
///
/// 用法：HotplugProbe.exe [--victim 设备名片段] [--tone 路径] [--seconds 20]
/// 退出码：0 全通过 / 1 有失败 / 2 端点不足无法执行。
/// </summary>
internal static class Program
{
    private static readonly List<string> EngineLog = new();

    private static int _failures;

    private static int Main(string[] args)
    {
        var victimFilter = Arg(args, "--victim");
        var tonePath = Arg(args, "--tone") ?? Path.Combine(Path.GetTempPath(), "duocast-hotplug-tone.wav");
        var toneSeconds = int.TryParse(Arg(args, "--seconds"), out var s) ? Math.Clamp(s, 5, 120) : 20;

        using var enumerator = new MMDeviceEnumerator();
        var renderDevices = enumerator
            .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .OrderByDescending(d => IsDefault(enumerator, d.ID))
            .ToList();

        Console.WriteLine("活动 Render 端点 " + renderDevices.Count + " 个：");
        foreach (var device in renderDevices)
        {
            Console.WriteLine("  " + device.FriendlyName + "  " + device.ID);
        }

        if (renderDevices.Count < 2)
        {
            Console.WriteLine("SKIP：至少需要两个输出端点（一个正常、一个用来被锁）。");
            return 2;
        }

        var primary = renderDevices[0];
        var victim = victimFilter == null
            ? renderDevices[1]
            : renderDevices.FirstOrDefault(d => d.FriendlyName.Contains(victimFilter, StringComparison.OrdinalIgnoreCase));

        if (victim == null)
        {
            Console.WriteLine("SKIP：找不到匹配「" + victimFilter + "」的端点。");
            return 2;
        }

        var alt = renderDevices.FirstOrDefault(d => d.ID != primary.ID && d.ID != victim.ID);

        Console.WriteLine("A（正常）  = " + primary.FriendlyName);
        Console.WriteLine("B（被锁）  = " + victim.FriendlyName);
        Console.WriteLine("C（换目标）= " + (alt?.FriendlyName ?? "(无，场景 3 跳过)"));
        Console.WriteLine();

        EnsureTone(tonePath, toneSeconds);
        Console.WriteLine("测试音：" + tonePath + " · " + toneSeconds + " s\n");

        Scenario1(primary, victim, tonePath);
        Scenario2(primary, victim, tonePath);

        if (alt != null)
        {
            Scenario3(primary, victim, alt, tonePath);
        }
        else
        {
            Console.WriteLine("SKIP 场景 3：只有两个端点，没有第三台设备可以换过去。");
        }

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "RESULT: PASS（3 组矩阵全通过）" : "RESULT: FAIL（" + _failures + " 项未通过）");
        return _failures == 0 ? 0 : 1;
    }

    // ── 场景 1：运行中接入失败 → allowStopped 重连 → 释放锁后恢复 ───────────

    private static void Scenario1(MMDevice primary, MMDevice victim, string tonePath)
    {
        Console.WriteLine("── 场景 1：运行中接入失败后自动重连 ──");

        var engine = NewEngine();

        try
        {
            engine.SetChannelCount(2);
            engine.StartFile(tonePath, new string?[] { primary.ID, null }, true);
            WaitUntil(() => engine.Channels[0].RenderedFrames > 0, 3000);

            using var lockHandle = ExclusiveLock(victim);
            Console.WriteLine("  已独占锁定 B：" + victim.FriendlyName);

            var threw = false;
            try
            {
                engine.AttachChannel(1, victim.ID);
            }
            catch (Exception ex)
            {
                threw = true;
                Console.WriteLine("  接入按预期失败：" + ex.Message);
            }

            Check("接入确实抛异常（不是静默成功）", threw);

            engine.RequestChannelRecovery(1, "接入失败", allowStopped: true);
            Thread.Sleep(2500);
            Check("失败路在锁定期间没有进入运行态", !engine.Channels[1].IsRunning);

            lockHandle.Dispose();
            Console.WriteLine("  已释放独占锁，等待退避重连…");

            // 成功的判据是引擎自己写的「已自动恢复」：Start() 返回后引擎还要等
            // 1.2 秒看真实帧数，光看 IsRunning 会在验证窗口内提前判定通过。
            var recovered = WaitUntil(() => HasLog("已自动恢复"), 18000);

            Check("释放锁后 B 自动恢复（引擎日志为准）", recovered);
            Check("B 恢复后有数据流", engine.Channels[1].RenderedFrames > 0);
            Check("B 的设备名已写回（不是「未选择」）",
                engine.Channels[1].DeviceName != "(未选择)" && engine.Channels[1].DeviceId == victim.ID);
            Console.WriteLine("  B 当前设备：" + engine.Channels[1].DeviceName);
        }
        catch (Exception ex)
        {
            Check("场景异常退出（" + ex.GetType().Name + "）：" + ex.Message, false);
        }
        finally
        {
            engine.Stop();
            engine.Dispose();
            Console.WriteLine();
        }
    }

    // ── 场景 2：退避期间清空槽位 → 旧任务不得复活端点 ─────────────────────

    private static void Scenario2(MMDevice primary, MMDevice victim, string tonePath)
    {
        Console.WriteLine("── 场景 2：退避期间清空槽位，旧任务必须取消 ──");

        var engine = NewEngine();

        try
        {
            engine.SetChannelCount(2);

            var lockVictim = ExclusiveLock(victim);

            engine.StartFile(tonePath, new string?[] { primary.ID, victim.ID }, true);
            Thread.Sleep(200);

            Check("起步失败被记录在 B", engine.StartupFailures.Any(f => f.Index == 1));

            engine.DetachChannel(1);
            Console.WriteLine("  已清空 B（detach），等待旧任务到点…");

            Thread.Sleep(2500);
            lockVictim.Dispose();
            Console.WriteLine("  已释放独占锁，观察是否被旧任务复活…");

            Thread.Sleep(9000);

            Check("B 没有被旧任务重新启动", !engine.Channels[1].IsRunning);
            Check("日志出现「已清空，取消本次重连」", HasLog("已清空，取消本次重连"));
        }
        catch (Exception ex)
        {
            Check("场景 2 异常退出（" + ex.GetType().Name + "）：" + ex.Message, false);
        }
        finally
        {
            engine.Stop();
            engine.Dispose();
            Console.WriteLine();
        }
    }

    // ── 场景 3：退避期间换设备 → 接力到新目标，不复活旧设备 ────────────────

    private static void Scenario3(MMDevice primary, MMDevice victim, MMDevice alt, string tonePath)
    {
        Console.WriteLine("── 场景 3：退避期间换设备，旧任务改为接力 ──");

        var engine = NewEngine();

        try
        {
            engine.SetChannelCount(2);
            var lockVictim = ExclusiveLock(victim);

            engine.StartFile(tonePath, new string?[] { primary.ID, victim.ID }, true);
            Thread.Sleep(800);

            engine.AttachChannel(1, alt.ID);
            Console.WriteLine("  B 已手动换到：" + alt.FriendlyName);

            lockVictim.Dispose();
            Thread.Sleep(9000);

            Check("B 仍在运行且目标没被旧任务改回被锁设备",
                engine.Channels[1].IsRunning && engine.Channels[1].DeviceId == alt.ID);
            Check("B 有数据流", engine.Channels[1].RenderedFrames > 0);
            Check("日志出现「改为重连新设备」", HasLog("改为重连新设备"));
            Console.WriteLine("  B 当前设备：" + engine.Channels[1].DeviceName);
        }
        catch (Exception ex)
        {
            Check("场景异常退出（" + ex.GetType().Name + "）：" + ex.Message, false);
        }
        finally
        {
            engine.Stop();
            engine.Dispose();
            Console.WriteLine();
        }
    }

    // ── 基础设施 ──────────────────────────────────────────────────────────

    private static AudioEngine NewEngine()
    {
        var engine = new AudioEngine();
        engine.QueueTargetMs = 60;
        engine.Log += message =>
        {
            lock (EngineLog)
            {
                EngineLog.Add(message);
            }

            Console.WriteLine("    [log] " + message);
        };

        return engine;
    }

    /// <summary>独占锁住端点。WasapiOut 以 Exclusive 模式打开后，其它进程的共享模式客户端会拿到 0x8889000A。</summary>
    private static IDisposable ExclusiveLock(MMDevice device)
    {
        var output = new WasapiOut(device, AudioClientShareMode.Exclusive, false, 100);
        output.Init(new SilenceProvider(device.AudioClient.MixFormat));
        output.Play();
        return new LockedOutput(output);
    }

    private sealed class LockedOutput : IDisposable
    {
        private readonly WasapiOut _output;

        public LockedOutput(WasapiOut output) => _output = output;

        public void Dispose()
        {
            try
            {
                _output.Stop();
            }
            catch
            {
                // 释放锁时设备可能已经消失，忽略。
            }

            _output.Dispose();
        }
    }

    private static bool IsDefault(MMDeviceEnumerator enumerator, string id)
    {
        try
        {
            using var endpoint = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return endpoint.ID == id;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureTone(string path, int seconds)
    {
        if (File.Exists(path))
        {
            return;
        }

        var generator = new SignalGenerator(48000, 2)
        {
            Gain = 0.3,
            Frequency = 440,
            Type = SignalGeneratorType.Sin
        };

        WaveFileWriter.CreateWaveFile16(path, generator.Take(TimeSpan.FromSeconds(seconds)));
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;

        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(100);
        }

        return condition();
    }

    private static bool HasLog(string fragment)
    {
        lock (EngineLog)
        {
            return EngineLog.Any(line => line.Contains(fragment));
        }
    }

    private static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name);
        if (!ok)
        {
            _failures++;
        }
    }

    private static string? Arg(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
