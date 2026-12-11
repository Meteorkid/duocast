using System;
using System.Threading;

namespace DuoCast.Audio;

/// <summary>
/// 交错立体声（L,R,L,R...）float32 环形缓冲。
///
/// 单生产者 / 单消费者（SPSC）无锁实现：
///   · 生产者只有一路（采集回调线程，或文件泵线程），独占写指针 <see cref="_written"/>；
///   · 消费者只有一路（WASAPI 渲染线程），读位置由 <see cref="ReadInterpolated"/> 的
///     调用方自己持有，本类不存。
///   写端先写数据、再 <see cref="Volatile.Write"/> 发布写指针；读端 <see cref="Volatile.Read"/>
///   拿到快照后才去读数据，靠这两个栅栏保证「读到的样本一定已经写完」。
///
/// 为什么不继续用锁：读这一侧跑在 WASAPI 渲染线程上，是实时线程。持锁意味着
/// 一次采集线程的调度抖动（或被抢占）就能把渲染线程顶到掉数据；而这个缓冲本来
/// 就是 SPSC 结构，锁是多余的开销。规格 §10.5 也把它列为待改项。
///
/// 容量取 2 的幂，写路径因此可以整块 <see cref="Array.Copy(float[],int,float[],int,int)"/>，
/// 最多两段（尾部 + 回卷到头部），不必逐帧算下标。
/// </summary>
public sealed class StereoRing
{
    private readonly float[] _buffer;
    private readonly int _mask;
    private readonly int _capacity;

    /// <summary>累计写入帧数。只由生产者推进；消费者与界面通过 Volatile 读取。</summary>
    private long _written;

    public StereoRing(int capacityFrames)
    {
        var capacity = 1;
        while (capacity < capacityFrames)
        {
            capacity <<= 1;
        }

        _capacity = capacity;
        _buffer = new float[capacity * 2];
        _mask = capacity - 1;
    }

    public int CapacityFrames => _capacity;

    /// <summary>累计写入帧数（快照）。</summary>
    public long TotalWritten => Volatile.Read(ref _written);

    /// <summary>
    /// 清空缓冲。只允许在「没有消费者在跑」时调用（<see cref="ChannelOutput.Start"/> 里
    /// 已经先停掉旧输出流）；运行中调用会让正在读的那一块落成静音，不会崩。
    /// </summary>
    public void Reset()
    {
        Array.Clear(_buffer, 0, _buffer.Length);
        Volatile.Write(ref _written, 0);
    }

    /// <summary>写入交错立体声数据。溢出时丢弃最旧数据（只保留最后 capacity 帧）。</summary>
    public void Write(float[] interleaved, int frames)
    {
        if (frames <= 0)
        {
            return;
        }

        var offsetFrames = 0;

        if (frames > _capacity)
        {
            offsetFrames = frames - _capacity;
            frames = _capacity;
        }

        // 写指针只有生产者会动，不需要 Interlocked；Volatile 读是为了避免编译器把
        // 后续的 Volatile.Write 重排到数据写之前（x86 上等价，ARM 上必要）。
        var start = Volatile.Read(ref _written);
        var slot = (int)(start & _mask);
        var first = Math.Min(frames, _capacity - slot);

        // 第一段：从 slot 到缓冲尾部。
        Array.Copy(interleaved, offsetFrames * 2, _buffer, slot * 2, first * 2);

        // 第二段：回卷到头部。
        if (first < frames)
        {
            Array.Copy(interleaved, (offsetFrames + first) * 2, _buffer, 0, (frames - first) * 2);
        }

        Volatile.Write(ref _written, start + frames);
    }

    /// <summary>
    /// 从 startPos（帧，可为小数）开始按 step 步进读取，用线性插值做亚采样重采样。
    /// 返回结束位置与欠载帧数（欠载处补静音）。
    ///
    /// 写指针在入口取一次快照：读到一半生产者又写了也没关系——快照之外的区域本来就不该读。
    /// 反过来若每帧重读，反而会出现「前半块按旧水位判断、后半块按新水位判断」的撕裂。
    /// </summary>
    public void ReadInterpolated(double startPos, double step, float[] dest, int frames,
        out double endPos, out int underrunFrames)
    {
        var buffer = _buffer;
        var mask = _mask;
        var written = Volatile.Read(ref _written);

        var pos = startPos;
        var underruns = 0;
        var lastValid = written - 1;
        var oldestValid = written - _capacity;

        for (int f = 0, d = 0; f < frames; f++, d += 2)
        {
            var i0 = (long)pos;

            if (i0 > lastValid || i0 < oldestValid)
            {
                dest[d] = 0f;
                dest[d + 1] = 0f;
                underruns++;
            }
            else if (i0 == lastValid)
            {
                // 最后一帧没有 i0+1 可插值，直接取当前帧，不能当成欠载。
                var s0 = (int)(i0 & mask) * 2;
                dest[d] = buffer[s0];
                dest[d + 1] = buffer[s0 + 1];
            }
            else
            {
                var frac = (float)(pos - i0);
                var s0 = (int)(i0 & mask) * 2;
                var s1 = ((int)((i0 + 1) & mask)) * 2;
                var l0 = buffer[s0];
                var r0 = buffer[s0 + 1];
                var l1 = buffer[s1];
                var r1 = buffer[s1 + 1];

                dest[d] = l0 + (l1 - l0) * frac;
                dest[d + 1] = r0 + (r1 - r0) * frac;
            }

            pos += step;
        }

        endPos = pos;
        underrunFrames = underruns;
    }
}
