using System;
using System.Threading.Tasks;
using DuoCast.Audio;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class StereoRingTests
{
    private static float[] Frames(params float[] values)
    {
        var result = new float[values.Length * 2];
        for (var i = 0; i < values.Length; i++)
        {
            result[i * 2] = values[i];
            result[i * 2 + 1] = values[i];
        }

        return result;
    }

    [Fact]
    public void CapacityRoundsUpToPowerOfTwo()
    {
        Assert.Equal(1, new StereoRing(1).CapacityFrames);
        Assert.Equal(1024, new StereoRing(1000).CapacityFrames);
        Assert.Equal(1024, new StereoRing(1024).CapacityFrames);
    }

    [Fact]
    public void ZeroOrNegativeWriteDoesNothing()
    {
        var ring = new StereoRing(8);

        ring.Write(Frames(1, 2), 0);
        ring.Write(Frames(1, 2), -1);

        Assert.Equal(0, ring.TotalWritten);
    }

    [Fact]
    public void TotalWrittenAccumulates()
    {
        var ring = new StereoRing(8);

        ring.Write(Frames(1, 2), 2);
        ring.Write(Frames(3, 4), 2);

        Assert.Equal(4, ring.TotalWritten);
    }

    [Fact]
    public void ReadsExactFrames()
    {
        var ring = new StereoRing(8);
        ring.Write(Frames(1, 2, 3, 4), 4);

        var dest = new float[6];
        ring.ReadInterpolated(0, 1, dest, 3, out var end, out var underrun);

        Assert.Equal(0, underrun);
        Assert.Equal(3, end);
        Assert.Equal(1f, dest[0]);
        Assert.Equal(2f, dest[2]);
        Assert.Equal(3f, dest[4]);
    }

    [Fact]
    public void LastFrameHoldsCurrentSampleInsteadOfUnderrun()
    {
        var ring = new StereoRing(8);
        ring.Write(Frames(1, 2, 3, 4), 4);

        var dest = new float[8];
        ring.ReadInterpolated(0, 1, dest, 4, out var end, out var underrun);

        // 最后一帧没有 i0 + 1 可插值，应直接取当前帧；把它当欠载会丢一帧。
        Assert.Equal(0, underrun);
        Assert.Equal(4, end);
        Assert.Equal(3f, dest[4]);
        Assert.Equal(3f, dest[5]);
        Assert.Equal(4f, dest[6]);
        Assert.Equal(4f, dest[7]);
    }

    [Fact]
    public void EmptyRingReturnsSilenceAndUnderruns()
    {
        var ring = new StereoRing(8);
        var dest = new float[8];

        ring.ReadInterpolated(0, 1, dest, 4, out var end, out var underrun);

        Assert.Equal(4, end);
        Assert.Equal(4, underrun);
        Assert.All(dest, sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public void WrapAroundReadsNewestFrames()
    {
        var ring = new StereoRing(4);
        ring.Write(Frames(1, 2, 3, 4), 4);
        ring.Write(Frames(5, 6, 7, 8), 4);

        var dest = new float[6];
        ring.ReadInterpolated(4, 1, dest, 3, out _, out var underrun);

        Assert.Equal(0, underrun);
        Assert.Equal(5f, dest[0]);
        Assert.Equal(6f, dest[2]);
        Assert.Equal(7f, dest[4]);
    }

    [Fact]
    public void OverflowDropsOldestFrames()
    {
        var ring = new StereoRing(4);
        ring.Write(Frames(1, 2, 3, 4, 5, 6), 6);

        Assert.Equal(4, ring.TotalWritten);

        var dest = new float[6];
        ring.ReadInterpolated(0, 1, dest, 3, out _, out _);

        Assert.Equal(3f, dest[0]);
        Assert.Equal(4f, dest[2]);
        Assert.Equal(5f, dest[4]);
    }

    [Fact]
    public void HalfStepInterpolatesLinearly()
    {
        var ring = new StereoRing(8);
        ring.Write(Frames(1, 2, 3, 4), 4);

        var dest = new float[6];
        ring.ReadInterpolated(0, 0.5, dest, 3, out var end, out var underrun);

        Assert.Equal(0, underrun);
        Assert.Equal(1f, dest[0]);
        Assert.Equal(1.5f, dest[2]);
        Assert.Equal(2f, dest[4]);
        Assert.Equal(1.5, end, 6);
    }

    [Fact]
    public void StepGreaterThanOneSkipsFrames()
    {
        var ring = new StereoRing(8);
        ring.Write(Frames(1, 2, 3, 4, 5), 5);

        var dest = new float[4];
        ring.ReadInterpolated(0, 2, dest, 2, out var end, out var underrun);

        Assert.Equal(0, underrun);
        Assert.Equal(1f, dest[0]);
        Assert.Equal(3f, dest[2]);
        Assert.Equal(4, end);
    }

    [Fact]
    public void ResetClearsBufferAndCounter()
    {
        var ring = new StereoRing(8);
        ring.Write(Frames(1, 2), 2);

        ring.Reset();

        Assert.Equal(0, ring.TotalWritten);
        var dest = new float[2];
        ring.ReadInterpolated(0, 1, dest, 1, out _, out var underrun);
        Assert.Equal(1, underrun);
        Assert.Equal(0f, dest[0]);
    }

    [Fact]
    public void LongWriteKeepsOnlyCapacityAndReportsCapacity()
    {
        var ring = new StereoRing(4);
        ring.Write(Frames(1, 2, 3, 4, 5, 6, 7), 7);

        Assert.Equal(4, ring.TotalWritten);
        var dest = new float[6];
        ring.ReadInterpolated(0, 1, dest, 3, out _, out _);
        Assert.Equal(4f, dest[0]);
        Assert.Equal(6f, dest[4]);
    }

    [Fact]
    public void ReadingPastWrittenCountsAllAsUnderrun()
    {
        var ring = new StereoRing(8);
        ring.Write(Frames(1, 2), 2);

        var dest = new float[6];
        ring.ReadInterpolated(10, 1, dest, 3, out var end, out var underrun);

        Assert.Equal(3, underrun);
        Assert.Equal(13, end);
        Assert.All(dest, sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public async Task ConcurrentSingleProducerSingleConsumerDoesNotThrow()
    {
        var ring = new StereoRing(256);

        var producer = Task.Run(() =>
        {
            for (var i = 0; i < 5000; i++)
            {
                ring.Write(Frames(i, i + 1), 2);
            }
        });

        var consumer = Task.Run(() =>
        {
            var dest = new float[128];
            double position = 0;
            for (var i = 0; i < 5000; i++)
            {
                ring.ReadInterpolated(position, 1, dest, 64, out position, out _);
            }
        });

        await Task.WhenAll(producer, consumer);

        Assert.True(ring.TotalWritten > 0);
    }

    [Fact]
    public void WriteWrapsAtCapacity()
    {
        var ring = new StereoRing(4);

        ring.Write(Frames(1, 2, 3), 3);
        ring.Write(Frames(4, 5, 6), 3);

        Assert.Equal(6, ring.TotalWritten);

        var dest = new float[8];
        ring.ReadInterpolated(2, 1, dest, 4, out _, out var underrun);

        Assert.Equal(0, underrun);
        Assert.Equal(3f, dest[0]);
        Assert.Equal(4f, dest[2]);
        Assert.Equal(6f, dest[6]);
    }
}
