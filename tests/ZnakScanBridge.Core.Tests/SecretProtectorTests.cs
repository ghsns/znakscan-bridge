using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class SecretProtectorTests
{
    [Fact]
    public void RoundTrip_RestoresOriginalValue()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var plain = "v2." + new string('a', 32) + "." + new string('B', 43);

        var stored = SecretProtector.Protect(plain);

        Assert.StartsWith(SecretProtector.Prefix, stored);
        Assert.DoesNotContain(plain, stored);
        Assert.True(SecretProtector.TryUnprotect(stored, out var restored, out var error), error);
        Assert.Equal(plain, restored);
    }

    [Fact]
    public void Protect_IsIdempotent_AndEmptyStaysEmpty()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var once = SecretProtector.Protect("secret");
        Assert.Equal(once, SecretProtector.Protect(once));
        Assert.Equal("", SecretProtector.Protect(""));
        Assert.Equal("", SecretProtector.Protect(null));
    }

    [Fact]
    public void PlainLegacyValue_PassesThrough()
    {
        Assert.True(SecretProtector.TryUnprotect("plain-token", out var plain, out _));
        Assert.Equal("plain-token", plain);
    }

    [Fact]
    public void ForeignOrBrokenValue_ReportsClearError()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var broken = SecretProtector.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes("not dpapi"));

        Assert.False(SecretProtector.TryUnprotect(broken, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void LocalMachineScope_RoundTrips()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var plain = "v2." + new string('c', 32) + "." + new string('D', 43);

        var stored = SecretProtector.Protect(plain, DpapiScope.LocalMachine);

        Assert.StartsWith(SecretProtector.Prefix, stored);
        Assert.True(SecretProtector.TryUnprotect(
            stored, out var restored, out var error, DpapiScope.LocalMachine), error);
        Assert.Equal(plain, restored);
    }

    [Fact]
    public void DpapiFlags_SelectTheScope()
    {
        var currentUser = SecretProtector.FlagsFor(DpapiScope.CurrentUser);
        var localMachine = SecretProtector.FlagsFor(DpapiScope.LocalMachine);

        Assert.Equal(0x1, currentUser & 0x1);              // no UI prompt
        Assert.Equal(0, currentUser & 0x4);                // user scope
        Assert.Equal(0x4, localMachine & 0x4);             // CRYPTPROTECT_LOCAL_MACHINE
    }
}

public sealed class ConfigSecretTests
{
    private static string ReadRaw(string path) => File.ReadAllText(path);

    [Fact]
    public void Secrets_AreEncryptedAtRest_AndReadBack()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var created = store.Load();

        store.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelaySessions.Add(new RelaySession
            {
                Sid = new string('a', 32),
                Token = "v2." + new string('a', 32) + "." + new string('B', 43),
                PublicKey = RelayCrypto.CreateKeyPair().PublicKey,
                PrivateKey = RelayCrypto.CreateKeyPair().PrivateKey,
            });
        });
        var expected = store.Current;

        var raw = ReadRaw(store.ConfigPath);
        Assert.DoesNotContain(created.ScanApiKey, raw);
        Assert.Contains(SecretProtector.Prefix, raw);
        Assert.DoesNotContain(expected.RelaySessions[0].PrivateKey, raw);
        Assert.DoesNotContain(expected.RelaySessions[0].Token, raw);

        var reloaded = new ConfigStore(store.ConfigPath, temp.Path);
        var config = reloaded.Load();

        Assert.Equal(expected.ScanApiKey, config.ScanApiKey);
        Assert.Equal(expected.RelayDeviceSecret, config.RelayDeviceSecret);
        var session = Assert.Single(config.RelaySessions);
        Assert.Equal(expected.RelaySessions[0].PrivateKey, session.PrivateKey);
        Assert.Equal(expected.RelaySessions[0].Token, session.Token);
        Assert.Empty(reloaded.Warnings);
    }

    [Fact]
    public void ServiceScope_IsLocalMachine_AndReadsBackWithTheSameScope()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var service = new ConfigStore(path, temp.Path, DpapiScope.LocalMachine);
        Assert.Equal(DpapiScope.LocalMachine, service.SecretScope);

        var created = service.Load();
        var raw = ReadRaw(path);
        Assert.DoesNotContain(created.ScanApiKey, raw);
        Assert.Contains(SecretProtector.Prefix, raw);

        var reloaded = new ConfigStore(path, temp.Path, DpapiScope.LocalMachine);
        var loaded = reloaded.Load();

        Assert.Equal(created.ScanApiKey, loaded.ScanApiKey);
        Assert.Empty(reloaded.Warnings);
    }

    [Fact]
    public void LegacyPlainConfig_IsReadAndEncryptedOnSave()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var cfg = AppConfig.CreateDefault(temp.Path);
        var key = TokenGenerator.Create();
        cfg.ScanApiKey = key;
        cfg.RelayDeviceSecret = RelayCrypto.CreateDeviceSecret();
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var loaded = store.Load();

        Assert.Equal(key, loaded.ScanApiKey);

        // Load() saves the normalized config, so the key must now be encrypted on disk.
        var raw = ReadRaw(path);
        Assert.DoesNotContain(key, raw);
        Assert.Contains(SecretProtector.Prefix, raw);
    }

    [Fact]
    public void ForeignScanKey_ProducesClearWarningAndNewKey()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var cfg = AppConfig.CreateDefault(temp.Path);
        // Valid DPAPI structure of another user cannot be simulated, but a value that
        // looks encrypted and fails to decrypt must not be silently accepted.
        cfg.ScanApiKey = SecretProtector.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes("foreign-machine"));
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var loaded = store.Load();

        Assert.NotEqual(cfg.ScanApiKey, loaded.ScanApiKey);
        Assert.True(TokenGenerator.IsWellFormed(loaded.ScanApiKey));
        Assert.Contains(store.Warnings, w => w.Contains("другого пользователя или компьютера", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SupportReportKey_IsEncryptedAtRest_AndReadsBack()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var store = new ConfigStore(path, temp.Path);
        store.Load();
        store.Update(c =>
        {
            c.SupportReportKey = "support-secret-value";
            c.SupportReportUrl = "https://relay.example/v1/support/reports";
        });

        var raw = ReadRaw(path);
        Assert.DoesNotContain("support-secret-value", raw, StringComparison.Ordinal);
        Assert.Contains(SecretProtector.Prefix, raw);

        var reloaded = new ConfigStore(path, temp.Path).Load();
        Assert.Equal("support-secret-value", reloaded.SupportReportKey);
        Assert.Equal("https://relay.example/v1/support/reports", reloaded.SupportReportUrl);
    }

    [Fact]
    public void ForeignRelaySessionKeys_ClearSessionWithWarning()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var pair = RelayCrypto.CreateKeyPair();
        var cfg = AppConfig.CreateDefault(temp.Path);
        cfg.RelaySessions.Add(new RelaySession
        {
            Sid = new string('a', 32),
            Token = SecretProtector.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes("x")),
            PublicKey = pair.PublicKey,
            PrivateKey = pair.PrivateKey,
        });
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var loaded = store.Load();

        Assert.Empty(loaded.RelaySessions);
        Assert.Contains(store.Warnings, w => w.Contains("relay-сессии зашифрованы", StringComparison.OrdinalIgnoreCase));
    }
}
