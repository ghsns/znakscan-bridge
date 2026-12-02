using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class DataDirectoryTests
{
    [Fact]
    public void ExplicitConfig_WinsOverEverything()
    {
        using var temp = new TempDir();
        var explicitConfig = temp.Combine(@"explicit\config.json");

        var location = DataDirectory.Resolve(
            explicitConfig, temp.Combine("arg"), temp.Combine("env"),
            temp.Combine("exe"), temp.Combine("appdata"));

        Assert.Equal(DataDirectoryMode.ExplicitConfig, location.Mode);
        Assert.Equal(Path.GetFullPath(explicitConfig), location.ConfigPath);
        Assert.Equal(Path.GetFullPath(temp.Combine("explicit")), location.DataDir);
    }

    [Fact]
    public void DataDirArgument_WinsOverEnvironment()
    {
        using var temp = new TempDir();
        var arg = temp.Combine("from-arg");
        var location = DataDirectory.Resolve(
            null, arg, temp.Combine("from-env"), temp.Combine("exe"), temp.Combine("appdata"));

        Assert.Equal(DataDirectoryMode.DataDirArgument, location.Mode);
        Assert.Equal(Path.GetFullPath(arg), location.DataDir);
        Assert.Equal(Path.Combine(Path.GetFullPath(arg), "config.json"), location.ConfigPath);
    }

    [Fact]
    public void Environment_IsUsedWhenNoArgument()
    {
        using var temp = new TempDir();
        var env = temp.Combine("from-env");
        var location = DataDirectory.Resolve(
            null, null, env, temp.Combine("exe"), temp.Combine("appdata"));

        Assert.Equal(DataDirectoryMode.Environment, location.Mode);
        Assert.Equal(Path.GetFullPath(env), location.DataDir);
    }

    [Fact]
    public void Portable_WhenConfigSitsNextToExe()
    {
        using var temp = new TempDir();
        var exeDir = temp.Combine("portable");
        Directory.CreateDirectory(exeDir);
        File.WriteAllText(Path.Combine(exeDir, "config.json"), "{}");

        var location = DataDirectory.Resolve(
            null, null, null, exeDir, temp.Combine("appdata"));

        Assert.Equal(DataDirectoryMode.Portable, location.Mode);
        Assert.Equal(Path.GetFullPath(Path.Combine(exeDir, "config.json")), location.ConfigPath);
    }

    [Fact]
    public void FreshRun_WritableExeFolder_IsPortable()
    {
        using var temp = new TempDir();
        var exeDir = temp.Combine("fresh-exe");
        var location = DataDirectory.Resolve(
            null, null, null, exeDir, temp.Combine("appdata"),
            directoryWritable: _ => true);

        Assert.Equal(DataDirectoryMode.Portable, location.Mode);
        Assert.Equal(Path.Combine(Path.GetFullPath(exeDir), "config.json"), location.ConfigPath);
        Assert.True(location.CreatedFresh);
        Assert.Null(location.Warning);
    }

    [Fact]
    public void FreshRun_ReadOnlyExeFolder_FallsBackToAppDataWithWarning()
    {
        using var temp = new TempDir();
        var appData = temp.Combine("appdata");
        var location = DataDirectory.Resolve(
            null, null, null, temp.Combine("program-files"), appData,
            directoryWritable: _ => false);

        Assert.Equal(DataDirectoryMode.AppData, location.Mode);
        Assert.Equal(Path.Combine(Path.GetFullPath(appData), "config.json"), location.ConfigPath);
        Assert.False(string.IsNullOrWhiteSpace(location.Warning));
    }

    [Fact]
    public void ExistingAppDataConfig_KeepsAppData()
    {
        using var temp = new TempDir();
        var exeDir = temp.Combine("exe");
        var appData = temp.Combine("appdata");
        Directory.CreateDirectory(appData);
        File.WriteAllText(Path.Combine(appData, "config.json"), "{}");

        var location = DataDirectory.Resolve(
            null, null, null, exeDir, appData, directoryWritable: _ => true);

        Assert.Equal(DataDirectoryMode.AppData, location.Mode);
        Assert.False(location.CreatedFresh);
    }

    [Fact]
    public void ForcePortable_OverridesExistingAppDataConfig()
    {
        using var temp = new TempDir();
        var exeDir = temp.Combine("exe");
        var appData = temp.Combine("appdata");
        Directory.CreateDirectory(appData);
        File.WriteAllText(Path.Combine(appData, "config.json"), "{}");

        var location = DataDirectory.Resolve(
            null, null, null, exeDir, appData,
            forcePortable: true, directoryWritable: _ => true);

        Assert.Equal(DataDirectoryMode.Portable, location.Mode);
        Assert.Equal(Path.Combine(Path.GetFullPath(exeDir), "config.json"), location.ConfigPath);
    }

    [Fact]
    public void StartupArguments_PinTheDataFolder()
    {
        using var temp = new TempDir();

        var appData = new DataDirectoryLocation(
            DataDirectoryMode.AppData, temp.Combine("appdata"), temp.Combine("appdata", "config.json"));
        Assert.Empty(DataDirectory.StartupArguments(appData));

        var dataDir = temp.Combine("data dir");
        var fromArg = new DataDirectoryLocation(
            DataDirectoryMode.DataDirArgument, dataDir, Path.Combine(dataDir, "config.json"));
        Assert.Equal(new[] { "--data-dir", Path.GetFullPath(dataDir) },
            DataDirectory.StartupArguments(fromArg));

        var config = temp.Combine("x", "config.json");
        var explicitConfig = new DataDirectoryLocation(
            DataDirectoryMode.ExplicitConfig, Path.GetDirectoryName(config)!, Path.GetFullPath(config));
        Assert.Equal(new[] { "--config", Path.GetFullPath(config) },
            DataDirectory.StartupArguments(explicitConfig));

        var portable = new DataDirectoryLocation(
            DataDirectoryMode.Portable, dataDir, Path.Combine(dataDir, "config.json"));
        Assert.Equal(new[] { "--data-dir", Path.GetFullPath(dataDir) },
            DataDirectory.StartupArguments(portable));
    }

    [Fact]
    public void EnsureDataFiles_CreatesStateAndLogsOnce()
    {
        using var temp = new TempDir();
        var dir = temp.Combine("fresh");

        var created = DataDirectory.EnsureDataFiles(dir);

        Assert.Contains("state.json", created);
        Assert.Contains("relay-state.json", created);
        Assert.Contains("error-queue.json", created);
        Assert.True(Directory.Exists(Path.Combine(dir, "logs")));

        var again = DataDirectory.EnsureDataFiles(dir);
        Assert.Empty(again);
    }

    [Fact]
    public void CopyTo_MovesAllStateAndLogs_WithoutTouchingSource()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        var target = temp.Combine("target");
        Directory.CreateDirectory(Path.Combine(source, "logs"));

        File.WriteAllText(Path.Combine(source, "config.json"), "{\"a\":1}");
        File.WriteAllText(Path.Combine(source, "state.json"), "{\"b\":2}");
        File.WriteAllText(Path.Combine(source, "relay-state.json"), "{\"c\":3}");
        File.WriteAllText(Path.Combine(source, "error-queue.json"), "{\"d\":4}");
        File.WriteAllText(Path.Combine(source, "logs", "bridge-1.log"), "log");

        var copied = DataDirectory.CopyTo(source, target, out var error);

        Assert.Null(error);
        Assert.Contains("config.json", copied);
        Assert.Contains("logs/bridge-1.log", copied);
        Assert.Equal("{\"a\":1}", File.ReadAllText(Path.Combine(target, "config.json")));
        Assert.Equal("{\"c\":3}", File.ReadAllText(Path.Combine(target, "relay-state.json")));
        Assert.Equal("log", File.ReadAllText(Path.Combine(target, "logs", "bridge-1.log")));

        // Source is intact and can still be used.
        Assert.True(File.Exists(Path.Combine(source, "config.json")));
        Assert.True(File.Exists(Path.Combine(source, "logs", "bridge-1.log")));
    }

    [Fact]
    public void CopyTo_SameFolder_IsRejected()
    {
        using var temp = new TempDir();
        var copied = DataDirectory.CopyTo(temp.Path, temp.Path, out var error);
        Assert.Empty(copied);
        Assert.NotNull(error);
    }
}
