using System;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class StartupCommandLineTests
{
    [Fact]
    public void BuildQuotesPathAndAddsAutostartArgument()
    {
        var command = StartupCommandLine.Build(@"C:\Program Files\DuoCast\DuoCast.exe");

        Assert.Equal(
            "\"C:\\Program Files\\DuoCast\\DuoCast.exe\" --autostart",
            command);
    }

    [Fact]
    public void BuildTrimsOuterWhitespace()
    {
        var command = StartupCommandLine.Build("  C:\\Apps\\DuoCast.exe \t");

        Assert.Equal("\"C:\\Apps\\DuoCast.exe\" --autostart", command);
    }

    [Fact]
    public void BuildRejectsEmptyPath()
    {
        Assert.Throws<ArgumentException>(() => StartupCommandLine.Build("  "));
    }

    [Fact]
    public void BuildRejectsQuotedPath()
    {
        Assert.Throws<ArgumentException>(() => StartupCommandLine.Build("C:\\bad\"path\\DuoCast.exe"));
    }
}
