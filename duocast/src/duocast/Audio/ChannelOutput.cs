using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DuoCast.Audio;

/// <summary>
/// 单个输出通道：环形缓冲 + WASAPI 渲染流 + 独立软件增益 + 时钟漂移补偿。
///
/// 漂移补偿原理：
///   两个物理声卡的时钟不同源，长时间播放必然出现「一个快一个慢」。
///   这里以环形缓冲的堆积量作为误差信号，用比例控制器微调读取速率
///   （±0.2%，即 ±2000 ppm），既不改变音高感知，又能拉住缓冲水位。
///
/// 运行时重配置：
///   BufferMs 变化会在分发过程中重建 WasapiOut（环形缓冲内容与读指针保留），
///   代价是一次极短的断流；重建后重新进入「预灌」状态，不会把断流计成欠载。
/// </summary>
public sealed class ChannelOutput : IDisposable
{
    private readonly StereoRing _ring;
    private readonly object _lifecycleGate = new();

    private WasapiOut? _output;
    private ChannelProvider? _provider;
    private MMDevice? _device;
    private float[] _applyBuffer = Array.Empty<float>();

    private double _readPosition;
    private volatile bool _primed;
    private volatile bool _running;
    private volatile bool _driftCompensation = true;
    private volatile int _bufferMs = 10;
    private volatile int _queueTargetMs = 60;
    private volatile float _peak;
    private long _underruns;
    private long _resampleCounter;
    private long _renderedFrames;
    private readonly ClockController _clock = new();

    /// <summary>当前是否处于「环里没数据」的静默期（端点静默后 WASAPI 不再送数据）。</summary>
    private bool _silent;

    /// <summary>静默期累计渲染了多少块（诊断用）。</summary>
    private long _silentPulls;

    /// <summary>因积压过多而强行对齐读指针的次数（诊断用）。</summary>
    private long _resyncs;

    /// <summary>当前实际施加的增益。逐块斜坡逼近 <see cref="Volume"/>，避免滑杆拖动时出现台阶噪声。</summary>
    private float _gain = 0.8f;

    /// <summary>淡入：预灌完成的那一刻起算，20 ms 内从 0 升到满，消除首块起播的爆音。</summary>
    private int _fadeInRemaining;
    private int _fadeInTotal;

    /// <summary>淡出：由 <see cref="Stop"/> 设置，渲染线程按剩余帧数把信号压到 0。</summary>
    private int _fadeOutRemaining;
    private int _fadeOutTotal;


    public ChannelOutput(string label, int capacitySeconds = 2)
    {
        Label = label;
        _ring = new StereoRing(48000 * capacitySeconds);
    }

    /// <summary>输出流被重建或初始化失败时抛出异常消息，由上层转成界面提示。</summary>
    public event Action<string>? Fault;

    /// <summary>输出流意外停止（设备拔出、驱动重置、端点被占用）时触发，用于自动重连。</summary>
    public event Action<string>? OutputStopped;

    /// <summary>
    /// 通道标签（A / B / C）。运行中删掉中间一路时，后面的通道要依次前移，
    /// 标签必须跟着改，否则日志和告警会指向错误的那一路。
    /// </summary>
    public string Label { get; private set; }

    internal void Relabel(string label) => Label = label;

    /// <summary>本通道的 10 段图示均衡。放在软件增益之前，避免增益改变后还要重算滤波系数。</summary>
    public TenBandEqualizer Equalizer { get; } = new();

    public int SampleRate { get; private set; } = 48000;

    /// <summary>
    /// WASAPI 共享模式下的建议缓冲（毫秒）。越小延迟越低、越容易欠载。
    /// 运行中修改会重建输出流，立即生效。
    /// </summary>
    public int BufferMs
    {
        get => _bufferMs;
        set
        {
            var next = Math.Clamp(value, 3, 200);
            if (next == _bufferMs)
            {
                return;
            }

            _bufferMs = next;

            lock (_lifecycleGate)
            {
                if (_running)
                {
                    ReinitializeOutputCore();
                }
            }
        }
    }

    /// <summary>通道间的额外延迟补偿（毫秒）。正值 = 该通道更晚出声。</summary>
    public int OffsetMs { get; set; }

    /// <summary>
    /// 环形缓冲的目标水位（毫秒）——这才是真正决定端到端延迟的那只旋钮。
    ///
    /// 必须与 <see cref="BufferMs"/> 分开：<c>BufferMs</c> 只决定 WasapiOut 自己那层
    /// 共享模式缓冲（渲染线程多久被叫一次），而水位目标决定「写进去的数据要排多久
    /// 才轮到播出」。把水位目标压到 BufferMs 同级（旧版是 10 ms）会让生产者与消费者
    /// 速度完全相等、缓冲里只剩个位数毫秒，任何一次线程调度抖动都直接变成欠载。
    /// </summary>
    public int QueueTargetMs
    {
        get => _queueTargetMs;
        set
        {
            var next = Math.Clamp(value, 20, 500);

            if (next == _queueTargetMs)
            {
                return;
            }

            _queueTargetMs = next;

            // 目标水位变了就重新进入预灌：调大时等新水位攒够再出声，
            // 调小时下一块按新目标立即继续，不再让 ASRC 用 ±0.2% 慢慢爬十几秒。
            _primed = false;
        }
    }

    /// <summary>软件增益，1.0 = 0 dB。范围 0 ~ 1.5。</summary>
    public float Volume { get; set; } = 0.8f;

    public bool Muted { get; set; }

    /// <summary>
    /// ASRC 漂移补偿开关。关闭后按 1:1 速率读取，两块声卡时钟不同源时
    /// 水位会单向漂移，最终撞到缓冲边界（表现为周期性爆音或断流）。
    /// </summary>
    public bool DriftCompensation
    {
        get => _driftCompensation;
        set => _driftCompensation = value;
    }

    public string DeviceName { get; private set; } = "(未选择)";

    /// <summary>当前绑定的端点稳定 ID（<c>MMDevice.ID</c>）。空槽为 null。</summary>
    public string? DeviceId { get; private set; }

    /// <summary>
    /// 已渲染帧数。这是「设备是否真的在拉数据」的唯一可信判据：
    /// 流启动成功不代表设备在要数据——蓝牙链路被系统挂起时 WasapiOut 照样 Play()，
    /// 然后渲染线程一次回调都不来。启动 1 秒后此值仍为 0，即可判定该路无数据流。
    /// </summary>
    public long RenderedFrames => Interlocked.Read(ref _renderedFrames);

    public float PeakLevel => _peak;


    /// <summary>累计欠载帧数。</summary>
    public long Underruns => Interlocked.Read(ref _underruns);

    /// <summary>累计欠载时长（毫秒），比帧数更直观。</summary>
    public double UnderrunMs => Underruns / (double)Math.Max(1, SampleRate) * 1000.0;

    /// <summary>当前缓冲水位（毫秒）。与 BufferMs + OffsetMs 的目标值比较可以判断收敛情况。</summary>
    public double BufferedMs => (_ring.TotalWritten - _readPosition) / (double)Math.Max(1, SampleRate) * 1000.0;

    /// <summary>当前读取速率修正量（ppm）。负值 = 正在放慢读取。</summary>
    public double CorrectionPpm => _clock.CorrectionPpm;

    /// <summary>当前是否处于采集端静默（端点没有音频流）而输出静音的状态。</summary>
    public bool IsSilent => _silent;

    /// <summary>静默期累计渲染块数（诊断用，正常播放时应为 0 或很小）。</summary>
    public long SilentPulls => Interlocked.Read(ref _silentPulls);

    /// <summary>因积压过多而强行对齐读指针的次数（诊断用）。</summary>
    public long Resyncs => Interlocked.Read(ref _resyncs);

    public bool IsRunning => _running;

    public void Start(MMDevice device, int sampleRate)
    {
        lock (_lifecycleGate)
        {
            StopCore();

            SampleRate = sampleRate;
            _ring.Reset();
            _readPosition = 0;
            _primed = false;
            _peak = 0f;
            _underruns = 0;
            _resampleCounter = 0;
            _clock.Reset();
            _fadeInRemaining = 0;
            _fadeOutRemaining = 0;
            _silent = false;
            _silentPulls = 0;
            _resyncs = 0;
            // 输出流尚未启动，增益直接到位；淡入交给渲染端的包络处理，
            // 否则预灌的 60 ms 数据会把斜坡白白消耗掉，起播时照样是硬切。
            _gain = Muted ? 0f : Volume;
            Interlocked.Exchange(ref _renderedFrames, 0);

            // 先按本次采样率重建滤波系数，再让通道进入运行态。
            Equalizer.Prepare(sampleRate);
            _running = true;

            _provider = new ChannelProvider(this, sampleRate);
            _device = device;

            try
            {
                CreateOutputCore();
            }
            catch
            {
                _running = false;
                _primed = false;
                _device = null;
                _provider = null;
                throw;
            }

            DeviceName = device.FriendlyName;
            DeviceId = device.ID;
        }
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            // 直接丢弃缓冲会留下一个突发边沿，听感上就是一声「咔」。先让渲染端把
            // 12 ms 的淡出播完再拆流；渲染线程没在拉数据时最多等 30 ms 就放弃，
            // 不能让一次 Stop 把界面卡住（Stop 可能从 UI 线程调用）。
            FadeOutAndWait();
            StopCore();
        }
    }

    private void FadeOutAndWait()
    {
        if (!_running || !_primed)
        {
            return;
        }

        var frames = Math.Max(1, SampleRate * 12 / 1000);
        _fadeOutTotal = frames;
        Volatile.Write(ref _fadeOutRemaining, frames);

        var deadline = Environment.TickCount64 + 30;

        while (Volatile.Read(ref _fadeOutRemaining) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(1);
        }
    }

    private void CreateOutputCore()
    {
        var device = _device;
        var provider = _provider;
        if (device == null || provider == null)
        {
            return;
        }

        var output = new WasapiOut(device, AudioClientShareMode.Shared, true, Math.Max(3, _bufferMs));

        try
        {
            output.Init(provider);
            output.Play();
        }
        catch
        {
            try
            {
                output.Dispose();
            }
            catch
            {
                // 忽略清理阶段的二次异常。
            }

            throw;
        }

        _output = output;
        output.PlaybackStopped += OnPlaybackStopped;
    }

    /// <summary>替换 BufferMs 后重开输出流：环形缓冲与读指针保留，仅重建渲染端。</summary>
    private void ReinitializeOutputCore()
    {
        var device = _device;
        var provider = _provider;

        if (device == null || provider == null)
        {
            return;
        }

        FadeOutAndWait();
        ReleaseOutput();

        try
        {
            // 重新预灌，避免把重建造成的短暂空缺计成欠载。
            _primed = false;
            CreateOutputCore();
        }
        catch (Exception ex)
        {
            _running = false;
            Fault?.Invoke("重建输出流失败（" + _bufferMs + " ms）：" + ex.Message);
        }
    }

    private void StopCore()
    {
        _running = false;
        _primed = false;
        _device = null;
        _provider = null;
        _clock.Reset();
        _fadeInRemaining = 0;
        Volatile.Write(ref _fadeOutRemaining, 0);
        DeviceId = null;

        ReleaseOutput();
    }

    private void ReleaseOutput()
    {
        var output = _output;
        _output = null;

        if (output == null)
        {
            return;
        }

        try
        {
            output.PlaybackStopped -= OnPlaybackStopped;
            output.Stop();
        }
        catch
        {
            // 设备已被拔出时 Stop 可能抛异常，忽略即可。
        }

        output.Dispose();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (!_running)
        {
            return;
        }

        // 先摘掉运行标志：上层重连时 Start() 会走 StopCore/ReleaseOutput，
        // 不能让这一个旧回调再把新流误判成“又停了”。
        _running = false;
        _primed = false;

        var message = e.Exception?.Message ?? "输出流已停止";
        Fault?.Invoke(message);
        OutputStopped?.Invoke(message);
    }

    /// <summary>由采集线程调用：过均衡 → 施加增益 → 写入环形缓冲。</summary>
    public void Push(float[] interleavedStereo, int frames)
    {
        if (!_running || frames <= 0)
        {
            return;
        }

        var needed = frames * 2;
        if (_applyBuffer.Length < needed)
        {
            _applyBuffer = new float[needed];
        }

        // 先拷贝再原地滤波，输入缓冲属于采集回调，不就地改写。
        Array.Copy(interleavedStereo, _applyBuffer, needed);
        Equalizer.Process(_applyBuffer, frames);

        // 增益做块内线性斜坡，而不是整块直接乘目标值：
        // 拖动音量滑杆时每 20 ms 就跳一个台阶，直接乘会在每个块边界产生宽带脉冲，
        // 听感是「沙沙」的 zipper 噪声。一个块内过渡完（5–20 ms）人耳分辨不出，
        // 又足以把台阶抹平。
        var target = Muted ? 0f : Volume;
        var gain = _gain;
        var step = 0f;

        if (MathF.Abs(target - gain) > 0.00001f)
        {
            step = (target - gain) / frames;
        }

        var peak = 0f;

        for (var i = 0; i < needed; i++)
        {
            if (step != 0f)
            {
                gain += step;
            }

            var v = _applyBuffer[i] * gain;
            _applyBuffer[i] = v;

            var a = v < 0 ? -v : v;
            if (a > peak)
            {
                peak = a;
            }
        }

        if (step != 0f)
        {
            _gain = target;
        }

        _ring.Write(_applyBuffer, frames);
        _peak = peak;
    }

    /// <summary>由 WASAPI 渲染线程调用：从环形缓冲拉取一帧块。</summary>
    internal void Pull(float[] destination, int frames)
    {
        if (!_running)
        {
            Array.Clear(destination, 0, frames * 2);
            return;
        }

        // 渲染线程真的进来了：这是「设备在拉数据」的证据，与流是否启动成功无关。
        Interlocked.Add(ref _renderedFrames, frames);

        var target = (_queueTargetMs + Math.Max(0, OffsetMs)) * 0.001 * SampleRate;
        if (target < SampleRate * 0.005)
        {
            target = SampleRate * 0.005; // 至少 5 ms，避免空跑
        }

        var available = _ring.TotalWritten - _readPosition;

        if (!_primed)
        {
            if (available < target)
            {
                Array.Clear(destination, 0, frames * 2);
                return;
            }

            _primed = true;

            // 起播淡入 20 ms：第一块数据如果从非零样本开始（文件切在波形中间、
            // 回环正好采到鼓点），直接播就是一个边沿，听起来是「啪」。
            _fadeInTotal = Math.Max(1, SampleRate * 20 / 1000);
            _fadeInRemaining = _fadeInTotal;
        }

        // ── 静默期重同步（这一段的由来见文件末尾的注释）────────────────
        //
        // 端点静默约十秒后，WASAPI 回环不再送数据（音频引擎把 stream 挂起了），
        // 写指针 `TotalWritten` 停住；而读指针在 ReadInterpolated 里是 `pos += step`
        // 无条件推进的。于是水位变成负数：静默 10 秒就是 −10000 ms。
        // 恢复播放时，所有采样都落在「写指针还没写到的位置」，输出整整 10 秒静音——
        // 用户感受到的就是「延迟、放不出声」。
        //
        // 修法：读空的那一刻就把读指针贴回写指针。水位永远不为负，新数据一到立刻接上。
        // 静默期间每块只多一次赋值，可以忽略。
        if (available <= 0)
        {
            _readPosition = _ring.TotalWritten;

            _silent = true;

            Interlocked.Increment(ref _silentPulls);

            // 静默期没有数据可调，补偿器不该在这里"发力"：它会把误差算成 −2000 ppm
            // 顶到饱和，恢复后还压着读取速度，水位从 0 爬到 60 ms 要三十秒。
            _clock.Reset();

            // 刻意不计入 _underruns：欠载的含义是「有数据但来不及」，
            // 而这里根本没数据（端点静默），混在一起会让真正的欠载查不出来。
            Array.Clear(destination, 0, frames * 2);
            return;
        }

        if (_silent)
        {
            // 数据回来了。此时水位是 0，直接以 0 水位起播每块都会见底——
            // 退回「等预灌」状态，攒够目标水位再出声，只多等 60 ms，感知不到。
            // 本块仍然输出静音（_primed 的检查在下一块才生效）。
            _silent = false;
            _primed = false;
            _clock.Reset();
            Array.Clear(destination, 0, frames * 2);
            return;
        }

        // 反方向的异常：长时间安静后突然涌入一大批（回环恢复时驱动可能补交缓冲），
        // 或者进程被挂起过。这时只保留目标水位，别把秒级延迟带进输出。
        var backlogLimit = target + SampleRate;
        if (available > backlogLimit)
        {
            _readPosition = _ring.TotalWritten - target;
            available = target;
            Interlocked.Increment(ref _resyncs);
        }

        // 缓冲高于目标 → 加快读取；低于目标 → 放慢读取。PI 控制器负责稳态误差。
        var correction = 0.0;
        if (_driftCompensation)
        {
            var errorMs = (available - target) / Math.Max(1, SampleRate) * 1000.0;
            correction = _clock.Update(errorMs, frames / (double)Math.Max(1, SampleRate));
        }
        else
        {
            _clock.Reset();
        }

        var step = 1.0 + correction;

        _ring.ReadInterpolated(_readPosition, step, destination, frames, out var endPosition, out var underruns);
        _readPosition = endPosition;

        if (Math.Abs(correction) > 0.000002)
        {
            Interlocked.Increment(ref _resampleCounter);
        }

        if (underruns > 0)
        {
            Interlocked.Add(ref _underruns, underruns);
        }

        ApplyEnvelopes(destination, frames);
    }

    /// <summary>
    /// 在渲染线程上施加淡入 / 淡出包络。两个包络都按「剩余帧数」推进，
    /// 因此不依赖块大小：渲染块是 10 ms 还是 3 ms 都会在同一个时间长度内完成。
    /// </summary>
    private void ApplyEnvelopes(float[] destination, int frames)
    {
        var fadeOut = Volatile.Read(ref _fadeOutRemaining);

        if (fadeOut > 0)
        {
            var total = Math.Max(1, _fadeOutTotal);
            var n = Math.Min(frames, fadeOut);

            for (var f = 0; f < n; f++)
            {
                var g = (fadeOut - f) / (float)total;
                destination[f * 2] *= g;
                destination[f * 2 + 1] *= g;
            }

            // 淡出结束后剩余的样本一律补静音，避免「已经淡完又被塞回半块原始信号」。
            for (var f = n; f < frames; f++)
            {
                destination[f * 2] = 0f;
                destination[f * 2 + 1] = 0f;
            }

            Volatile.Write(ref _fadeOutRemaining, fadeOut - n);
        }

        if (_fadeInRemaining > 0)
        {
            var total = Math.Max(1, _fadeInTotal);
            var n = Math.Min(frames, _fadeInRemaining);

            for (var f = 0; f < n; f++)
            {
                var g = (total - _fadeInRemaining + f) / (float)total;
                destination[f * 2] *= g;
                destination[f * 2 + 1] *= g;
            }

            _fadeInRemaining -= n;
        }
    }

    public void Dispose()
    {
        Stop();
    }

    /// <summary>把 ChannelOutput 适配成 NAudio 的渲染源，输出 IEEE float 立体声。</summary>
    private sealed class ChannelProvider : IWaveProvider
    {
        private readonly ChannelOutput _owner;
        private readonly int _maxFrames;
        private float[] _frames;
        private byte[] _bytes;

        public ChannelProvider(ChannelOutput owner, int sampleRate)
        {
            _owner = owner;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
            _maxFrames = Math.Max(2048, sampleRate / 8);
            _frames = new float[_maxFrames * 2];
            _bytes = new byte[_maxFrames * 8];
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            var frames = count / 8;
            if (frames <= 0)
            {
                return 0;
            }

            if (_frames.Length < frames * 2)
            {
                _frames = new float[frames * 2];
                _bytes = new byte[frames * 8];
            }

            _owner.Pull(_frames, frames);
            Buffer.BlockCopy(_frames, 0, buffer, offset, frames * 8);
            return frames * 8;
        }
    }
}
