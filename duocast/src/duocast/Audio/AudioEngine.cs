using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DuoCast.Audio;

/// <summary>
/// 音频引擎：一路输入源 → 1–3 路独立通道。
///
/// 输入源四种：
///   1) 系统音频回环（默认输出设备）：零配置，并把原输出静音（方案 A），避免三重播放；
///   2) 按 App 采集（进程回环）：只采选定进程，其余 App 不受影响，需要 Build 20348+；
///   3) 采集设备（VB-CABLE / 立体声混音）：行为最接近 mac，但要用户装驱动；
///   4) 本地音频文件：自测链路用。
///
/// 通道模型的硬性约束（规格 §3.1）：
///   · 一通道绑定一端点；设备数少于通道数时多余通道留空，绝不重复绑定；
///   · 空槽用 null 表示，Push 时空槽直接丢弃；
///   · 增删通道会停止分发（引擎的通道数组要重建），热插拔不会。
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int MaxChannels = AudioLimits.MaxChannels;

    /// <summary>最近一次启动时某一路没能起来。与 mac 的 channelFailures 对齐。</summary>
    public sealed record ChannelStartupFailure(int Index, string DeviceId, string DeviceName, string Reason);

    private static readonly string[] Labels = { "A", "B", "C" };

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly List<ChannelOutput> _channels = new();

    /// <summary>
    /// 保护 <see cref="_channels"/> 的增删与遍历。采集线程每 5–20 ms 会遍历一次通道列表，
    /// 运行中增删通道必须和它互斥，否则会撞出「集合已修改」并把采集回调打死。
    /// </summary>
    private readonly object _channelsGate = new();
    private readonly object _lifecycleGate = new();
    private readonly object _recoveryGate = new();
    private readonly HashSet<ChannelOutput> _recoveringChannels = new();

    private WasapiCapture? _capture;
    private ProcessLoopbackCapture? _processCapture;
    private OriginalAudioMute? _mute;
    private WaveFormat? _captureFormat;

    private AudioFileReader? _reader;
    private ISampleProvider? _fileProvider;
    private CancellationTokenSource? _fileCts;
    private Thread? _fileThread;
    private float[] _mixBuffer = Array.Empty<float>();
    private float[] _fileBuffer = Array.Empty<float>();
    private double _fileClock;
    private bool _timerResolutionRaised;
    private int _queueTargetMs = 60;
    private AudioEngineState _state = AudioEngineState.Idle;
    private readonly ReconnectPolicy _reconnectPolicy = new();
    private CancellationTokenSource? _recoveryCts;
    private Action? _restartSource;
    private volatile bool _autoRecover;
    private volatile bool _recoveringSource;
    private string?[] _desiredDeviceIds = Array.Empty<string?>();

    /// <summary>最近一次 StartOutputs 的单路失败；UI 用它显示「起步失败」。</summary>
    private readonly List<ChannelStartupFailure> _startupFailures = new();
    private readonly object _startupFailuresGate = new();
    private bool _startupRecoveryScheduled;

    private int _captureChunks;
    private long _captureFrames;
    private double _captureLastAt;
    private double _captureLogAt;
    private double _captureMaxGap;

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);

    /// <summary>
    /// 把系统定时器精度提到 1 ms。
    /// 默认精度约 15.6 ms：喂数据线程按 5 ms 节奏 Sleep 时会被凑成 15 ms，
    /// 相当于只按三分之一的实时速度送数据，环形缓冲必然被抽干（实测欠载每秒涨 370 ms）。
    /// </summary>
    private void RaiseTimerResolution()
    {
        if (_timerResolutionRaised)
        {
            return;
        }

        try
        {
            TimeBeginPeriod(1);
            _timerResolutionRaised = true;
        }
        catch
        {
            // 拿不到高精度定时器时退化为「块更大、欠载更多」，不影响出声。
        }
    }

    private void LowerTimerResolution()
    {
        if (!_timerResolutionRaised)
        {
            return;
        }

        try
        {
            TimeEndPeriod(1);
        }
        catch
        {
            // 忽略。
        }

        _timerResolutionRaised = false;
    }

    public AudioEngine()
    {
        for (var i = 0; i < 2; i++)
        {
            AddChannelCore();
        }
    }

    public IReadOnlyList<ChannelOutput> Channels => _channels;

    public int ChannelCount => _channels.Count;

    public bool IsRunning { get; private set; }

    /// <summary>
    /// 上一次停止是不是「文件正常播完」（而不是设备异常/源被掐断）。
    /// 与 mac 0.2 的 <c>engine.onStopped</c> 对齐：播放结束要报「播放结束。」，
    /// 不能和「设备异常」混成同一句，否则用户会去查一个根本不存在的硬件问题。
    /// 每次开始分发时清零，停在自然结束时置位，直到下一次启动。
    /// </summary>
    public bool EndedNaturally => _endedNaturally;

    private volatile bool _endedNaturally;

    /// <summary>引擎状态机；UI 可据此区分待机、运行、降级、重连、故障。</summary>
    public AudioEngineState State => _state;

    /// <summary>状态变化事件，可能在后台线程触发，订阅方必须自行切回 UI 线程。</summary>
    public event Action<AudioEngineState>? StateChanged;

    private void SetState(AudioEngineState state)
    {
        if (_state == state)
        {
            return;
        }

        _state = state;
        StateChanged?.Invoke(state);
    }

    public int SampleRate { get; private set; } = 48000;

    public string SourceDescription { get; private set; } = "未启动";

    /// <summary>
    /// 本次启动以来采集端是否收到过非零采样（阈值 -120 dBFS，只排除数字静音与极底噪）。
    /// 与 mac 版 <c>SystemTapSource.hasReceivedAudio</c> 对齐：采集管线「在跑」但全是零时，
    /// 上层没有任何异常可捕获，只能靠这个标志区分「用户没播放」和「真的采不到」。
    /// </summary>
    public bool SourceHasAudio { get; private set; }

    /// <summary>原输出是否真的被静音（方案 A 生效）。</summary>
    public bool IsOriginalMuted => _mute?.IsMuting == true;

    /// <summary>自检结论：静音会话会把采集一起静音，当前机器上方案 A 不可用。</summary>
    public bool IsOriginalMuteUnavailable => _mute?.IsCaptureAffected == true;

    /// <summary>所有通道里的最高峰值。</summary>
    public float PeakLevel
    {
        get
        {
            var peak = 0f;
            foreach (var channel in SnapshotChannels())
            {
                if (channel.PeakLevel > peak)
                {
                    peak = channel.PeakLevel;
                }
            }

            return peak;
        }
    }

    /// <summary>各通道统一的渲染缓冲（毫秒）。运行中修改会即时重建输出流。</summary>
    public int BufferMs
    {
        get => _channels.Count > 0 ? _channels[0].BufferMs : 10;
        set
        {
            foreach (var channel in _channels)
            {
                channel.BufferMs = value;
            }
        }
    }

    /// <summary>
    /// 环形缓冲目标水位（毫秒），同时决定「喂数据线程要领先实时多少」。
    /// 这是 Windows 版实测重定标的核心参数（规格 §5.3）：mac 上的 50 ms 在
    /// 「Sleep 精度 15.6 ms + WASAPI 回调抖动」下不够，默认取 60 ms。
    /// </summary>
    public int QueueTargetMs
    {
        get => _queueTargetMs;
        set
        {
            _queueTargetMs = Math.Clamp(value, 20, 500);

            foreach (var channel in _channels)
            {
                channel.QueueTargetMs = _queueTargetMs;
            }
        }
    }

    /// <summary>
    /// 喂数据线程需要领先实时的秒数 = 水位目标 + 各通道里最大的延迟补偿。
    /// 延迟补偿走高水位实现，所以领先量必须把最大那一路也算上，否则那一路永远灌不满。
    /// </summary>
    private double PumpLeadSeconds
    {
        get
        {
            var maxOffset = 0;
            foreach (var channel in _channels)
            {
                if (channel.OffsetMs > maxOffset)
                {
                    maxOffset = channel.OffsetMs;
                }
            }

            // 不多留余量：水位刚好压在 target 上，漂移控制器的稳态修正量才接近 0。
            // 抗抖动的余量已经由 target 本身（60 ms）提供，再叠一层只会让控制器
            // 长期偏置在 +400 ppm 上，看起来像「一直在漂」。
            return (_queueTargetMs + maxOffset) * 0.001;
        }
    }

    /// <summary>各通道统一的 ASRC 漂移补偿开关。</summary>
    public bool DriftCompensation
    {
        get => _channels.Count > 0 && _channels[0].DriftCompensation;
        set
        {
            foreach (var channel in _channels)
            {
                channel.DriftCompensation = value;
            }
        }
    }

    /// <summary>全局 EQ 总开关：关掉即旁通每一路。</summary>
    public bool EqEnabled
    {
        get => _channels.Count > 0 && _channels[0].Equalizer.Enabled;
        set
        {
            foreach (var channel in _channels)
            {
                channel.Equalizer.Enabled = value;
            }
        }
    }

    public event Action<string>? Log;

    /// <summary>
    /// 最近一次启动时失败、但其它通道仍在工作的路。只读快照，
    /// 顺序按槽位；UI 在 Start 返回后读取并显示，自动重连由引擎自己排。
    /// </summary>
    public IReadOnlyList<ChannelStartupFailure> StartupFailures
    {
        get
        {
            lock (_startupFailuresGate)
            {
                return _startupFailures.ToArray();
            }
        }
    }

    // ── 通道管理 ───────────────────────────────────────────────

    /// <summary>
    /// 改通道数（待机路径）。运行中请用 <see cref="ApplyChannelsLive"/>：它不打断已经在放的那几路。
    /// </summary>
    public void SetChannelCount(int count)
    {
        var target = Math.Clamp(count, 1, MaxChannels);

        if (target == _channels.Count)
        {
            return;
        }

        if (IsRunning)
        {
            Stop();
        }

        var removed = new List<ChannelOutput>();

        lock (_channelsGate)
        {
            while (_channels.Count > target)
            {
                removed.Add(_channels[^1]);
                _channels.RemoveAt(_channels.Count - 1);
            }

            while (_channels.Count < target)
            {
                AddChannelCore();
            }

            RelabelChannels();
        }

        foreach (var channel in removed)
        {
            channel.Dispose();
        }

        RaiseLog("通道数已改为 " + target + "，请重新开始分发。");
    }

    /// <summary>
    /// 运行中增删 / 重排通道：不打断采集，也不打断没有变化的那几路，
    /// 只在确实需要换设备的那一路上重开输出流。
    /// 返回 false 表示引擎没在跑（调用方应改走 <see cref="SetChannelCount"/> 再重新开始）。
    /// </summary>
    /// <param name="count">目标通道数。</param>
    /// <param name="deviceIds">按新槽位顺序排列的端点 id（null = 空槽）。</param>
    /// <param name="removeIndex">要移除的槽位；-1 表示只把末尾增/减到目标数量。</param>
    public bool ApplyChannelsLive(int count, string?[] deviceIds, int removeIndex = -1)
    {
        if (!IsRunning)
        {
            return false;
        }

        var target = Math.Clamp(count, 1, MaxChannels);
        var removed = new List<ChannelOutput>();

        lock (_channelsGate)
        {
            if (removeIndex >= 0 && removeIndex < _channels.Count && _channels.Count > target)
            {
                removed.Add(_channels[removeIndex]);
                _channels.RemoveAt(removeIndex);
            }

            while (_channels.Count > target)
            {
                removed.Add(_channels[^1]);
                _channels.RemoveAt(_channels.Count - 1);
            }

            while (_channels.Count < target)
            {
                AddChannelCore();
            }

            RelabelChannels();
        }

        // 停流要等 12 ms 淡出，放在锁外做，别把采集回调一起堵住。
        foreach (var channel in removed)
        {
            try
            {
                channel.Dispose();
            }
            catch
            {
                // 移除失败只影响这一路，不能让整次操作失败。
            }
        }

        ReconcileOutputs(deviceIds);
        RaiseLog("通道数已在分发中改为 " + target + "（其它输出未中断）。");
        return true;
    }

    /// <summary>
    /// 把每一路的实际输出对齐到 <paramref name="deviceIds"/>：只重开真的变了的那几路，
    /// 保持不变的通道不碰，避免无谓的断流。
    /// </summary>
    private void ReconcileOutputs(string?[] deviceIds)
    {
        var snapshot = SnapshotChannels();
        _desiredDeviceIds = new string?[snapshot.Length];

        for (var i = 0; i < snapshot.Length; i++)
        {
            var id = i < deviceIds.Length ? deviceIds[i] : null;
            _desiredDeviceIds[i] = id;

            var channel = snapshot[i];

            if (string.IsNullOrEmpty(id))
            {
                if (channel.IsRunning)
                {
                    channel.Stop();
                }

                continue;
            }

            if (channel.IsRunning && string.Equals(channel.DeviceId, id, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                channel.Start(_enumerator.GetDevice(id), SampleRate);
                RaiseLog("通道 " + channel.Label + " 已接入 " + channel.DeviceName);
            }
            catch (Exception ex)
            {
                RaiseLog("通道 " + channel.Label + " 接入失败：" + ex.Message);
                SetState(AudioEngineState.Degraded);
                ScheduleChannelRecovery(i, id);
            }
        }
    }

    private void RelabelChannels()
    {
        for (var i = 0; i < _channels.Count && i < Labels.Length; i++)
        {
            _channels[i].Relabel(Labels[i]);
        }
    }

    private ChannelOutput[] SnapshotChannels()
    {
        lock (_channelsGate)
        {
            return _channels.ToArray();
        }
    }

    private void AddChannelCore()
    {
        var index = _channels.Count;
        var label = Labels[index];
        var channel = new ChannelOutput(label);
        channel.QueueTargetMs = _queueTargetMs;

        // 注意用 channel.Label 而不是捕获的 label：运行中删掉中间一路后，
        // 后面的通道会重新贴标签，捕获的旧值会让日志指错路。
        channel.Fault += message => RaiseLog("通道 " + channel.Label + " 异常：" + message);
        channel.OutputStopped += message =>
        {
            RaiseLog("通道 " + channel.Label + " 输出中断：" + message);
            SetState(AudioEngineState.Degraded);
            ScheduleChannelRecovery(index, channel.DeviceId);
        };
        _channels.Add(channel);
    }

    // ── 输入源 ─────────────────────────────────────────────────

    /// <summary>
    /// 系统声音：采集默认输出的回环，并把原输出静音（方案 A）。
    /// <paramref name="mutePids"/> 为空表示静音全部 App；给定时只静音这些进程。
    /// </summary>
    public void StartSystem(string?[] deviceIds, int[]? mutePids = null)
    {
        Stop();
        SetState(AudioEngineState.Starting);

        var render = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        // 20 ms 一块：见 LoopbackCapture 的注释。水位 60 ms 能挡住三次回调抖动。
        var loopback = new LoopbackCapture(render, 20);

        StartOutputs(loopback.WaveFormat, deviceIds);

        loopback.DataAvailable += OnCaptureDataAvailable;
        loopback.RecordingStopped += OnCaptureStopped;
        _capture = loopback;

        try
        {
            loopback.StartRecording();
        }
        catch
        {
            AbortStart(loopback);
            throw;
        }

        // 记下这次到底采的是哪个端点：默认设备之后可能被切走（蓝牙断连、用户改默认），
        // 那时候必须能比对出来，否则会一直采一个已经没有声音的端点。
        CurrentSystemCaptureDeviceId = render.ID;
        CurrentSystemCaptureName = render.FriendlyName;
        LastSystemCaptureDeviceId = render.ID;

        MarkRunning("系统音频回环（默认输出：" + render.FriendlyName + "）");
        ArmOriginalMute(mutePids);
        EnableAutoRecovery(() => StartSystem(deviceIds, mutePids));
        RaiseTimerResolution();
    }

    /// <summary>系统回环正在采的端点 id（非系统回环模式时为 null）。</summary>
    public string? CurrentSystemCaptureDeviceId { get; private set; }

    /// <summary>系统回环正在采的端点名，用于界面提示。</summary>
    public string? CurrentSystemCaptureName { get; private set; }

    /// <summary>
    /// 最近一次系统回环采过的端点 id（`Stop()` 之后仍然保留）。
    ///
    /// 用途只有一个：退出程序时判断「当前默认设备是不是当初为了分发才设的那个」，
    /// 是的话把它恢复回去。否则用户关掉程序后默认还指着一个不出声的端点，
    /// 表现就是「软件关了之后耳机一点声音都没有」。
    /// </summary>
    public string? LastSystemCaptureDeviceId { get; private set; }

    /// <summary>
    /// 取当前默认输出端点，用来和采集时的端点比对。
    /// 默认设备变了而采集还挂在旧设备上，表现就是「一直在跑但电平恒为 0」。
    /// </summary>
    public (string Id, string Name)? GetDefaultRenderEndpoint()
    {
        try
        {
            using var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return (device.ID, device.FriendlyName);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 与 <see cref="GetDefaultRenderEndpoint"/> 同义，但**自建枚举器**，可以从后台线程调用。
    ///
    /// 为什么要单独一个：`GetDefaultAudioEndpoint` 是同步 COM 调用，驱动响应慢或默认设备
    /// 正在切换时会阻塞几百毫秒到 1 秒以上。放在 UI 线程上按秒调用，界面就一顿一顿的
    /// （实测日志里那些「界面线程卡顿 800–1200 ms（待机）」就是这么来的）。
    /// 枚举器不能跨线程共用（套间问题），所以这里每次自己开一个。
    /// </summary>
    public static (string Id, string Name)? QueryDefaultRenderEndpoint()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return (device.ID, device.FriendlyName);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 按 App 采集：只采选定进程树。选定进程没有音频会话时这里会抛出异常——
    /// 规格明确要求「报错而不是静默输出静音」。
    /// </summary>
    public void StartProcesses(int[] processIds, string?[] deviceIds)
    {
        Stop();
        SetState(AudioEngineState.Starting);

        if (processIds == null || processIds.Length == 0)
        {
            throw new InvalidOperationException("没有选择要采集的 App。");
        }

        if (!ProcessLoopbackCapture.IsSupported)
        {
            throw new PlatformNotSupportedException(ProcessLoopbackCapture.UnsupportedReason);
        }

        // 规格 F6：选定的 App 没有音频会话时报错，不得静默输出静音。
        if (!ProcessAudio.AnyHasSession(processIds))
        {
            throw new InvalidOperationException(
                "选定的 App 当前没有音频会话。请先在目标 App 里播放声音，或改回「全部 App」。");
        }

        var capture = new ProcessLoopbackCapture(processIds, true, 48000, 2);
        StartOutputs(capture.WaveFormat, deviceIds);

        capture.DataAvailable += OnCaptureDataAvailable;
        capture.RecordingStopped += OnCaptureStopped;
        _processCapture = capture;

        try
        {
            capture.StartRecording();
        }
        catch
        {
            AbortStart(capture);
            throw;
        }

        MarkRunning("按 App 采集（" + processIds.Length + " 个进程）");
        RaiseTimerResolution();

        // 只静音被采集的那几个 App，其他 App 继续正常出声。
        ArmOriginalMute(processIds);
        EnableAutoRecovery(() => StartProcesses(processIds, deviceIds));
    }

    public void StartCaptureDevice(string captureDeviceId, string?[] deviceIds)
    {
        Stop();
        SetState(AudioEngineState.Starting);

        var captureDevice = _enumerator.GetDevice(captureDeviceId);
        var capture = new WasapiCapture(captureDevice, true, 20);

        StartOutputs(capture.WaveFormat, deviceIds);

        capture.DataAvailable += OnCaptureDataAvailable;
        capture.RecordingStopped += OnCaptureStopped;
        _capture = capture;

        try
        {
            capture.StartRecording();
        }
        catch (Exception ex)
        {
            AbortStart(capture);

            // E_ACCESSDENIED 在 Windows 上既可能是麦克风隐私设置没给权限，也可能是
            // 设备被别的程序独占。原始 HRESULT 对用户没有可操作性，换成能照着做的提示。
            if (CaptureFailure.IsAccessDenied(ex))
            {
                throw new InvalidOperationException(CaptureFailure.AccessDeniedHint, ex);
            }

            throw;
        }

        MarkRunning("采集设备：" + captureDevice.FriendlyName);
        RaiseTimerResolution();
        EnableAutoRecovery(() => StartCaptureDevice(captureDeviceId, deviceIds));
    }

    public void StartFile(string path, string?[] deviceIds, bool loop)
    {
        Stop();
        SetState(AudioEngineState.Starting);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException("找不到音频文件：" + path, path);
        }

        var reader = new AudioFileReader(path);

        // 0 帧文件在循环模式里会让 FileLoop 一直读到 0、时钟不前进，进而忙等。
        // 在创建任何输出流之前直接拒绝，给用户明确原因。
        if (reader.Length <= 0)
        {
            reader.Dispose();
            throw new InvalidDataException("音频文件不含有效音频数据（0 帧）：" + Path.GetFileName(path));
        }

        ISampleProvider provider = reader;

        if (provider.WaveFormat.Channels == 1)
        {
            provider = new MonoToStereoSampleProvider(provider);
        }
        else if (provider.WaveFormat.Channels > 2)
        {
            reader.Dispose();
            throw new NotSupportedException("仅支持单声道或立体声文件。");
        }

        var sampleRate = provider.WaveFormat.SampleRate;

        try
        {
            StartOutputs(provider.WaveFormat, deviceIds);
        }
        catch
        {
            // 所有输出都失败时，reader 还没挂到 _reader 上；这里必须自己收掉，
            // 否则每失败一次就漏一个文件句柄。
            reader.Dispose();
            throw;
        }

        RaiseTimerResolution();

        _reader = reader;
        _fileProvider = provider;
        // 5 ms 一块：块太大（旧版是一次 100 ms）会把环形缓冲一次冲爆，
        // 然后设备连读十几次空缓冲，表现为「周期性欠载 + 漂移恒顶饱和」。
        // 注意别再套 Math.Max(512, ...)：512 帧在 48 kHz 下是 10.7 ms，
        // 水位锯齿会翻倍，读数上表现为 +200 ppm 左右的固定正偏。
        _fileBuffer = new float[Math.Max(256, sampleRate / 200) * 2];
        _fileClock = 0;
        _fileCts = new CancellationTokenSource();

        var token = _fileCts.Token;
        var stopwatch = Stopwatch.StartNew();

        _fileThread = new Thread(() => FileLoop(token, stopwatch, loop))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "DuoCast.FilePump"
        };

        // 先置运行标志再开泵：否则空文件 / 极短文件可能在泵线程里先行退出，
        // 把 IsRunning 设回 false 之后又被这里覆盖成 true。
        IsRunning = true;
        SourceDescription = "本地文件：" + Path.GetFileName(path);
        SetState(AudioEngineState.Running);
        _fileThread.Start();

        RaiseLog("已启动：" + SourceDescription + " · " + SampleRate + " Hz");
        LogOutputs();

        // 文件模式同样需要通道级自动恢复：单路端点被占用时，其它路
        // 已经出声，不能让失败那一路永远停在「起步失败」。
        EnableAutoRecovery(() => StartFile(path, deviceIds, loop));
    }

    /// <summary>按设备数组启动所有通道。<c>null</c> 表示空槽，直接跳过。</summary>
    private void StartOutputs(WaveFormat format, string?[] deviceIds)
    {
        var rate = format.SampleRate > 0 ? format.SampleRate : 48000;
        SampleRate = rate;
        _endedNaturally = false;
        SourceHasAudio = false;   // 每次启动都重新判定，别把上一次的结论带过来
        _captureFormat = format;
        _mixBuffer = new float[Math.Max(2048, rate / 4) * 2];

        var started = 0;
        _desiredDeviceIds = new string?[_channels.Count];

        lock (_startupFailuresGate)
        {
            _startupFailures.Clear();
            _startupRecoveryScheduled = false;
        }

        for (var i = 0; i < _channels.Count; i++)
        {
            var id = i < deviceIds.Length ? deviceIds[i] : null;
            _desiredDeviceIds[i] = id;

            if (string.IsNullOrEmpty(id))
            {
                _channels[i].Stop();
                continue;
            }

            MMDevice? device = null;

            try
            {
                device = _enumerator.GetDevice(id);
                _channels[i].Start(device, rate);
                started++;
            }
            catch (Exception ex)
            {
                // 单路失败只记下来，不能把整场分发拖停。mac 的 startChannels
                // 也是逐路 catch 后写 channelFailures，其它通道继续工作。
                try
                {
                    _channels[i].Stop();
                }
                catch
                {
                    // 启动失败后的清理再失败，保留原始异常信息更重要。
                }

                var name = device?.FriendlyName ?? id;

                lock (_startupFailuresGate)
                {
                    _startupFailures.Add(new ChannelStartupFailure(i, id, name, ex.Message));
                }

                RaiseLog("通道 " + _channels[i].Label + " 起步失败（" + name + "）：" + ex.Message);
            }
        }

        if (started == 0)
        {
            var detail = DescribeStartupFailures();
            throw new InvalidOperationException(detail.Length > 0
                ? "所有输出设备都启动失败：" + detail
                : "没有绑定任何输出设备，无法开始分发。");
        }
    }

    private string DescribeStartupFailures()
    {
        lock (_startupFailuresGate)
        {
            return string.Join("；", _startupFailures.Select(f => f.DeviceName + "：" + f.Reason));
        }
    }

    /// <summary>
    /// 自动恢复已启用后，把最近一次起步失败的通道逐个交给重连状态机。
    /// 只排一次；下一轮 StartOutputs 会重置。
    /// </summary>
    private void SchedulePendingStartupRecoveries()
    {
        ChannelStartupFailure[] failures;

        lock (_startupFailuresGate)
        {
            if (_startupRecoveryScheduled || _startupFailures.Count == 0)
            {
                return;
            }

            _startupRecoveryScheduled = true;
            failures = _startupFailures.ToArray();
        }

        foreach (var failure in failures)
        {
            ScheduleChannelRecovery(failure.Index, failure.DeviceId, restartRunning: false);
        }
    }

    private void MarkRunning(string description)
    {
        IsRunning = true;
        SourceDescription = description;
        SetState(AudioEngineState.Running);
        RaiseLog("已启动：" + description + " · " + SampleRate + " Hz / " + (_captureFormat?.Channels ?? 2) + " ch");
        LogOutputs();
    }

    private void LogOutputs()
    {
        var snapshot = SnapshotChannels();

        for (var i = 0; i < snapshot.Length; i++)
        {
            var name = snapshot[i].IsRunning ? snapshot[i].DeviceName : "(空槽)";
            RaiseLog("输出 " + snapshot[i].Label + " = " + name);
        }
    }

    private void AbortStart(IDisposable source)
    {
        try
        {
            source.Dispose();
        }
        catch
        {
            // 忽略清理阶段的二次异常。
        }

        _capture = null;
        _processCapture = null;

        foreach (var channel in SnapshotChannels())
        {
            channel.Stop();
        }

        IsRunning = false;
        SourceDescription = "未启动";
        SetState(AudioEngineState.Faulted);
    }

    /// <summary>
    /// 是否静音「原输出」。默认 **false**，理由见 AppSettings.MuteOriginal 的注释：
    /// 它会留下静音状态（进程被强杀就恢复不了），用户会以为「关了软件之后耳机没声音了」。
    /// </summary>
    public bool MuteOriginalOutput { get; set; }

    private void ArmOriginalMute(int[]? pidFilter)
    {
        if (!MuteOriginalOutput)
        {
            // 不静音也要说一声：否则用户看到「主设备同时在响」会以为是 bug。
            RaiseLog("未静音原输出（默认行为）：原设备会照常出声。"
                + "想关掉它需要在 settings.json 里把 muteOriginal 设为 true，"
                + "但 Windows 上静音会话会连采集一起失掉，通常不划算。");
            return;
        }

        _mute = new OriginalAudioMute(() => PeakLevel);
        _mute.Note += message => RaiseLog(message);
        _mute.Arm(pidFilter);
    }

    // ── 热插拔：单路接入 / 断开 ────────────────────────────────

    /// <summary>
    /// 运行中把某个空槽接上新设备。只影响这一路，其他通道不打断。
    /// 返回 false 表示引擎没在跑（由上层改走「重新开始分发」）。
    /// </summary>
    public bool AttachChannel(int index, string deviceId)
    {
        if (!IsRunning || index < 0 || index >= _channels.Count || string.IsNullOrEmpty(deviceId))
        {
            return false;
        }

        // 先记住目标设备，再去解析端点。GetDevice 自己也可能抛异常
        // （设备刚拔、驱动正在重载）；如果等解析成功才写，失败后重连任务
        // 就没有目标 ID，只能停在「接入失败」。
        if (index < _desiredDeviceIds.Length)
        {
            _desiredDeviceIds[index] = deviceId;
        }

        var device = _enumerator.GetDevice(deviceId);
        _channels[index].Start(device, SampleRate);
        RaiseLog("通道 " + Labels[index] + " 已接入 " + device.FriendlyName);
        return true;
    }

    /// <summary>运行中断开某一路。其他通道继续放，这一路显示「等待设备接入」。</summary>
    public void DetachChannel(int index)
    {
        if (index < 0 || index >= _channels.Count)
        {
            return;
        }

        _channels[index].Stop();
        if (index < _desiredDeviceIds.Length)
        {
            _desiredDeviceIds[index] = null;
        }
        RaiseLog("通道 " + Labels[index] + " 的设备已移除，该路已断开。");
    }

    // ── 自动恢复 ───────────────────────────────────────────────

    private void EnableAutoRecovery(Action restartSource)
    {
        lock (_lifecycleGate)
        {
            CancelRecoveryCore();
            _autoRecover = true;
            _restartSource = restartSource;
            _recoveringSource = false;
            _recoveryCts = new CancellationTokenSource();
        }

        // 与 mac AppModel.start 一致：先把失败通道排进重连，再让 UI 看到运行态。
        SchedulePendingStartupRecoveries();
    }

    private void CancelRecoveryCore()
    {
        var cts = _recoveryCts;
        _recoveryCts = null;
        _autoRecover = false;
        _restartSource = null;

        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
            // 取消竞争中的任务，忽略。
        }

        cts.Dispose();
    }

    /// <summary>
    /// 某一路流还在运行、但渲染帧数不再增长时由健康检查调用。
    /// 与 mac 0.2 的自动重连一致：先把单元停掉再重开，比干等着更容易把
    /// 被系统挂起的蓝牙链路唤醒。重复调用会被去重，不会叠出多条重连任务。
    /// </summary>
    public void RequestChannelRecovery(int index, string reason = "没有音频数据流", bool allowStopped = false)
    {
        ChannelOutput? channel;
        string? deviceId;

        lock (_channelsGate)
        {
            if (index < 0 || index >= _channels.Count)
            {
                return;
            }

            channel = _channels[index];
            deviceId = index < _desiredDeviceIds.Length && !string.IsNullOrEmpty(_desiredDeviceIds[index])
                ? _desiredDeviceIds[index]
                : channel.DeviceId;
        }

        if (channel == null || string.IsNullOrEmpty(deviceId) || !_autoRecover)
        {
            return;
        }

        // 健康检查只处理「流还在跑但不来数据」；运行中 attach/切换失败时
        // 通道已经 Stop，必须允许 allowStopped 才能把这一路重新接起来。
        if (!channel.IsRunning && !allowStopped)
        {
            return;
        }

        var restartRunning = channel.IsRunning;
        RaiseLog("通道 " + channel.Label + " " + reason
            + (restartRunning ? "，尝试重开输出。" : "，尝试重新接入。"));
        ScheduleChannelRecovery(index, deviceId, restartRunning);
    }

    private void ScheduleChannelRecovery(int index, string? deviceId, bool restartRunning = false)
    {
        if (string.IsNullOrEmpty(deviceId) || !_autoRecover)
        {
            return;
        }

        ChannelOutput channel;
        lock (_channelsGate)
        {
            if (index < 0 || index >= _channels.Count)
            {
                return;
            }

            channel = _channels[index];
        }

        // 同一路只允许一条重连任务。OutputStopped 与健康检查可能同时触发，
        // 不去重会在蓝牙挂起时叠出多条 Start/Stop，反而把链路搅乱。
        lock (_recoveryGate)
        {
            if (!_recoveringChannels.Add(channel))
            {
                return;
            }
        }

        var cts = _recoveryCts;
        if (cts == null)
        {
            lock (_recoveryGate)
            {
                _recoveringChannels.Remove(channel);
            }

            return;
        }

        var token = cts.Token;
        var framesAtRequest = channel.RenderedFrames;

        _ = Task.Run(async () =>
        {
            try
            {
                for (var attempt = 0; _reconnectPolicy.CanRetry(attempt); attempt++)
                {
                    try
                    {
                        await Task.Delay(_reconnectPolicy.DelayFor(attempt), token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    if (token.IsCancellationRequested || !_autoRecover)
                    {
                        return;
                    }

                    string? desiredDeviceId;
                    lock (_channelsGate)
                    {
                        // 运行中删掉前面的通道会让后面的通道换下标；按对象
                        // 重新定位，不能再用排队时的 index。
                        var currentIndex = _channels.IndexOf(channel);

                        if (currentIndex < 0)
                        {
                            return;
                        }

                        // 排队期间用户可能已经拔掉/清空/换掉这一路。mac 版
                        // 在 detach/remove 时会 cancelRecovery；这里用目标 ID
                        // 复核，旧任务不能把已经清掉的设备重新接回来。
                        desiredDeviceId = currentIndex < _desiredDeviceIds.Length
                            ? _desiredDeviceIds[currentIndex]
                            : null;
                    }

                    if (string.IsNullOrEmpty(desiredDeviceId))
                    {
                        RaiseLog("通道 " + channel.Label + " 已清空，取消本次重连。");
                        return;
                    }

                    if (!string.Equals(desiredDeviceId, deviceId, StringComparison.Ordinal))
                    {
                        // 不是取消：用户可能在失败后马上换了另一台设备。
                        // 旧任务直接退出会让新目标永远没人重试；改成接力到新目标。
                        RaiseLog("通道 " + channel.Label + " 的重连目标已改变，改为重连新设备。");
                        deviceId = desiredDeviceId;
                    }

                    if (channel.IsRunning)
                    {
                        // 普通 OutputStopped 路径到这里时通道已经停了；健康检查路径
                        // 则是流还在跑但设备没来拉数据。后者要先停再开。
                        if (!restartRunning)
                        {
                            return;
                        }

                        // 等待期间设备自己恢复了数据流，就不要为了重连而人为断一下。
                        if (channel.RenderedFrames != framesAtRequest)
                        {
                            RaiseLog("通道 " + channel.Label + " 数据流已自行恢复，取消重连。");
                            return;
                        }

                        channel.Stop();
                    }

                    try
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        var device = _enumerator.GetDevice(deviceId);
                        channel.Start(device, SampleRate);

                        // Start 期间用户也可能刚好清空/换掉这一路。先复核目标，
                        // 避免旧设备被重新拉起来后一直占着独占模式。
                        string? targetAfterStart;
                        lock (_channelsGate)
                        {
                            var currentIndex = _channels.IndexOf(channel);
                            targetAfterStart = currentIndex >= 0 && currentIndex < _desiredDeviceIds.Length
                                ? _desiredDeviceIds[currentIndex]
                                : null;
                        }

                        if (string.IsNullOrEmpty(targetAfterStart)
                            || !string.Equals(targetAfterStart, deviceId, StringComparison.Ordinal))
                        {
                            channel.Stop();
                            if (string.IsNullOrEmpty(targetAfterStart))
                            {
                                RaiseLog("通道 " + channel.Label + " 在启动过程中被清空，已停止。");
                                return;
                            }

                            RaiseLog("通道 " + channel.Label + " 在启动过程中换了目标，准备重连新设备。");
                            deviceId = targetAfterStart;
                            continue;
                        }

                        // Start() 成功只代表单元配置对了；蓝牙链路被系统挂起时
                        // 它照样返回成功，然后一次回调都不来。等 1.2 秒再看真实帧数。
                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(1200), token);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        if (!token.IsCancellationRequested && channel.RenderedFrames > 0)
                        {
                            SetState(AudioEngineState.Running);
                            RaiseLog("通道 " + channel.Label + " 已自动恢复。");
                            return;
                        }

                        RaiseLog("通道 " + channel.Label + " 重开后仍无数据流（第 " + (attempt + 1) + " 次）。");
                        if (channel.IsRunning)
                        {
                            channel.Stop();
                        }
                    }
                    catch (Exception ex)
                    {
                        RaiseLog("通道 " + channel.Label + " 自动恢复失败（第 " + (attempt + 1) + " 次）：" + ex.Message);
                    }

                    framesAtRequest = channel.RenderedFrames;
                }

                SetState(AudioEngineState.Faulted);
                RaiseLog("通道 " + channel.Label + " 连续恢复失败，已停止重试。");
            }
            finally
            {
                lock (_recoveryGate)
                {
                    _recoveringChannels.Remove(channel);
                }
            }
        });
    }

    private void ScheduleSourceRecovery()
    {
        var restart = _restartSource;
        var cts = _recoveryCts;

        if (restart == null || cts == null || _recoveringSource)
        {
            return;
        }

        _recoveringSource = true;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                for (var attempt = 0; _reconnectPolicy.CanRetry(attempt); attempt++)
                {
                    try
                    {
                        await Task.Delay(_reconnectPolicy.DelayFor(attempt), token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    if (token.IsCancellationRequested || !_autoRecover)
                    {
                        return;
                    }

                    try
                    {
                        RaiseLog("正在尝试恢复音频源（第 " + (attempt + 1) + " 次）…");
                        restart();
                        SetState(AudioEngineState.Running);
                        RaiseLog("音频源已自动恢复。");
                        return;
                    }
                    catch (Exception ex)
                    {
                        RaiseLog("音频源恢复失败（第 " + (attempt + 1) + " 次）：" + ex.Message);
                    }
                }

                SetState(AudioEngineState.Faulted);
                RaiseLog("音频源连续恢复失败，已停止重试。");
            }
            finally
            {
                _recoveringSource = false;
            }
        });
    }

    // ── 采集回调 ───────────────────────────────────────────────

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        var format = _captureFormat;

        if (format == null || e.BytesRecorded <= 0)
        {
            return;
        }

        var frames = e.BytesRecorded / Math.Max(1, format.BlockAlign);

        if (frames <= 0)
        {
            return;
        }

        if (_mixBuffer.Length < frames * 2)
        {
            _mixBuffer = new float[frames * 2];
        }

        var produced = SampleConverter.ToStereoFloat(e.Buffer, e.BytesRecorded, format, _mixBuffer);

        // 只判定一次：拿到非零采样后就永久为 true，避免每块都扫一遍。
        // 阈值与 mac 的 detectAudio 一致（见 SilenceDetector），只用来排除数字静音与极底噪。
        if (!SourceHasAudio && SilenceDetector.HasSignal(_mixBuffer, produced * 2))
        {
            SourceHasAudio = true;
        }

        if (Environment.GetEnvironmentVariable("DUOCAST_DEBUG") == "1")
        {
            var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            _captureFrames += produced;
            _captureChunks++;
            if (_captureLastAt > 0)
            {
                var gap = (now - _captureLastAt) * 1000.0;
                if (gap > _captureMaxGap)
                {
                    _captureMaxGap = gap;
                }
            }

            _captureLastAt = now;

            if (now - _captureLogAt >= 1.0)
            {
                _captureLogAt = now;
                Console.Error.WriteLine("cap chunks/s " + _captureChunks
                    + " frames " + _captureFrames
                    + " maxgap " + _captureMaxGap.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                    + " ms  lastChunk " + (produced / (double)Math.Max(1, SampleRate) * 1000).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " ms");
                _captureChunks = 0;
                _captureFrames = 0;
                _captureMaxGap = 0;
            }
        }

        foreach (var channel in SnapshotChannels())
        {
            channel.Push(_mixBuffer, produced);
        }
    }

    private void OnCaptureStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            RaiseLog("采集已停止：" + e.Exception.Message);
        }
        else
        {
            RaiseLog("采集已停止。");
        }

        // 采集端结束意味着没有数据源了，把输出流一并收回，避免几条空转的渲染流。
        foreach (var channel in SnapshotChannels())
        {
            channel.Stop();
        }

        var mute = _mute;
        _mute = null;
        mute?.Dispose();

        IsRunning = false;
        SourceDescription = "未启动";

        if (_autoRecover && _restartSource != null)
        {
            SetState(AudioEngineState.Reconnecting);
            SourceDescription = "正在重连音频源";
            ScheduleSourceRecovery();
        }
        else
        {
            SetState(AudioEngineState.Idle);
        }
    }

    /// <summary>
    /// 运行中的通道里「水位比目标高出多少」的最大值（毫秒）。空槽与未运行的通道不参与，
    /// 否则它们恒为 0 的读数会把真正超水位的那一路稀释掉。
    /// </summary>
    private double MaxBufferSurplusMs()
    {
        var worst = 0.0;

        foreach (var channel in SnapshotChannels())
        {
            if (!channel.IsRunning)
            {
                continue;
            }

            var surplus = channel.BufferedMs - (channel.QueueTargetMs + Math.Max(0, channel.OffsetMs));

            if (surplus > worst)
            {
                worst = surplus;
            }
        }

        return worst;
    }

    private void FileLoop(CancellationToken token, Stopwatch stopwatch, bool loop)
    {
        try
        {
            var zeroReadStreak = 0;

            while (!token.IsCancellationRequested)
            {
                var provider = _fileProvider;
                var reader = _reader;

                if (provider == null || reader == null)
                {
                    break;
                }

                var read = provider.Read(_fileBuffer, 0, _fileBuffer.Length);
                var frames = 0;

                if (read <= 0)
                {
                    if (!loop)
                    {
                        _endedNaturally = true;
                        RaiseLog("播放结束。");
                        break;
                    }

                    // 回卷只重置读取位置，不重置喂数据时钟（重启 stopwatch 会让泵以为
                    // 自己"跑得太快"而长时间睡下去，把缓冲抽干）。
                    // 关键：回卷这一轮 frames = 0，仍然要走下面的节奏控制。
                    // 早期用 continue 跳过节奏控制，每循环一次就白送一块数据，
                    // 4 秒的测试音 14 秒内循环 3 次，水位数就凭空多出 15 ms，
                    // 表现为「漂移恒偏 +500 ppm」。
                    reader.Position = 0;
                    zeroReadStreak++;

                    // 正常情况下只会在 EOF 出现一次 0；下一轮就能读到数据。
                    // 连续两次仍为 0 说明文件没有可读帧（或解码器拒绝）：加最小节流，
                    // 避免 0 帧文件 + 循环把 CPU 跑满。StartFile 会优先拦掉这种文件。
                    if (zeroReadStreak >= 2)
                    {
                        Thread.Sleep(20);
                    }
                }
                else
                {
                    zeroReadStreak = 0;
                    frames = read / 2;

                    foreach (var channel in SnapshotChannels())
                    {
                        channel.Push(_fileBuffer, frames);
                    }
                }

                // 按真实时间节奏喂数据，并恒定领先实时 PumpLeadSeconds 秒。
                //
                // 旧写法是「水位对齐 0」：泵以 1:1 实时速度送料，环形缓冲里永远只有
                // 个位数毫秒，任何一次线程调度抖动都直接计成欠载（实测每秒涨 370 ms）。
                // 现在一开始就抢跑到 lead 秒，缓冲立刻灌满、预灌条件马上满足，
                // 之后匀速补料，水位稳定在 target 上，抖动全部被这 60 ms 吸收。
                // 顺带好处：用户在运行中调大「延迟」时 lead 变大，ahead 立刻变负，
                // 泵会自动抢跑把水位补上去，不用重开输出流。
                _fileClock += frames / (double)SampleRate;
                var ahead = _fileClock - stopwatch.Elapsed.TotalSeconds - PumpLeadSeconds;

                // 冷启动抹平：WASAPI 的首个渲染回调往往比泵线程晚几十毫秒才来，
                // 这段时间泵已经按实时节奏送完料，于是水位永久高出目标一截
                // （实测 60 ms 目标上跑出 102 ms）。只靠 ±0.2% 的漂移补偿抽回来
                // 要 20 秒，用户开局看到的是一路 +1900 ppm 的假象。
                // 这里把「高出目标的部分」直接算成已经领先，几轮之内就把水位压回去。
                var surplusMs = MaxBufferSurplusMs();

                if (surplusMs > 15.0)
                {
                    // 留 15 ms 死区，避免和漂移控制器互相顶牛。
                    var throttle = (surplusMs - 15.0) * 0.001;

                    if (throttle > ahead)
                    {
                        ahead = throttle;
                    }
                }

                if (ahead > 0.0005)
                {
                    var sleep = (int)Math.Min(20, ahead * 1000);
                    if (sleep > 0)
                    {
                        Thread.Sleep(sleep);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RaiseLog("文件播放中断：" + ex.Message);
        }
        finally
        {
            // 非取消退出（播完 / 解码异常）说明数据源没了，把输出流一起收回，
            // 让界面能通过 IsRunning 感知到「已经停了」。
            if (!token.IsCancellationRequested)
            {
                foreach (var channel in SnapshotChannels())
                {
                    channel.Stop();
                }

                IsRunning = false;
                SourceDescription = "未启动";
                SetState(AudioEngineState.Idle);
            }
        }
    }

    // ── 停止 ───────────────────────────────────────────────────

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            CancelRecoveryCore();

            lock (_startupFailuresGate)
            {
                _startupFailures.Clear();
                _startupRecoveryScheduled = false;
            }

            var capture = _capture;
            _capture = null;

            if (capture != null)
            {
                capture.DataAvailable -= OnCaptureDataAvailable;
                capture.RecordingStopped -= OnCaptureStopped;

                try
                {
                    capture.StopRecording();
                }
                catch
                {
                    // 设备已移除时忽略。
                }

                capture.Dispose();
            }

            var processCapture = _processCapture;
            _processCapture = null;

            if (processCapture != null)
            {
                processCapture.DataAvailable -= OnCaptureDataAvailable;
                processCapture.RecordingStopped -= OnCaptureStopped;

                try
                {
                    processCapture.StopRecording();
                }
                catch
                {
                    // 忽略。
                }

                processCapture.Dispose();
            }

            if (_fileCts != null)
            {
                try
                {
                    _fileCts.Cancel();
                }
                catch
                {
                    // 忽略。
                }

                _fileThread?.Join(300);
                _fileCts.Dispose();
                _fileCts = null;
                _fileThread = null;
            }

            _fileProvider = null;

            if (_reader != null)
            {
                _reader.Dispose();
                _reader = null;
            }

            if (_mute != null)
            {
                _mute.Disarm();
                _mute.Dispose();
                _mute = null;
            }

            foreach (var channel in SnapshotChannels())
            {
                channel.Stop();
            }

            if (IsRunning)
            {
                RaiseLog("已停止分发。");
            }

            IsRunning = false;
            SourceDescription = "未启动";
            SetState(AudioEngineState.Idle);
            CurrentSystemCaptureDeviceId = null;
            CurrentSystemCaptureName = null;

            // 1 ms 定时器是进程级资源，停分发就还回去，别让系统一直背着
            // 高精度定时器（会让 CPU 无法进入深睡眠）。
            LowerTimerResolution();
        }
    }

    private void RaiseLog(string message) => Log?.Invoke(message);

    public void Dispose()
    {
        Stop();

        var channels = SnapshotChannels();

        foreach (var channel in channels)
        {
            channel.Dispose();
        }

        lock (_channelsGate)
        {
            _channels.Clear();
        }

        _enumerator.Dispose();
    }
}


