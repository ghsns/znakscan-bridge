using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class DiscoveryBeaconTests
{
    [Fact]
    public void Packet_HasNamePortAndVersion()
    {
        var json = DiscoveryBeacon.CreatePacket("WORK-PC", 8737, "1.2.4");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("WORK-PC", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal(8737, doc.RootElement.GetProperty("port").GetInt32());
        Assert.Equal("1.2.4", doc.RootElement.GetProperty("version").GetString());
        Assert.Equal(3, doc.RootElement.EnumerateObject().Count());
    }

    [Fact]
    public void Broadcasts_OnlyPrivateSubnets_AndLimitedBroadcast()
    {
        var targets = DiscoveryBeacon.ComputeBroadcasts(new[]
        {
            (IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0")),
            (IPAddress.Parse("10.20.30.40"), IPAddress.Parse("255.255.0.0")),
            (IPAddress.Parse("8.8.8.8"), IPAddress.Parse("255.255.255.0")),
            (IPAddress.Loopback, IPAddress.Parse("255.0.0.0")),
        });

        Assert.Contains(IPAddress.Broadcast, targets);
        Assert.Contains(IPAddress.Parse("192.168.1.255"), targets);
        Assert.Contains(IPAddress.Parse("10.20.255.255"), targets);
        Assert.DoesNotContain(IPAddress.Parse("8.8.8.255"), targets);
        Assert.DoesNotContain(IPAddress.Loopback, targets);
    }

    [Fact]
    public void PublicOnlyNetwork_DoesNotBroadcast()
    {
        var targets = DiscoveryBeacon.ComputeBroadcasts(new[]
        {
            (IPAddress.Parse("8.8.8.8"), IPAddress.Parse("255.255.255.0")),
        });
        Assert.Empty(targets);
    }

    [Fact]
    public void Send_DeliversDatagram()
    {
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        var packet = System.Text.Encoding.UTF8.GetBytes(
            DiscoveryBeacon.CreatePacket("WORK-PC", 8737, "1.2.4"));

        var sent = DiscoveryBeacon.Send(packet,
            new[] { new IPEndPoint(IPAddress.Loopback, port) });
        Assert.Equal(1, sent);

        listener.Client.ReceiveTimeout = 3000;
        var remote = new IPEndPoint(IPAddress.Any, 0);
        var received = listener.Receive(ref remote);
        Assert.Equal(packet, received);
    }
}
