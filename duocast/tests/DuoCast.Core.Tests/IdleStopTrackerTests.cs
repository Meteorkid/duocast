using System;
using DuoCast.Audio;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class IdleStopTrackerTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void DisabledNeverStopsAndClearsTimer()
    {
        var tracker = new IdleStopTracker();

        Assert.False(tracker.ShouldStop(0f, T0, 0));
        Assert.False(tracker.ShouldStop(0f, T0.AddHours(2), 0));
        Assert.Null(tracker.SilentSinceUtc);
    }

    [Fact]
    public void StopsOnlyAfterFullWindow()
    {
        var tracker = new IdleStopTracker();

        Assert.False(tracker.ShouldStop(0f, T0, 5));
        Assert.False(tracker.ShouldStop(0f, T0.AddMinutes(4).AddSeconds(59), 5));
        Assert.True(tracker.ShouldStop(0f, T0.AddMinutes(5), 5));
    }

    [Fact]
    public void LoudSampleResetsTheWindow()
    {
        var tracker = new IdleStopTracker();

        Assert.False(tracker.ShouldStop(0f, T0, 5));
        Assert.False(tracker.ShouldStop(0.2f, T0.AddMinutes(4), 5));
        Assert.False(tracker.ShouldStop(0f, T0.AddMinutes(4), 5));
        Assert.False(tracker.ShouldStop(0f, T0.AddMinutes(8).AddSeconds(59), 5));
        Assert.True(tracker.ShouldStop(0f, T0.AddMinutes(9), 5));
    }

    [Fact]
    public void SampleAtThresholdCountsAsSilence()
    {
        var tracker = new IdleStopTracker();

        Assert.False(tracker.ShouldStop(IdleStopTracker.DefaultSilenceThreshold, T0, 5));
        Assert.True(tracker.ShouldStop(IdleStopTracker.DefaultSilenceThreshold, T0.AddMinutes(5), 5));
    }

    [Fact]
    public void LowNoiseDoesNotResetTheWindow()
    {
        var tracker = new IdleStopTracker();

        Assert.False(tracker.ShouldStop(0f, T0, 5));
        Assert.False(tracker.ShouldStop(0.0004f, T0.AddMinutes(4), 5));
        Assert.True(tracker.ShouldStop(0.0004f, T0.AddMinutes(5), 5));
    }

    [Fact]
    public void StoppingResetsTimerForANewWindow()
    {
        var tracker = new IdleStopTracker();

        Assert.False(tracker.ShouldStop(0f, T0, 5));
        Assert.True(tracker.ShouldStop(0f, T0.AddMinutes(5), 5));
        Assert.Null(tracker.SilentSinceUtc);

        Assert.False(tracker.ShouldStop(0f, T0.AddMinutes(5), 5));
        Assert.False(tracker.ShouldStop(0f, T0.AddMinutes(9).AddSeconds(59), 5));
        Assert.True(tracker.ShouldStop(0f, T0.AddMinutes(10), 5));
    }

    [Fact]
    public void ClockGoingBackwardsRestartsTheWindow()
    {
        var tracker = new IdleStopTracker();

        Assert.False(tracker.ShouldStop(0f, T0, 5));
        Assert.False(tracker.ShouldStop(0f, T0.AddMinutes(-1), 5));
        Assert.Equal(T0.AddMinutes(-1), tracker.SilentSinceUtc);

        Assert.False(tracker.ShouldStop(0f, T0.AddMinutes(3), 5));
        Assert.True(tracker.ShouldStop(0f, T0.AddMinutes(4), 5));
    }

    [Fact]
    public void ResetClearsRunningWindow()
    {
        var tracker = new IdleStopTracker();

        Assert.False(tracker.ShouldStop(0f, T0, 5));
        tracker.Reset();

        Assert.Null(tracker.SilentSinceUtc);
        Assert.False(tracker.ShouldStop(0f, T0.AddMinutes(6), 5));
    }
}
