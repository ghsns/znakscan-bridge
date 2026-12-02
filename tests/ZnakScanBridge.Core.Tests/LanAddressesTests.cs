using System.Net;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class LanAddressesTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.8.9.10")]
    [InlineData("10.0.0.5")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.200")]
    [InlineData("169.254.10.20")]
    [InlineData("100.90.87.60")]
    public void IsAllowedRemote_AllowsPrivate(string value)
    {
        Assert.True(LanAddresses.IsAllowedRemote(IPAddress.Parse(value)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("172.15.255.255")]
    [InlineData("192.169.1.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    public void IsAllowedRemote_RejectsPublic(string value)
    {
        Assert.False(LanAddresses.IsAllowedRemote(IPAddress.Parse(value)));
    }

    [Theory]
    [InlineData("::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("2001:4860:4860::8888", false)]
    [InlineData("::ffff:192.168.1.10", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void IsAllowedRemote_IPv6(string value, bool expected)
    {
        Assert.Equal(expected, LanAddresses.IsAllowedRemote(IPAddress.Parse(value)));
    }

    [Fact]
    public void Cgnat_CanBeDisabled()
    {
        var ip = IPAddress.Parse("100.90.87.60");
        Assert.True(LanAddresses.IsAllowedRemote(ip, allowCgnat: true));
        Assert.False(LanAddresses.IsAllowedRemote(ip, allowCgnat: false));
    }

    [Fact]
    public void BuildPairUrl_EncodesTokenAndPort()
    {
        var url = LanAddresses.BuildPairUrl("192.168.1.5", 8737, "abc-def_123");
        Assert.Equal("http://192.168.1.5:8737/pair?token=abc-def_123", url);
    }

    [Fact]
    public void BuildTicketUrl_UsesTheOneTimeQueryKey()
    {
        var url = LanAddresses.BuildTicketUrl("192.168.1.5", 8737, "pt1_abc-def_123");
        Assert.Equal("http://192.168.1.5:8737/pair?c=pt1_abc-def_123", url);
        Assert.DoesNotContain("token=", url);
    }

    [Fact]
    public void PrimaryHost_IsNeverEmpty()
    {
        var host = LanAddresses.PrimaryHost();
        Assert.False(string.IsNullOrWhiteSpace(host));
        Assert.True(IPAddress.TryParse(host, out _));
    }

    [Fact]
    public void GetLanAddresses_ReturnsUniquePrivateV4()
    {
        var addresses = LanAddresses.GetLanAddresses();
        Assert.Equal(addresses.Count, addresses.Select(a => a.Address).Distinct().Count());
        foreach (var address in addresses)
        {
            var ip = IPAddress.Parse(address.Address);
            Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, ip.AddressFamily);
            Assert.False(IPAddress.IsLoopback(ip));
        }
    }
}
