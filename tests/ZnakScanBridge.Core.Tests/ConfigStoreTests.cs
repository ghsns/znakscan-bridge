using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class ConfigStoreTests
{
    [Fact]
    public void Load_CreatesDefaultsAndToken()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = store.Load();

        Assert.True(store.CreatedNew);
        Assert.True(TokenGenerator.IsWellFormed(cfg.Token));
        Assert.Equal(8737, cfg.Port);
        Assert.True(Directory.Exists(cfg.InDir));
        Assert.True(Directory.Exists(cfg.OutDir));
        Assert.True(Directory.Exists(cfg.ProcessedDir));
        Assert.Equal(Path.Combine(temp.Path, "In"), cfg.InDir);
        Assert.Equal(Path.Combine(temp.Path, "Out"), cfg.OutDir);
        Assert.Equal(Path.Combine(temp.Path, "Processed"), cfg.ProcessedDir);
        Assert.True(File.Exists(store.ConfigPath));
    }

    [Fact]
    public void SaveAndReload_KeepsTokenPortAndFolders()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var first = store.Load();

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
        Assert.Equal(first.Token, second.Token);
        Assert.Equal(9911, second.Port);
        Assert.Equal(temp.Combine("CustomIn"), second.InDir);
        Assert.Equal(temp.Combine("CustomOut"), second.OutDir);
        Assert.Equal(temp.Combine("CustomProcessed"), second.ProcessedDir);
        Assert.True(second.DeleteAfterProcess);
    }

    [Fact]
    public void CorruptConfig_IsBackedUpAndNewTokenGenerated()
    {
        using var temp = new TempDir();
        var path = temp.Combine("config.json");
        File.WriteAllText(path, "{ this is not json ");

        var store = new ConfigStore(path, temp.Path);
        var cfg = store.Load();

        Assert.True(store.CreatedNew);
        Assert.True(TokenGenerator.IsWellFormed(cfg.Token));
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

        store.AddPair("Pixel 7", "192.168.1.50", "UA", "android");
        store.AddPair("Pixel 7", "192.168.1.50", "UA2", "android");

        Assert.NotNull(observed);
        Assert.Single(store.Current.PairedDevices);
        Assert.Equal("UA2", store.Current.PairedDevices[0].UserAgent);
    }

    [Fact]
    public void RegenerateToken_ChangesTokenAndClearsDevices()
    {
        using var temp = new TempDir();
        var store = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var before = store.Load();
        store.AddPair("Phone", "192.168.0.2", null, null);

        var token = store.RegenerateToken();

        Assert.NotEqual(before.Token, token);
        Assert.Empty(store.Current.PairedDevices);
        Assert.Equal(token, store.Current.Token);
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
}
