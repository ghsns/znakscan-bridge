using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// <c>/scan/info</c> → <c>relay.configured</c>: true for the legacy v1 key, for the
/// v2 device secret and for a stored v2 session; false when nothing is set or the
/// URL is not a valid HTTP(S) address. Only the flag is exposed, never secrets.
/// </summary>
public sealed class RelayConfiguredTests
{
    private static AppConfig Config() => new()
    {
        RelayUrl = "https://relay.znakscan.vip",
        RelayBridgeKey = "",
        RelayDeviceSecret = "",
        RelaySessions = new List<RelaySession>(),
    };

    [Fact]
    public void LegacyBridgeKey_IsConfigured()
    {
        var cfg = Config();
        cfg.RelayBridgeKey = "v1-shared-key";

        Assert.True(BridgeServer.IsRelayConfigured(cfg));
    }

    [Fact]
    public void V2DeviceSecret_IsConfigured()
    {
        var cfg = Config();
        cfg.RelayDeviceSecret = RelayCrypto.CreateDeviceSecret();

        Assert.True(BridgeServer.IsRelayConfigured(cfg));
    }

    [Fact]
    public void V2SessionWithKeys_IsConfigured()
    {
        var pair = RelayCrypto.CreateKeyPair();
        var cfg = Config();
        cfg.RelaySessions.Add(new RelaySession
        {
            Sid = new string('a', 32),
            Token = "v2." + new string('a', 32) + ".secret",
            PublicKey = pair.PublicKey,
            PrivateKey = pair.PrivateKey,
        });

        Assert.True(BridgeServer.IsRelayConfigured(cfg));
    }

    [Fact]
    public void EmptySessionWithoutKeys_IsNotConfigured()
    {
        var cfg = Config();
        cfg.RelaySessions.Add(new RelaySession { Sid = new string('b', 32), ShortCode = "ABCD1234" });

        Assert.False(BridgeServer.IsRelayConfigured(cfg));
    }

    [Fact]
    public void NothingSet_IsNotConfigured()
    {
        Assert.False(BridgeServer.IsRelayConfigured(Config()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relay.znakscan.vip")]
    [InlineData("ftp://relay.znakscan.vip")]
    [InlineData("https://")]
    public void InvalidUrl_IsNotConfigured(string url)
    {
        var cfg = Config();
        cfg.RelayUrl = url;
        cfg.RelayBridgeKey = "v1-shared-key";
        cfg.RelayDeviceSecret = RelayCrypto.CreateDeviceSecret();

        Assert.False(BridgeServer.IsRelayConfigured(cfg));
    }

    [Fact]
    public void PlainHttpUrl_IsStillConfigured()
    {
        var cfg = Config();
        cfg.RelayUrl = "http://127.0.0.1:8787";
        cfg.RelayDeviceSecret = RelayCrypto.CreateDeviceSecret();

        Assert.True(BridgeServer.IsRelayConfigured(cfg));
    }
}
