using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

namespace DuoCast.Audio;

/// <summary>
/// 按进程采集（Application Loopback）。
///
/// 这是 Windows 版对齐 mac「Process Tap」的关键能力，也是规格 §5.2 的硬点：
///   · 官方的设备路径是保留标识符 <c>VAD\Process_Loopback</c>，只能通过
///     <c>ActivateAudioInterfaceAsync</c> 激活，NAudio 2.2.1 没有封装；
///   · 激活参数放在 PROPVARIANT 的 VT_BLOB 里（AUDIOCLIENT_ACTIVATION_PARAMS）；
///   · 完成回调对象必须同时实现 <c>IAgileObject</c>，否则返回 E_ILLEGAL_METHOD_CALL
///     且没有任何提示——这是最容易卡住半天的地方；
///   · 最低 Windows 10 Build 20348（Windows 11 全系满足）。
///
/// 多选进程：API 一次只接受一个 TargetProcessId（连同它的进程树），
/// 所以多选时这里会为每个 PID 各开一路采集流，再把它们求和混合成一路输出。
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    /// <summary>进程回环的最低系统版本。</summary>
    public const int RequiredBuild = 20348;

    private const string ProcessLoopbackDevice = @"VAD\Process_Loopback";

    private const int AudClntStreamFlagsLoopback = 0x00020000;
    private const int AudClntStreamFlagsEventCallback = 0x00040000;

    private const int BufferFlagsSilent = 0x2;
    private const short VtBlob = 65;

    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    private readonly List<Stream> _streams = new();
    private readonly List<WaitHandle> _events = new();
    private readonly object _mixGate = new();

    private Thread? _pump;
    private volatile bool _running;
    private float[] _mix = Array.Empty<float>();
    private int _mixFrames;
    private byte[] _packet = Array.Empty<byte>();

    public ProcessLoopbackCapture(IReadOnlyList<int> processIds, bool includeTargets, int sampleRate = 48000, int channels = 2)
    {
        if (processIds == null || processIds.Count == 0)
        {
            throw new ArgumentException("没有指定要采集的进程。", nameof(processIds));
        }

        SampleRate = sampleRate > 8000 ? sampleRate : 48000;
        Channels = channels is 1 or 2 ? channels : 2;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);

        foreach (var pid in processIds)
        {
            if (pid <= 0)
            {
                continue;
            }

            try
            {
                // 激活必须在 MTA 上做。ActivateAudioInterfaceAsync 的完成回调跑在 MTA，
                // 拿回来的接口指针属于 MTA；若在 STA（界面线程）上激活，之后第一次
                // 调 Initialize 就会以 E_NOINTERFACE 失败——报错信息是「不支持 IAudioClient」，
                // 看起来像是系统不给这个接口，实际是套间搞错了。
                Stream? stream = null;
                OnMta(() => stream = Stream.Activate(pid, includeTargets, SampleRate, Channels));
                _streams.Add(stream!);
                _events.Add(stream!.BufferEvent);
            }
            catch
            {
                // 只要有一路激活失败（进程刚退出 / 没有音频会话），整次采集都放弃：
                // 规格要求「报错而不是静默输出静音」，半残的多路混合只会更难排查。
                foreach (var created in _streams)
                {
                    created.Dispose();
                }

                _streams.Clear();
                _events.Clear();
                throw;
            }
        }

        if (_streams.Count == 0)
        {
            throw new ArgumentException("指定的进程都无效。", nameof(processIds));
        }
    }

    /// <summary>采集格式固定为交错立体声 float32，所以下游不需要再做采样格式转换。</summary>
    public WaveFormat WaveFormat { get; }

    public int SampleRate { get; }

    public int Channels { get; }

    public bool IsRecording => _running;

    public event EventHandler<WaveInEventArgs>? DataAvailable;

    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    /// <summary>系统版本是否支持进程回环。低于门槛时界面应置灰并说明，不得悄悄退化成「全部 App」。</summary>
    public static bool IsSupported => Platform.WindowsVersion.AtLeast(RequiredBuild);

    public static string UnsupportedReason =>
        "按 App 采集需要 Windows 10 Build " + RequiredBuild + " 或更高（当前 Build " +
        Platform.WindowsVersion.Build + "）。";

    public void StartRecording()
    {
        if (_running)
        {
            return;
        }

        try
        {
            OnMta(() =>
            {
                foreach (var stream in _streams)
                {
                    stream.Start();
                }
            });
        }
        catch
        {
            StopStreams();
            throw;
        }

        _running = true;

        _pump = new Thread(PumpLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "DuoCast.ProcessLoopback"
        };

        _pump.Start();
    }

    public void StopRecording()
    {
        if (!_running)
        {
            return;
        }

        _running = false;

        var pump = _pump;
        _pump = null;

        if (pump != null && pump.IsAlive && pump != Thread.CurrentThread)
        {
            pump.Join(500);
        }

        StopStreams();
    }

    private void StopStreams()
    {
        OnMta(() =>
        {
            foreach (var stream in _streams)
            {
                try
                {
                    stream.Stop();
                }
                catch
                {
                    // 设备/进程已消失时 Stop 可能抛异常，忽略即可。
                }
            }
        });
    }

    /// <summary>
    /// 在 MTA 上执行 COM 调用。进程回环的接口指针属于 MTA，
    /// 从 STA（界面线程）直接调用会以 E_NOINTERFACE 失败，所以外部入口一律先切套间。
    /// 已经在 MTA（采集线程）时原地执行，不额外调度。
    /// </summary>
    private static void OnMta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
        {
            action();
            return;
        }

        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });

        done.Wait();

        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private void PumpLoop()
    {
        Exception? failure = null;

        try
        {
            var handles = _events.ToArray();

            while (_running)
            {
                // 单流时事件会按时到达；多流时用 20 ms 超时兜底，避免某一路静音就整体卡住。
                WaitHandle.WaitAny(handles, 20);
                Drain();
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            _running = false;
            RecordingStopped?.Invoke(this, new StoppedEventArgs(failure));
        }
    }

    /// <summary>把各路当前可读的包求和进混合缓冲，攒够一次就抛给上层。</summary>
    private void Drain()
    {
        lock (_mixGate)
        {
            foreach (var stream in _streams)
            {
                while (true)
                {
                    var result = stream.ReadPacket(out var data, out var frames, out var silent);

                    if (result != 0)
                    {
                        // 0x88890004 = AUDCLNT_E_DEVICE_INVALIDATED，进程退出后常见。
                        throw new InvalidOperationException("进程回环读取失败（0x" + result.ToString("X8") + "）");
                    }

                    if (frames == 0)
                    {
                        break;
                    }

                    try
                    {
                        var offset = _mixFrames * Channels;
                        EnsureMixCapacity(offset + (int)frames * Channels);

                        if (silent)
                        {
                            // 静音包也是「真实存在的一段时间」，必须占位，否则多路会对不齐。
                            // 缓冲已经清零，这里什么都不做即为加 0。
                        }
                        else
                        {
                            var count = (int)frames * Channels;
                            var bytes = count * 4;

                            if (_packet.Length < bytes)
                            {
                                _packet = new byte[bytes];
                            }

                            Marshal.Copy(data, _packet, 0, bytes);

                            for (var i = 0; i < count; i++)
                            {
                                _mix[offset + i] += BitConverter.ToSingle(_packet, i * 4);
                            }
                        }

                        _mixFrames += (int)frames;
                    }
                    finally
                    {
                        // 裸指针只在这一次迭代内有效，处理完立刻归还给 WASAPI。
                        stream.ReleasePacket();
                    }
                }
            }

            if (_mixFrames <= 0)
            {
                return;
            }

            var bytesOut = _mixFrames * Channels * 4;
            var buffer = new byte[bytesOut];
            Buffer.BlockCopy(_mix, 0, buffer, 0, bytesOut);

            Array.Clear(_mix, 0, _mixFrames * Channels);
            _mixFrames = 0;

            DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, bytesOut));
        }
    }

    private void EnsureMixCapacity(int samples)
    {
        if (_mix.Length >= samples)
        {
            return;
        }

        var next = Math.Max(samples, _mix.Length * 2);
        var grown = new float[next];
        Array.Copy(_mix, grown, _mix.Length);
        _mix = grown;
    }

    public void Dispose()
    {
        StopRecording();

        OnMta(() =>
        {
            foreach (var stream in _streams)
            {
                stream.Dispose();
            }
        });

        _streams.Clear();
        _events.Clear();
    }

    // ── 单路采集流 ────────────────────────────────────────────

    private sealed class Stream : IDisposable
    {
        private IAudioClient? _client;
        private IAudioCaptureClient? _capture;
        private EventWaitHandle? _event;
        private IntPtr _format;

        public EventWaitHandle BufferEvent => _event!;

        public static Stream Activate(int pid, bool includeTarget, int sampleRate, int channels)
        {
            var stream = new Stream();
            stream.ActivateCore(pid, includeTarget, sampleRate, channels);
            return stream;
        }

        private void ActivateCore(int pid, bool includeTarget, int sampleRate, int channels)
        {
            if (!IsSupported)
            {
                throw new PlatformNotSupportedException(UnsupportedReason);
            }

            _event = new EventWaitHandle(false, EventResetMode.AutoReset);

            var paramData = Marshal.AllocHGlobal(12);
            var propVariant = Marshal.AllocHGlobal(24);
            var formatPtr = Marshal.AllocHGlobal(18);

            IAudioClient? activated;

            try
            {
                // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType; { TargetProcessId; ProcessLoopbackMode } }
                Marshal.WriteInt32(paramData, 0, 1); // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                Marshal.WriteInt32(paramData, 4, pid);
                Marshal.WriteInt32(paramData, 8, includeTarget ? 0 : 1);

                // PROPVARIANT { vt = VT_BLOB; blob.cbSize = 12; blob.pBlobData = paramData }
                var dataOffset = IntPtr.Size == 8 ? 16 : 8;
                Marshal.WriteInt16(propVariant, 0, VtBlob);
                Marshal.WriteInt16(propVariant, 2, 0);
                Marshal.WriteInt16(propVariant, 4, 0);
                Marshal.WriteInt16(propVariant, 6, 0);
                Marshal.WriteInt32(propVariant, 8, 12);
                Marshal.WriteIntPtr(propVariant, dataOffset, paramData);

                // WAVEFORMATEX：float32 / sampleRate / channels
                var blockAlign = (ushort)(channels * 4);
                WriteFormat(formatPtr, sampleRate, channels, blockAlign, (uint)(sampleRate * blockAlign));

                activated = ActivateInterface(propVariant);
                _client = activated;
            }
            finally
            {
                Marshal.FreeHGlobal(paramData);
                Marshal.FreeHGlobal(propVariant);
                _format = formatPtr;
            }

            try
            {
                var session = Guid.Empty;
                var streamFlags = AudClntStreamFlagsLoopback | AudClntStreamFlagsEventCallback;

                // 20 ms 缓冲：进程回环不参与设备混音，缓冲小一点延迟更好压。
                var hr = _client.Initialize(0 /* shared */, streamFlags, 200000, 0, _format, ref session);
                if (hr != 0)
                {
                    throw new InvalidOperationException("进程回环 Initialize 失败（0x" + hr.ToString("X8") + "）");
                }

                hr = _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
                if (hr != 0)
                {
                    throw new InvalidOperationException("进程回环 SetEventHandle 失败（0x" + hr.ToString("X8") + "）");
                }

                var iid = IidAudioCaptureClient;
                hr = _client.GetService(ref iid, out var service);
                if (hr != 0 || service is not IAudioCaptureClient capture)
                {
                    throw new InvalidOperationException("取 IAudioCaptureClient 失败（0x" + hr.ToString("X8") + "）");
                }

                _capture = capture;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static IAudioClient ActivateInterface(IntPtr propVariant)
        {
            var handler = new ActivationHandler();

            // 静态只读字段不能按 ref 传，先取一份本地拷贝。
            var iid = IidAudioClient;

            var hr = ActivateAudioInterfaceAsyncCore(ProcessLoopbackDevice, ref iid, propVariant, handler,
                out var operation);

            if (hr != 0)
            {
                throw new InvalidOperationException("ActivateAudioInterfaceAsync 调用失败（0x" + hr.ToString("X8") + "）");
            }

            // 完成回调在别的线程上跑，这里等它（最多 5 秒）。
            if (!handler.Completed.WaitOne(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("激活进程回环超时。");
            }

            if (handler.Result != 0)
            {
                throw new InvalidOperationException("激活进程回环失败（0x" + handler.Result.ToString("X8") + "）");
            }

            if (handler.Client == null)
            {
                throw new InvalidOperationException("激活结果无法转成 IAudioClient：" + (handler.CastError ?? "未知原因"));
            }

            if (operation != null)
            {
                Marshal.ReleaseComObject(operation);
            }

            return handler.Client;
        }

        public void Start()
        {
            var hr = _client!.Start();
            if (hr != 0)
            {
                throw new InvalidOperationException("进程回环 Start 失败（0x" + hr.ToString("X8") + "）");
            }
        }

        public void Stop()
        {
            if (_client == null)
            {
                return;
            }

            try
            {
                _client.Stop();
            }
            catch
            {
                // 忽略。
            }
        }

        /// <summary>读一包。返回 HRESULT；frames = 0 表示当前没有数据。读完必须调用 ReleasePacket。</summary>
        public int ReadPacket(out IntPtr data, out uint frames, out bool silent)
        {
            data = IntPtr.Zero;
            frames = 0;
            silent = false;

            if (_capture == null)
            {
                return -1;
            }

            var hr = _capture.GetNextPacketSize(out var available);
            if (hr != 0 || available == 0)
            {
                return 0;
            }

            hr = _capture.GetBuffer(out data, out frames, out var flags, out _, out _);
            if (hr != 0)
            {
                return hr;
            }

            silent = (flags & BufferFlagsSilent) != 0;
            _pendingFrames = frames;
            return 0;
        }

        private uint _pendingFrames;

        public void ReleasePacket()
        {
            if (_pendingFrames == 0 || _capture == null)
            {
                return;
            }

            _capture.ReleaseBuffer(_pendingFrames);
            _pendingFrames = 0;
        }

        public void Dispose()
        {
            ReleasePacket();

            if (_client != null)
            {
                try
                {
                    _client.Stop();
                }
                catch
                {
                    // 忽略。
                }

                Marshal.ReleaseComObject(_client);
                _client = null;
            }

            if (_capture != null)
            {
                try
                {
                    Marshal.ReleaseComObject(_capture);
                }
                catch
                {
                    // 忽略。
                }
            }

            _capture = null;
            _event?.Dispose();
            _event = null;

            if (_format != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_format);
                _format = IntPtr.Zero;
            }
        }
    }

    private static void WriteFormat(IntPtr destination, int sampleRate, int channels, ushort blockAlign, uint averageBytes)
    {
        // WAVEFORMATEX: wFormatTag(2) nChannels(2) nSamplesPerSec(4) nAvgBytesPerSec(4)
        //               nBlockAlign(2) wBitsPerSample(2) cbSize(2)
        Marshal.WriteInt16(destination, 0, 3); // WAVE_FORMAT_IEEE_FLOAT
        Marshal.WriteInt16(destination, 2, (short)channels);
        Marshal.WriteInt32(destination, 4, sampleRate);
        Marshal.WriteInt32(destination, 8, (int)averageBytes);
        Marshal.WriteInt16(destination, 12, (short)blockAlign);
        Marshal.WriteInt16(destination, 14, 32);
        Marshal.WriteInt16(destination, 16, 0);
    }

    private static int ActivateAudioInterfaceAsyncCore(
        string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler handler,
        out IActivateAudioInterfaceAsyncOperation? operation)
    {
        return ActivateAudioInterfaceAsync(deviceInterfacePath, ref riid, activationParams, handler, out operation);
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation? operation);

    /// <summary>
    /// 激活完成回调。必须实现 <see cref="IAgileObject"/>：
    /// 少了这一层，跨套间封送会直接失败并返回 E_ILLEGAL_METHOD_CALL，而且没有任何提示。
    /// </summary>
    [ComVisible(true)]
    public sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Completed = new(false);

        public int Result = unchecked((int)0x80004005);

        /// <summary>
        /// 就地转换好的 IAudioClient。
        /// 必须在回调线程里转，不能把 object 带出去再转：回调跑在 MTA 上，
        /// 那个 __ComObject 的 RCW 属于 MTA；回到 STA 的界面线程再 QI，
        /// 会以 E_NOINTERFACE 失败（表现为「凭空不支持 IAudioClient」）。
        /// </summary>
        public IAudioClient? Client;

        public string? CastError;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                var hr = activateOperation.GetActivateResult(out var activateResult, out var activated);
                Result = hr != 0 ? hr : activateResult;

                if (Result == 0 && activated != null)
                {
                    try
                    {
                        Client = (IAudioClient)activated;
                    }
                    catch (Exception cast)
                    {
                        CastError = cast.Message;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("ActivateCompleted: " + ex);
                Result = unchecked((int)0x80004005);
            }
            finally
            {
                Completed.Set();
            }
        }
    }
}

// ── COM 声明 ──────────────────────────────────────────────────

[ComImport]
[Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAgileObject
{
}

[ComImport]
[Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

[ComImport]
[Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig]
    int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioClient
{
    [PreserveSig]
    int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, ref Guid sessionGuid);

    [PreserveSig]
    int GetBufferSize(out uint frames);

    [PreserveSig]
    int GetStreamLatency(out long latency);

    [PreserveSig]
    int GetCurrentPadding(out uint padding);

    [PreserveSig]
    int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

    [PreserveSig]
    int GetMixFormat(out IntPtr format);

    [PreserveSig]
    int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

    [PreserveSig]
    int Start();

    [PreserveSig]
    int Stop();

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int SetEventHandle(IntPtr eventHandle);

    [PreserveSig]
    int GetService(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object service);
}

[ComImport]
[Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);

    [PreserveSig]
    int ReleaseBuffer(uint frames);

    [PreserveSig]
    int GetNextPacketSize(out uint frames);
}
