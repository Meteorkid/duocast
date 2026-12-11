using System;
using DuoCast.Audio;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class TenBandEqualizerTests
{
    private static float[] Impulse(int frames = 128)
    {
        var buffer = new float[frames * 2];
        buffer[0] = 1f;
        buffer[1] = 1f;
        return buffer;
    }

    [Fact]
    public void HasTenBands()
    {
        Assert.Equal(10, TenBandEqualizer.BandCount);
    }

    [Fact]
    public void CenterFrequenciesAreIsoOctaves()
    {
        Assert.Equal(31, TenBandEqualizer.FrequencyOf(0));
        Assert.Equal(1000, TenBandEqualizer.FrequencyOf(5));
        Assert.Equal(16000, TenBandEqualizer.FrequencyOf(9));
    }

    [Fact]
    public void GainIsClampedToDocumentedRange()
    {
        var eq = new TenBandEqualizer();

        eq.SetGain(0, -100);
        eq.SetGain(1, 100);

        Assert.Equal(TenBandEqualizer.MinGainDb, eq.GetGain(0), 3);
        Assert.Equal(TenBandEqualizer.MaxGainDb, eq.GetGain(1), 3);
    }

    [Fact]
    public void InvalidBandIndexIsIgnored()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(-1, 12);
        eq.SetGain(TenBandEqualizer.BandCount, 12);

        Assert.Equal(0f, eq.GetGain(-1));
        Assert.Equal(0f, eq.GetGain(TenBandEqualizer.BandCount));
    }

    [Fact]
    public void SetGainsCopiesProvidedValues()
    {
        var eq = new TenBandEqualizer();
        eq.SetGains(new[] { 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f });

        Assert.Equal(1f, eq.GetGain(0));
        Assert.Equal(10f, eq.GetGain(9));
    }

    [Fact]
    public void SetGainsPartialArrayLeavesRemainingBandsFlat()
    {
        var eq = new TenBandEqualizer();
        eq.SetGains(new[] { 1f, 2f, 3f });

        Assert.Equal(1f, eq.GetGain(0));
        Assert.Equal(3f, eq.GetGain(2));
        Assert.Equal(0f, eq.GetGain(3));
    }

    [Fact]
    public void GetGainsReturnsIndependentCopy()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(0, 6);

        var copy = eq.GetGains();
        copy[0] = -12;

        Assert.Equal(6f, eq.GetGain(0));
    }

    [Fact]
    public void PrepareUsesActualSampleRate()
    {
        var eq = new TenBandEqualizer();
        eq.Prepare(44100);

        Assert.Equal(44100, eq.SampleRate);
    }

    [Fact]
    public void FlatByDefault()
    {
        var eq = new TenBandEqualizer();

        Assert.True(eq.IsFlat());
    }

    [Fact]
    public void ResetReturnsToFlat()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(3, 12);

        eq.Reset();

        Assert.True(eq.IsFlat());
    }

    [Fact]
    public void BypassLeavesBufferUnchanged()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(0, 12);
        eq.Prepare(48000);
        eq.Enabled = false;

        var buffer = Impulse();
        var before = (float[])buffer.Clone();
        eq.Process(buffer, 128);

        Assert.True(before.SequenceEqual(buffer));
    }

    [Fact]
    public void EnabledEqualizerChangesSignal()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(0, 12);
        eq.Prepare(48000);

        var buffer = Impulse();
        var before = (float[])buffer.Clone();
        eq.Process(buffer, 128);

        Assert.False(before.SequenceEqual(buffer));
        Assert.All(buffer, sample => Assert.False(float.IsNaN(sample)));
    }

    [Fact]
    public void ExtremeGainDoesNotProduceNaN()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(0, 12);
        eq.SetGain(9, 12);
        eq.Prepare(44100);

        var buffer = Impulse();
        eq.Process(buffer, 128);

        Assert.All(buffer, sample => Assert.False(float.IsNaN(sample)));
        Assert.All(buffer, sample => Assert.False(float.IsInfinity(sample)));
    }

    [Fact]
    public void NyquistBandBecomesIdentityAtLowSampleRate()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(9, 12);
        eq.Prepare(32000);

        var buffer = Impulse();
        var before = (float[])buffer.Clone();
        eq.Process(buffer, 128);

        // 16 kHz 在 32 kHz 采样率下越过 0.45 * rate，该段退化为恒等。
        Assert.True(before.SequenceEqual(buffer));
    }

    [Fact]
    public void ProcessZeroFramesDoesNothing()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(0, 12);
        eq.Prepare(48000);

        var buffer = new float[2];
        eq.Process(buffer, 0);

        Assert.Equal(0f, buffer[0]);
        Assert.Equal(0f, buffer[1]);
    }

    [Fact]
    public void SetGainsNullDoesNothing()
    {
        var eq = new TenBandEqualizer();
        eq.SetGain(0, 6);

        eq.SetGains(null!);

        Assert.Equal(6f, eq.GetGain(0));
    }

    [Fact]
    public void IsFlatReflectsGains()
    {
        var eq = new TenBandEqualizer();
        Assert.True(eq.IsFlat());

        eq.SetGain(9, 6);

        Assert.False(eq.IsFlat());
    }

    [Fact]
    public void EnabledPropertyRoundTrips()
    {
        var eq = new TenBandEqualizer();

        Assert.True(eq.Enabled);
        eq.Enabled = false;
        Assert.False(eq.Enabled);
    }
}
