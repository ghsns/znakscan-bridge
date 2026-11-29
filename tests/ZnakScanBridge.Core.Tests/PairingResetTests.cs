using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class PairingResetTests
{
    [Fact]
    public void ResetPairing_IssuesNewTokenAndClearsDevicesAndRelaySession()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        store.Load();

        var oldToken = store.Current.Token;
        store.AddPair("Pixel 7", "192.168.1.10", "test-agent", "android");

        var keys = RelayCrypto.CreateKeyPair();
        var now = DateTimeOffset.UtcNow;
        store.Update(c => c.RelaySession = new RelaySession
        {
            Sid = new string('a', 32),
            Token = "v2.test",
            ShortCode = "ABCDEFGH",
            Fingerprint = RelayCrypto.Fingerprint(keys.PublicKey),
            Sas = "1234",
            PublicKey = keys.PublicKey,
            PrivateKey = keys.PrivateKey,
            CreatedAt = now,
            ExpiresAt = now.AddDays(30),
        });

        Assert.Single(store.Current.PairedDevices);
        Assert.NotNull(store.Current.RelaySession);

        var newToken = store.ResetPairing();

        Assert.NotEqual(oldToken, newToken);
        Assert.Equal(newToken, store.Current.Token);
        Assert.True(TokenGenerator.IsWellFormed(newToken));
        Assert.False(TokenGenerator.FixedTimeEquals(oldToken, store.Current.Token));
        Assert.Empty(store.Current.PairedDevices);
        Assert.Null(store.Current.RelaySession);
    }

    [Fact]
    public void NewSettings_HaveSafeDefaultsAndClamp()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        store.Load();

        Assert.True(store.Current.MinimizeToTrayOnClose);
        Assert.Equal(30, store.Current.ProcessedRetentionDays);

        store.Update(c => c.ProcessedRetentionDays = 5000);
        Assert.Equal(3650, store.Current.ProcessedRetentionDays);

        store.Update(c => c.ProcessedRetentionDays = 0);
        Assert.Equal(0, store.Current.ProcessedRetentionDays);
    }
}
