using System;
using System.Collections.Generic;
using DuoCast;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class DeviceEqResolverTests
{
    private static float[] Bands(float value)
    {
        var bands = new float[10];
        Array.Fill(bands, value);
        return bands;
    }

    [Fact]
    public void ProfileWinsOverTemporaryCurve()
    {
        var memory = new DeviceSettings { Eq = Bands(1f), EqProfile = "Headphones" };
        var profiles = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Headphones"] = Bands(3f)
        };

        var resolved = DeviceEqResolver.Resolve(memory, profiles);

        Assert.All(resolved, value => Assert.Equal(3f, value));
    }

    [Fact]
    public void MissingProfileFallsBackToTemporaryCurve()
    {
        var memory = new DeviceSettings { Eq = Bands(2f), EqProfile = "Deleted" };
        var profiles = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);

        var resolved = DeviceEqResolver.Resolve(memory, profiles);

        Assert.All(resolved, value => Assert.Equal(2f, value));
    }

    [Fact]
    public void NullOrWhitespaceProfileFallsBack()
    {
        var memory = new DeviceSettings { Eq = Bands(4f), EqProfile = "   " };

        var resolved = DeviceEqResolver.Resolve(memory, null);

        Assert.All(resolved, value => Assert.Equal(4f, value));
    }

    [Fact]
    public void ProfileLookupIsCaseInsensitiveWhenDictionaryIs()
    {
        var memory = new DeviceSettings { EqProfile = "headphones" };
        var profiles = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Headphones"] = Bands(5f)
        };

        var resolved = DeviceEqResolver.Resolve(memory, profiles);

        Assert.All(resolved, value => Assert.Equal(5f, value));
    }

    [Fact]
    public void ShortTemporaryCurveIsPaddedToTenBands()
    {
        var memory = new DeviceSettings { Eq = new[] { 6f, -6f } };

        var resolved = DeviceEqResolver.Resolve(memory, null);

        Assert.Equal(10, resolved.Length);
        Assert.Equal(6f, resolved[0]);
        Assert.Equal(-6f, resolved[1]);
        Assert.Equal(0f, resolved[9]);
    }

    [Fact]
    public void ArchivedCurveIsClampedAndNaNSafe()
    {
        var memory = new DeviceSettings { EqProfile = "Loud" };
        var archived = new[] { 99f, -99f, float.NaN };
        var profiles = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Loud"] = archived
        };

        var resolved = DeviceEqResolver.Resolve(memory, profiles);

        Assert.Equal(10, resolved.Length);
        Assert.Equal(12f, resolved[0]);
        Assert.Equal(-12f, resolved[1]);
        Assert.Equal(0f, resolved[2]);
    }

    [Fact]
    public void ResolvedCurveIsACopy()
    {
        var memory = new DeviceSettings { Eq = Bands(1f) };

        var resolved = DeviceEqResolver.Resolve(memory, null);
        resolved[0] = 9f;

        Assert.Equal(1f, memory.Eq[0]);
    }

    [Fact]
    public void NullMemoryIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => DeviceEqResolver.Resolve(null!, null));
    }
}
