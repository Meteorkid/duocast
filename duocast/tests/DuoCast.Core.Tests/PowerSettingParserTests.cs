using System;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class PowerSettingParserTests
{
    private static byte[] BuildPayload(Guid guid, uint dataLength, int state, int totalBytes = 24)
    {
        var buf = new byte[totalBytes];
        guid.ToByteArray().AsSpan(0, Math.Min(16, totalBytes)).CopyTo(buf);
        if (totalBytes >= 20)
        {
            BitConverter.GetBytes(dataLength).CopyTo(buf, 16);
        }

        if (totalBytes >= 24)
        {
            BitConverter.GetBytes(state).CopyTo(buf, 20);
        }

        return buf;
    }

    [Fact]
    public void ConsoleDisplayStateGuidMatchesWin32()
    {
        Assert.Equal(new Guid("6fe69556-704a-47a0-8f24-c28d936fda47"), PowerSettingParser.ConsoleDisplayState);
    }

    [Fact]
    public void DisplayOffIsTreatedAsSleep()
    {
        var payload = BuildPayload(PowerSettingParser.ConsoleDisplayState, 4, 0);

        Assert.True(PowerSettingParser.IsDisplaySleep(payload));
    }

    [Theory]
    [InlineData(1)] // 点亮
    [InlineData(2)] // 变暗（屏保 / 调光）
    public void DisplayOnOrDimmedIsNotSleep(int state)
    {
        var payload = BuildPayload(PowerSettingParser.ConsoleDisplayState, 4, state);

        Assert.False(PowerSettingParser.IsDisplaySleep(payload));
    }

    [Fact]
    public void OtherPowerSettingGuidIsIgnored()
    {
        var payload = BuildPayload(new Guid("3c0f4548-c03f-4c4d-b9f2-237e8aed11c4"), 4, 0);

        Assert.False(PowerSettingParser.IsDisplaySleep(payload));
    }

    [Fact]
    public void DataLengthShorterThanStateIsIgnored()
    {
        var payload = BuildPayload(PowerSettingParser.ConsoleDisplayState, 2, 0);

        Assert.False(PowerSettingParser.IsDisplaySleep(payload));
    }

    [Fact]
    public void TruncatedPayloadIsIgnored()
    {
        var headerOnly = BuildPayload(PowerSettingParser.ConsoleDisplayState, 4, 0, totalBytes: 20);

        Assert.False(PowerSettingParser.IsDisplaySleep(headerOnly));
        Assert.False(PowerSettingParser.IsDisplaySleep(ReadOnlySpan<byte>.Empty));
        Assert.False(PowerSettingParser.IsDisplaySleep(new byte[] { 1, 2, 3 }));
    }
}