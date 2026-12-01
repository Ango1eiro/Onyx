using Onyx.Core.Rdp;

namespace Onyx.Tests;

public class RdpTargetTests
{
    [Theory]
    [InlineData("ts.example", 3389, "ts.example")]
    [InlineData("ts.example", 13389, "ts.example:13389")]
    [InlineData("192.0.2.10", 3390, "192.0.2.10:3390")]
    [InlineData("2001:db8::1", 3389, "[2001:db8::1]")]
    [InlineData("[2001:db8::1]", 4000, "[2001:db8::1]:4000")]
    [InlineData("SERVER01", 3389, "SERVER01")]
    public void AcceptsValidHosts(string host, int port, string expected)
    {
        Assert.True(RdpTarget.TryCreate(host, port, out var t, out _));
        Assert.Equal(expected, t!.MstscAddress);
    }

    [Theory]
    [InlineData("")]
    [InlineData("host /admin")]
    [InlineData("-host")]
    [InlineData("host\" /x")]
    [InlineData("host;calc")]
    [InlineData("a..b")]
    public void RejectsInvalidHosts(string host)
    {
        Assert.False(RdpTarget.TryCreate(host, 3389, out _, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void RejectsInvalidPorts(int port) =>
        Assert.False(RdpTarget.TryCreate("ts.example", port, out _, out _));

    [Theory]
    [InlineData("DOM", "user", @"DOM\user")]
    [InlineData("", "user", "user")]
    [InlineData("DOM", @"OTHER\user", @"OTHER\user")]
    [InlineData("DOM", "user@corp.example", "user@corp.example")]
    public void BuildsUserName(string domain, string user, string expected) =>
        Assert.Equal(expected, RdpConnector.BuildUserName(domain, user));

    [Fact]
    public void CredentialTargetUsesHostOnly()
    {
        RdpTarget.TryCreate("ts.example", 13389, out var t, out _);
        Assert.Equal("TERMSRV/ts.example", t!.CredentialTarget);
    }
}
