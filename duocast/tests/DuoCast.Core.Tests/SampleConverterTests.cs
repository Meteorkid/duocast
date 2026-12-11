using System;
using DuoCast.Audio;
using NAudio.Wave;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class SampleConverterTests
{
    [Fact]
    public void ConvertsIeeeFloatStereo()
    {
        var bytes = new byte[8];
        BitConverter.GetBytes(0.5f).CopyTo(bytes, 0);
        BitConverter.GetBytes(-0.25f).CopyTo(bytes, 4);

        var dest = new float[2];
        var frames = SampleConverter.ToStereoFloat(bytes, bytes.Length,
            WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), dest);

        Assert.Equal(1, frames);
        Assert.Equal(0.5f, dest[0]);
        Assert.Equal(-0.25f, dest[1]);
    }

    [Fact]
    public void ConvertsPcm16Stereo()
    {
        var bytes = new byte[4];
        BitConverter.GetBytes((short)32767).CopyTo(bytes, 0);
        BitConverter.GetBytes((short)-32768).CopyTo(bytes, 2);

        var dest = new float[2];
        var frames = SampleConverter.ToStereoFloat(bytes, bytes.Length,
            new WaveFormat(48000, 16, 2), dest);

        Assert.Equal(1, frames);
        Assert.Equal(32767f / 32768f, dest[0], 5);
        Assert.Equal(-1f, dest[1]);
    }

    [Fact]
    public void ConvertsPcm24Negative()
    {
        // 0x800000 是 PCM24 的最小值 -8388608，归一化后为 -1.0（小端 00 00 80）。
        var bytes = new byte[] { 0x00, 0x00, 0x80 };
        var dest = new float[2];

        var frames = SampleConverter.ToStereoFloat(bytes, bytes.Length,
            new WaveFormat(48000, 24, 1), dest);

        Assert.Equal(1, frames);
        Assert.Equal(-1f, dest[0], 5);
        Assert.Equal(dest[0], dest[1]);
    }

    [Fact]
    public void MonoIsDuplicatedToBothSides()
    {
        var bytes = new byte[] { 0xFF };
        var dest = new float[2];

        var frames = SampleConverter.ToStereoFloat(bytes, bytes.Length,
            new WaveFormat(48000, 8, 1), dest);

        Assert.Equal(1, frames);
        Assert.Equal(127f / 128f, dest[0], 5);
        Assert.Equal(dest[0], dest[1]);
    }

    [Fact]
    public void ZeroBytesReturnsZeroFrames()
    {
        var dest = new float[4];
        var frames = SampleConverter.ToStereoFloat(Array.Empty<byte>(), 0,
            new WaveFormat(48000, 16, 2), dest);

        Assert.Equal(0, frames);
    }

    [Fact]
    public void TooSmallDestinationThrows()
    {
        var bytes = new byte[8];

        Assert.Throws<ArgumentException>(() => SampleConverter.ToStereoFloat(
            bytes, bytes.Length, new WaveFormat(48000, 16, 2), new float[2]));
    }

    [Fact]
    public void UnknownSampleWidthProducesSilence()
    {
        // 40 bit / 2 声道 = 每样本 5 字节，走 default 分支。
        var format = new WaveFormat(48000, 40, 2);
        var bytes = new byte[format.BlockAlign];
        var dest = new float[2];

        var frames = SampleConverter.ToStereoFloat(bytes, bytes.Length, format, dest);

        Assert.Equal(1, frames);
        Assert.Equal(0f, dest[0]);
        Assert.Equal(0f, dest[1]);
    }
}
