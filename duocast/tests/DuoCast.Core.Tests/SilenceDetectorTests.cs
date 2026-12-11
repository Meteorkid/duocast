using DuoCast.Audio;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class SilenceDetectorTests
{
    [Fact]
    public void AllZeroIsSilence()
    {
        var buffer = new float[2048];

        Assert.False(SilenceDetector.HasSignal(buffer, buffer.Length));
    }

    [Fact]
    public void EmptyBufferIsSilence()
    {
        Assert.False(SilenceDetector.HasSignal(new float[64], 0));
    }

    [Fact]
    public void BelowThresholdIsStillSilence()
    {
        var buffer = new float[16];
        buffer[3] = 5e-7f;   // 低于 1e-6 的底噪

        Assert.False(SilenceDetector.HasSignal(buffer, buffer.Length));
    }

    [Fact]
    public void NegativeHalfCycleCountsAsSignal()
    {
        // 只看绝对值：正弦波负半轴的采样同样证明「有声音」。
        var buffer = new float[16];
        buffer[9] = -1e-4f;

        Assert.True(SilenceDetector.HasSignal(buffer, buffer.Length));
    }

    [Fact]
    public void SignalBeyondCountIsIgnored()
    {
        // 缓冲区按需扩容，尾巴上的旧数据不属于这一块，不能拿它判定有声音。
        var buffer = new float[16];
        buffer[12] = 0.5f;

        Assert.False(SilenceDetector.HasSignal(buffer, 8));
    }

    [Fact]
    public void CountLargerThanBufferIsClamped()
    {
        var buffer = new float[8];
        buffer[7] = 0.25f;

        Assert.True(SilenceDetector.HasSignal(buffer, 4096));
    }

    [Fact]
    public void FullScaleIsSignal()
    {
        var buffer = new float[] { 0f, 0f, 1f };

        Assert.True(SilenceDetector.HasSignal(buffer, buffer.Length));
    }
}
