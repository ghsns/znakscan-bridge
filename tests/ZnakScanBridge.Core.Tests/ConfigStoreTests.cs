using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class ConfigStoreTests
{
    [Fact]
    public void Load_CreatesDefaultsAndScanKey()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = store.Load();

        Assert.True(store.CreatedNew);
        Assert.True(TokenGenerator.IsWellFormed(cfg.ScanApiKey));
        Assert.Empty(cfg.PairedDevices);
        // Created lazily by RelayService when internet mode starts, not on every load.
        Assert.Equal("", cfg.RelayDeviceSecret);
        Assert.Equal(8737, cfg.Port);
        Assert.True(Directory.Exists(cfg.InDir));
        Assert.True(Directory.Exists(cfg.OutDir));
        Assert.True(Directory.Exists(cfg.ProcessedDir));
        Assert.Equal(Path.Combine(temp.Path, "In"), cfg.InDir);
        Assert.Equal(Path.Combine(temp.Path, "Out"), cfg.OutDir);
        Assert.Equal(Path.Combine(temp.Path, "Processed"), cfg.ProcessedDir);
        // Load itself is read-only; the app persists explicitly.
        Assert.False(File.Exists(store.ConfigPath));
        Assert.True(store.Save());
        Assert.True(File.Exists(store.ConfigPath));
    }

    [Fact]
    public void NewConfig_RelayIsOffForTheTrayByDefault()
    {
        using var temp = new TempDir();
        var cfg = new ConfigStore(temp.Combine("config.json"), temp.Path).Load();

        Assert.False(cfg.RelayEnabled);
    }

    [Fact]
    public void NewServiceConfig_RelayIsOnByDefault()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(
            temp.Combine("config.json"), temp.Path, DpapiScope.LocalMachine,
            defaultRelayEnabled: true);
        var cfg = store.Load();

        Assert.True(store.CreatedNew);
        Assert.True(cfg.RelayEnabled);
    }

    [Fact]
    public void ExistingConfig_IsNotForcedToRelayOn()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var first = new ConfigStore(path, temp.Path);
        first.Load();
        first.Save();
        Assert.False(first.Current.RelayEnabled);

        // A service start must not rewrite an existing tray config.
        var second = new ConfigStore(
            path, temp.Path, DpapiScope.LocalMachine, defaultRelayEnabled: true);
        var cfg = second.Load();

        Assert.False(second.CreatedNew);
        Assert.False(cfg.RelayEnabled);
    }

    [Fact]
    public void SaveAndReload_KeepsPortAndFolders()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        store.Load();

        store.Update(c =>
        {
            c.Port = 9911;
            c.InDir = temp.Combine("CustomIn");
            c.OutDir = temp.Combine("CustomOut");
            c.ProcessedDir = temp.Combine("CustomProcessed");
            c.DeleteAfterProcess = true;
        });

        var secondStore = new ConfigStore(store.ConfigPath, temp.Path);
        var second = secondStore.Load();

        Assert.False(secondStore.CreatedNew);
        Assert.Equal(9911, second.Port);
        Assert.Equal(temp.Combine("CustomIn"), second.InDir);
        Assert.Equal(temp.Combine("CustomOut"), second.OutDir);
        Assert.Equal(temp.Combine("CustomProcessed"), second.ProcessedDir);
        Assert.True(second.DeleteAfterProcess);
    }

    [Fact]
    public void CorruptConfig_IsBackedUpAndDefaultsCreated()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        File.WriteAllText(path, "{ this is not json ");

        var store = new ConfigStore(path, temp.Path);
        var cfg = store.Load();

        Assert.True(store.CreatedNew);
        Assert.True(TokenGenerator.IsWellFormed(cfg.ScanApiKey));
        Assert.Contains(store.Warnings, w => w.Contains("повреждён", StringComparison.OrdinalIgnoreCase));
        Assert.Single(Directory.GetFiles(temp.Path, "config.bad-*.json"));
    }

    [Fact]
    public void Update_RaisesChangedAndPersistsPairing()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        store.Load();

        AppConfig? observed = null;
        store.Changed += cfg => observed = cfg;

        store.PairDevice("id-pixel-7", "Pixel 7", "192.168.1.50", "UA", "android");
        store.PairDevice("id-pixel-7", "Pixel 7", "192.168.1.50", "UA2", "android");

        Assert.NotNull(observed);
        Assert.Single(store.Current.PairedDevices);
        Assert.Equal("UA2", store.Current.PairedDevices[0].UserAgent);
    }

    [Fact]
    public void ResetPairing_ClearsDevices()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        store.Load();
        var (device, _) = store.PairDevice("id-phone", "Phone", "192.168.0.2", null, null);

        store.ResetPairing();

        Assert.Empty(store.Current.PairedDevices);
        Assert.Equal("id-phone", device.Id);
    }

    [Fact]
    public void EqualInAndOut_AreSeparated()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var cfg = AppConfig.CreateDefault(temp.Path);
        cfg.OutDir = cfg.InDir;
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(cfg, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var loaded = store.Load();

        Assert.NotEqual(loaded.InDir, loaded.OutDir, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void OldConfig_IsMigrated_WithRelayDefaults()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var cfg = AppConfig.CreateDefault(temp.Path);
        cfg.Version = 1;
        cfg.RelayUrl = "";
        cfg.RelayEnabled = false;
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(cfg, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var loaded = store.Load();

        Assert.Equal(2, loaded.Version);
        Assert.Equal(RelayDefaults.Url, loaded.RelayUrl);
        Assert.False(loaded.RelayEnabled);
        Assert.Null(loaded.RelaySession);
        Assert.Contains(store.Warnings, w => w.Contains("версии 2", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BrokenRelaySession_IsCleared()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var cfg = AppConfig.CreateDefault(temp.Path);
        cfg.RelaySessions.Add(new RelaySession
        {
            Sid = new string('a', 32),
            Token = "v2." + new string('a', 32) + "." + new string('B', 43),
            PublicKey = "AAAA",
            PrivateKey = "AAAA",
        });
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(cfg, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var loaded = store.Load();

        Assert.Empty(loaded.RelaySessions);
        Assert.Contains(store.Warnings, w => w.Contains("relay-сесси", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidRelaySession_RoundTrips()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var cfg = AppConfig.CreateDefault(temp.Path);
        var pair = RelayCrypto.CreateKeyPair();
        var sid = new string('a', 32);
        cfg.RelayUrl = "https://relay.example.com";
        cfg.RelayEnabled = true;
        cfg.RelaySessions.Add(new RelaySession
        {
            Sid = sid,
            Token = "v2." + sid + "." + new string('B', 43),
            ShortCode = "k7m2-q9xa",
            Sas = "Q9X",
            PublicKey = pair.PublicKey,
            PrivateKey = pair.PrivateKey,
            Fingerprint = RelayCrypto.Fingerprint(pair.PublicKey),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        });
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(cfg, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var loaded = store.Load();

        var session = Assert.Single(loaded.RelaySessions);
        Assert.Equal("K7M2Q9XA", session.ShortCode);
        Assert.Equal(pair.PublicKey, session.PublicKey);
        Assert.Equal("Телефон 1", session.Name);
        Assert.Null(loaded.RelaySession);
        Assert.Equal("https://relay.example.com", loaded.RelayUrl);
    }

    [Fact]
    public void LegacySingleRelaySession_IsMigratedIntoList()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        var cfg = AppConfig.CreateDefault(temp.Path);
        var pair = RelayCrypto.CreateKeyPair();
        var sid = new string('b', 32);
        cfg.RelayEnabled = true;
        cfg.RelaySession = new RelaySession
        {
            Sid = sid,
            Token = "v2." + sid + "." + new string('B', 43),
            ShortCode = "K7M2Q9XA",
            PublicKey = pair.PublicKey,
            PrivateKey = pair.PrivateKey,
            Fingerprint = RelayCrypto.Fingerprint(pair.PublicKey),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };

        // Write the old shape explicitly: a single `relaySession` object.
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(cfg, JsonDefaults.Config));

        var store = new ConfigStore(path, temp.Path);
        var loaded = store.Load();

        var session = Assert.Single(loaded.RelaySessions);
        Assert.Equal(sid, session.Sid);
        Assert.Equal("K7M2Q9XA", session.ShortCode);
        Assert.Null(loaded.RelaySession);
        Assert.Contains(store.Warnings, w => w.Contains("список телефонов", StringComparison.OrdinalIgnoreCase));

        // The migrated config is written back in the new shape on explicit Save.
        Assert.True(store.Save());
        var raw = File.ReadAllText(path);
        Assert.Contains("relaySessions", raw);
        Assert.DoesNotContain("\"relaySession\"", raw);

        var again = new ConfigStore(path, temp.Path).Load();
        Assert.Single(again.RelaySessions);
    }
}
