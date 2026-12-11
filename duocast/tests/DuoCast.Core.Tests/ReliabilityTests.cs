using System;
using DuoCast.Audio;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class ReliabilityTests
{
    [Fact]
    public void ClockControllerZeroErrorStaysZero()
    {
        var controller = new ClockController();

        var correction = controller.Update(0, 1);

        Assert.Equal(0, correction);
        Assert.Equal(0, controller.CorrectionPpm);
    }

    [Fact]
    public void ClockControllerPositiveErrorSpeedsUpReader()
    {
        var controller = new ClockController();

        var correction = controller.Update(50, 0.1);

        Assert.True(correction > 0);
        Assert.Equal(0.002, correction, 3);
    }

    [Fact]
    public void ClockControllerNegativeErrorSlowsReader()
    {
        var controller = new ClockController();

        var correction = controller.Update(-50, 0.1);

        Assert.True(correction < 0);
        Assert.Equal(-0.002, correction, 3);
    }

    [Fact]
    public void ClockControllerIntegralAccumulatesButStaysBounded()
    {
        var controller = new ClockController();

        for (var i = 0; i < 1000; i++)
        {
            controller.Update(5, 1);
        }

        Assert.True(controller.Correction > 0.0001);
        Assert.True(controller.Correction <= ClockController.MaxCorrection);
    }

    [Fact]
    public void ClockControllerResetClearsIntegral()
    {
        var controller = new ClockController();
        controller.Update(50, 1);

        controller.Reset();

        Assert.Equal(0, controller.Correction);
        Assert.Equal(0, controller.Update(0, 1));
    }

    [Fact]
    public void ClockControllerRejectsNaN()
    {
        var controller = new ClockController();
        controller.Update(10, 1);

        var correction = controller.Update(double.NaN, 1);

        Assert.Equal(0, correction);
    }

    [Fact]
    public void ReconnectPolicyBacksOffAndStopsAtMax()
    {
        var policy = new ReconnectPolicy(5);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.DelayFor(0));
        Assert.Equal(TimeSpan.FromSeconds(2), policy.DelayFor(1));
        Assert.Equal(TimeSpan.FromSeconds(5), policy.DelayFor(2));
        Assert.Equal(TimeSpan.FromSeconds(10), policy.DelayFor(3));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.DelayFor(4));
        Assert.True(policy.CanRetry(0));
        Assert.True(policy.CanRetry(4));
        Assert.False(policy.CanRetry(5));
    }

    [Fact]
    public void ReconnectPolicyClampsMaxAttempts()
    {
        Assert.Equal(1, new ReconnectPolicy(0).MaxAttempts);
    }

    [Fact]
    public void ReconnectPolicyDefaultsToFiveAttempts()
    {
        Assert.Equal(5, new ReconnectPolicy().MaxAttempts);
    }

    [Fact]
    public void ReconnectPolicyNegativeAttemptUsesFirstDelayAndCanRetry()
    {
        var policy = new ReconnectPolicy(3);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.DelayFor(-5));
        Assert.True(policy.CanRetry(-1));
    }

    [Fact]
    public void ClockControllerElapsedTimeIsClampedToOneSecond()
    {
        var shortStep = new ClockController();
        var longStep = new ClockController();

        var a = shortStep.Update(10, 1);
        var b = longStep.Update(10, 1000);

        Assert.Equal(a, b, 12);
    }

    [Fact]
    public void ClockControllerInfinityResetsState()
    {
        var controller = new ClockController();
        controller.Update(50, 1);

        var correction = controller.Update(double.PositiveInfinity, 1);

        Assert.Equal(0, correction);
        Assert.Equal(0, controller.Correction);
    }
}
