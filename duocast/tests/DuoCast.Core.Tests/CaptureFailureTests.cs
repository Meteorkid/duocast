using System;
using System.Runtime.InteropServices;
using DuoCast;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class CaptureFailureTests
{
    [Fact]
    public void UnauthorizedAccessIsAccessDenied()
    {
        Assert.True(CaptureFailure.IsAccessDenied(new UnauthorizedAccessException("拒绝访问。")));
    }

    [Fact]
    public void ComExceptionWithAccessDeniedHResultIsDetected()
    {
        var error = new COMException("拒绝访问。 (0x80070005 (E_ACCESSDENIED))", CaptureFailure.AccessDeniedHResult);

        Assert.True(CaptureFailure.IsAccessDenied(error));
    }

    [Fact]
    public void WrappedAccessDeniedIsDetected()
    {
        var inner = new COMException("拒绝访问。", CaptureFailure.AccessDeniedHResult);
        var outer = new InvalidOperationException("启动失败", inner);

        Assert.True(CaptureFailure.IsAccessDenied(outer));
    }

    [Fact]
    public void OtherHResultIsNotAccessDenied()
    {
        var error = new COMException("设备不可用", unchecked((int)0x88890004));

        Assert.False(CaptureFailure.IsAccessDenied(error));
    }

    [Fact]
    public void NullIsNotAccessDenied()
    {
        Assert.False(CaptureFailure.IsAccessDenied(null));
    }

    [Fact]
    public void DescribeGivesActionableHintForPermissionFailures()
    {
        var text = CaptureFailure.Describe(new COMException("拒绝访问。", CaptureFailure.AccessDeniedHResult));

        Assert.Contains("麦克风", text);
        Assert.Contains("隐私", text);
    }

    [Fact]
    public void DescribeKeepsOriginalMessageForOtherFailures()
    {
        var text = CaptureFailure.Describe(new COMException("设备已被拔出", unchecked((int)0x88890004)));

        Assert.Equal("设备已被拔出", text);
    }

    [Fact]
    public void DescribeRejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => CaptureFailure.Describe(null!));
    }
}

