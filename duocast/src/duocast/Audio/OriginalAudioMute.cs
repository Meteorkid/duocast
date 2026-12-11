using System;
using System.Collections.Generic;
using System.Threading;
using NAudio.CoreAudioApi;

namespace DuoCast.Audio;

/// <summary>
/// 方案 A：把「原输出」的音频会话静音，避免听到「主音箱 + 耳机 A + 耳机 B」三份声音。
///
/// 背景（规格 §5.1）：mac 的 Process Tap 有 <c>mutedWhenTapped</c>，被采集的进程在读期间自动静音；
/// Windows 的 <c>WasapiLoopbackCapture</c> 只是复制一份，原声照旧从原设备播放。
/// 这里通过 <c>ISimpleAudioVolume</c> 逐个会话静音，停止时按记录的原状态恢复。
///
/// 这里有个必须先验证的前提：**会话静音是否会连回环采集一起静音**（取决于驱动的混音点）。
/// 不同声卡/驱动的表现并不一致，所以 <see cref="Arm"/> 之后会做一次自检：
/// 先量采集峰值，再静音，再量一次；如果峰值塌到接近 0，说明这条路走不通，
/// 立即解除静音并标记 <see cref="IsCaptureAffected"/>，由界面给出提示，而不是让用户面对一片死寂。
/// </summary>
public sealed class OriginalAudioMute : IDisposable
{
    private readonly Dictionary<string, bool> _mutedByUs = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly Func<float> _peakProvider;

    private Thread? _worker;
    private volatile bool _armed;
    private volatile bool _stop;
    private int[] _targetPids = Array.Empty<int>();

    // ── 自检状态 ──────────────────────────────────────────────
    private volatile bool _probeDone;
    private volatile bool _captureAffected;
    private volatile bool _mutingApplied;

    public OriginalAudioMute(Func<float> peakProvider)
    {
        _peakProvider = peakProvider;
    }

    /// <summary>是否真的把原输出静音了（自检通过且至少静音了一个会话）。</summary>
    public bool IsMuting => _mutingApplied && !_captureAffected;

    /// <summary>自检结论：静音会话会把采集一起静音，这条路在当前机器上不可用。</summary>
    public bool IsCaptureAffected => _captureAffected;

    public bool ProbeCompleted => _probeDone;

    /// <summary>提示信息（自检失败、会话被系统拒绝等），由上层转成状态栏文字。</summary>
    public event Action<string>? Note;

    /// <summary>是否处于「正在代管原输出静音」的状态。</summary>
    public bool IsArmed => _armed;

    /// <summary>
    /// 开始静音原输出。<paramref name="targetPids"/> 为空表示「全部 App」——
    /// 这时要枚举所有会话逐个静音，并周期性补挂新出现的会话。
    /// </summary>
    public void Arm(int[]? targetPids)
    {
        Disarm();

        _targetPids = targetPids ?? Array.Empty<int>();
        _stop = false;
        _armed = true;
        _probeDone = false;
        _captureAffected = false;
        _mutingApplied = false;

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "DuoCast.OriginalMute"
        };

        _worker.Start();
    }

    /// <summary>解除静音并停止补挂。恢复的是「我们静音过的那些会话」，用户自己静音的不会被打开。</summary>
    public void Disarm()
    {
        if (!_armed)
        {
            return;
        }

        _stop = true;
        _armed = false;

        var worker = _worker;
        _worker = null;

        if (worker != null && worker.IsAlive && worker != Thread.CurrentThread)
        {
            worker.Join(600);
        }

        RestoreAll();
    }

    private void WorkerLoop()
    {
        try
        {
            RunProbeThenKeepAlive();
        }
        finally
        {
            // 停止时兜底恢复一次：如果 Disarm 的 RestoreAll 恰好跑在 ApplyMute 之前，
            // 没有这一步就会把会话永久留在静音状态（用户下次听歌是没声的）。
            if (_stop)
            {
                RestoreAll();
            }
        }
    }

    private void RunProbeThenKeepAlive()
    {
        // 1) 先让采集跑起来，量一个基线峰值。
        if (!Sleep(500))
        {
            return;
        }

        var baseline = MeasurePeak(400);

        if (baseline > 0.01f)
        {
            VerifyAndApply(baseline);
            _probeDone = true;
        }
        else
        {
            // 启动时还没有声音：这时候「静音后测不到声音」既可能是驱动把采集一起静音了，
            // 也可能只是根本没人放声音——两者测出来一模一样。旧版在这种情况下直接
            // 认定「静音无害」并保持静音，结果用户按下播放后什么都听不到，
            // 界面却显示 mute on（实测复现：peak 全 0、underrun 全 0、mute on）。
            //
            // 无法证明就不静音：先放着，等真的有声音了再做这次实验。
            Note?.Invoke("还没有检测到声音，暂不静音原输出（避免误静音）；有声音后会自动验证。");

            if (!WaitForSignalAndVerify())
            {
                return;
            }

            _probeDone = true;
        }

        // 2) 新播放的 App 会新建会话，周期性补挂。
        while (!_stop)
        {
            if (!Sleep(1500))
            {
                return;
            }

            if (_mutingApplied && !_captureAffected)
            {
                ApplyMute();
            }
        }
    }

    /// <summary>等到真的出现信号，再做「静音 → 看采集是否还在」的实验。</summary>
    private bool WaitForSignalAndVerify()
    {
        while (!_stop)
        {
            if (!Sleep(300))
            {
                return false;
            }

            var peak = _peakProvider();

            // 0.02 约 -34 dBFS：低于这个值多半是底噪或刚起播的淡入，不足以作为判据。
            if (peak > 0.02f)
            {
                VerifyAndApply(peak);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 静音一次，比较采集峰值是否塌掉。
    /// <paramref name="baseline"/> 是静音前实测到的声音大小（必须来自真实播放）。
    /// </summary>
    private void VerifyAndApply(float baseline)
    {
        if (_stop)
        {
            return;
        }

        ApplyMute();

        if (!Sleep(450))
        {
            return;
        }

        var afterMute = MeasurePeak(400);

        if (baseline > 0.01f && afterMute < baseline * 0.05f)
        {
            // 采集被一起静音了：立刻放开，并把这个结论钉住，后续不再尝试。
            _captureAffected = true;
            RestoreAll();
            Note?.Invoke("当前声卡上「静音原输出」会把采集一起静音，已自动放开原输出。" +
                         "建议把播放器输出指向虚拟声卡（VB-CABLE 等），或接受主设备同时发声。");
        }
        else
        {
            _mutingApplied = true;
            Note?.Invoke("原输出已静音（已验证静音不影响采集）。");
        }
    }

    private bool Sleep(int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;

        while (Environment.TickCount64 < deadline)
        {
            if (_stop)
            {
                return false;
            }

            Thread.Sleep(25);
        }

        return !_stop;
    }

    private float MeasurePeak(int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        var peak = 0f;

        while (Environment.TickCount64 < deadline && !_stop)
        {
            var value = _peakProvider();
            if (value > peak)
            {
                peak = value;
            }

            Thread.Sleep(30);
        }

        return peak;
    }

    private void ApplyMute()
    {
        try
        {
            foreach (var session in Sessions.EnumerateDefaultRender())
            {
                using (session)
                {
                    if (session.ProcessId == Environment.ProcessId)
                    {
                        // 排除自己：不然采集到的数据会被自己的输出喂回去（自激）。
                        continue;
                    }

                    if (_targetPids.Length > 0 && Array.IndexOf(_targetPids, session.ProcessId) < 0)
                    {
                        continue;
                    }

                    var key = session.InstanceId;

                    lock (_gate)
                    {
                        if (_mutedByUs.ContainsKey(key))
                        {
                            continue;
                        }
                    }

                    if (session.IsMuted)
                    {
                        // 用户自己静音的，记账但不重复设置，退出时也不去动它。
                        continue;
                    }

                    if (session.SetMuted(true))
                    {
                        lock (_gate)
                        {
                            _mutedByUs[key] = true;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Note?.Invoke("静音原输出失败：" + ex.Message);
        }
    }

    private void RestoreAll()
    {
        List<string> keys;

        lock (_gate)
        {
            if (_mutedByUs.Count == 0)
            {
                return;
            }

            keys = new List<string>(_mutedByUs.Keys);
            _mutedByUs.Clear();
        }

        var wanted = new HashSet<string>(keys, StringComparer.Ordinal);

        try
        {
            foreach (var session in Sessions.EnumerateDefaultRender())
            {
                using (session)
                {
                    if (wanted.Contains(session.InstanceId))
                    {
                        session.SetMuted(false);
                    }
                }
            }
        }
        catch
        {
            // 设备已经消失时会话也就没了，没东西要恢复。
        }

        _mutingApplied = false;
    }

    public void Dispose()
    {
        Disarm();
    }
}

// ── 音频会话 ──────────────────────────────────────────────────
//
// 之前这里是一整套手写的 IMMDeviceEnumerator / IAudioSessionManager2 COM 声明。
// 那套写法有一个几乎不可能靠读代码发现的坑：自己声明的 MMDeviceEnumeratorComObject
// 与 NAudio 内部同名同 CLSID 的类冲突，`new` 出来的是 NAudio 那个类型，
// 于是整段枚举抛 InvalidCastException；而外层是 catch-all，直接返回空列表——
// 表现就是「静音全部 App 从来没生效过，界面还显示 mute on」。
//
// NAudio 2.x 的 AudioSessionControl 已经暴露了需要的全部信息
// （GetProcessID / GetSessionInstanceIdentifier / SimpleAudioVolume / AudioMeterInformation），
// 所以这里改成走它的封装，几百行手写 COM 一并删掉。

internal static class Sessions
{
    public static List<Session> EnumerateDefaultRender()
    {
        var result = new List<Session>();
        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        DeviceLease? lease = null;

        try
        {
            enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            var collection = device.AudioSessionManager.Sessions;
            if (collection == null)
            {
                return result;
            }

            var count = collection.Count;
            lease = new DeviceLease(device);

            for (var i = 0; i < count; i++)
            {
                AudioSessionControl? control;

                try
                {
                    control = collection[i];
                }
                catch
                {
                    // 会话在枚举途中消失（App 退出）时跳过这一项即可。
                    continue;
                }

                if (control == null)
                {
                    continue;
                }

                lease.AddRef();
                result.Add(new Session(control, lease));
            }
        }
        catch (Exception ex)
        {
            if (Environment.GetEnvironmentVariable("DUOCAST_DEBUG") == "1")
            {
                Console.Error.WriteLine("[debug] 枚举音频会话失败：" + ex.GetType().Name + " " + ex.Message);
            }
        }
        finally
        {
            // 列表自己那份引用；每个 Session 各自持一份，全部释放后设备才会真正关掉。
            lease?.Release();

            if (lease == null)
            {
                device?.Dispose();
            }

            enumerator?.Dispose();
        }

        return result;
    }

    /// <summary>
    /// 枚举**所有** Active 输出端点上的音频会话。
    ///
    /// 「按 App 选择」不能只看默认端点：用户可能把某个 App 的输出留在蓝牙耳机上，
    /// 而系统默认是扬声器；只看默认端点会漏掉它，列表里看起来像「这个 App 没在出声」。
    /// 同一进程在多个端点上各有一条会话时，由上层按 App 归并并取最大峰值。
    /// </summary>
    public static List<Session> EnumerateAllRender()
    {
        var result = new List<Session>();
        MMDeviceEnumerator? enumerator = null;

        try
        {
            enumerator = new MMDeviceEnumerator();

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                DeviceLease? lease = null;

                try
                {
                    var collection = device.AudioSessionManager.Sessions;
                    if (collection == null)
                    {
                        continue;
                    }

                    var count = collection.Count;
                    lease = new DeviceLease(device);

                    for (var i = 0; i < count; i++)
                    {
                        AudioSessionControl? control;

                        try
                        {
                            control = collection[i];
                        }
                        catch
                        {
                            continue;
                        }

                        if (control == null)
                        {
                            continue;
                        }

                        lease.AddRef();
                        result.Add(new Session(control, lease));
                    }
                }
                catch (Exception ex)
                {
                    if (Environment.GetEnvironmentVariable("DUOCAST_DEBUG") == "1")
                    {
                        Console.Error.WriteLine("[debug] 枚举端点会话失败：" + ex.GetType().Name + " " + ex.Message);
                    }
                }
                finally
                {
                    if (lease == null)
                    {
                        device.Dispose();
                    }
                    else
                    {
                        lease.Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (Environment.GetEnvironmentVariable("DUOCAST_DEBUG") == "1")
            {
                Console.Error.WriteLine("[debug] 枚举输出端点失败：" + ex.GetType().Name + " " + ex.Message);
            }
        }
        finally
        {
            enumerator?.Dispose();
        }

        return result;
    }

    /// <summary>
    /// 设备的引用计数租约：同一批 Session 共用一台设备，最后一个释放时才 Dispose。
    /// 提前关掉设备会让会话控制指针失效，之后的 SetMute 全部失败。
    /// </summary>
    internal sealed class DeviceLease
    {
        private readonly MMDevice _device;
        private int _refs = 1;

        public DeviceLease(MMDevice device) => _device = device;

        public void AddRef() => Interlocked.Increment(ref _refs);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refs) == 0)
            {
                try
                {
                    _device.Dispose();
                }
                catch
                {
                    // 设备已移除时忽略。
                }
            }
        }
    }

    /// <summary>一个音频会话：谁在放、放多响、有没有被静音。</summary>
    public sealed class Session : IDisposable
    {
        private readonly AudioSessionControl _control;
        private readonly DeviceLease? _lease;
        private bool _disposed;

        public Session(AudioSessionControl control, DeviceLease? lease)
        {
            _control = control;
            _lease = lease;
            ProcessId = SafePid(control);
            InstanceId = SafeInstance(control, ProcessId);
        }

        public int ProcessId { get; }

        public string InstanceId { get; }

        /// <summary>该会话当前的峰值电平（0–1）。用来判断「这个 App 正在出声」。</summary>
        public float Peak
        {
            get
            {
                try
                {
                    var meter = _control.AudioMeterInformation;
                    return meter == null ? 0f : meter.MasterPeakValue;
                }
                catch
                {
                    return 0f;
                }
            }
        }

        public bool IsMuted
        {
            get
            {
                try
                {
                    var volume = _control.SimpleAudioVolume;
                    return volume != null && volume.Mute;
                }
                catch
                {
                    return false;
                }
            }
        }

        public bool SetMuted(bool muted)
        {
            try
            {
                var volume = _control.SimpleAudioVolume;

                if (volume == null)
                {
                    return false;
                }

                volume.Mute = muted;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            try
            {
                _control.Dispose();
            }
            catch
            {
                // 会话已结束时忽略。
            }

            _lease?.Release();
        }

        private static int SafePid(AudioSessionControl control)
        {
            try
            {
                return (int)control.GetProcessID;
            }
            catch
            {
                return 0;
            }
        }

        private static string SafeInstance(AudioSessionControl control, int pid)
        {
            try
            {
                var instance = control.GetSessionInstanceIdentifier;
                return string.IsNullOrEmpty(instance) ? "pid:" + pid : instance;
            }
            catch
            {
                return "pid:" + pid;
            }
        }
    }
}
