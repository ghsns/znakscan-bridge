using System.Text.Json;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

public sealed class OneCSettingsAutoWriteTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "znakscan-app-tests",
                "one-c-" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Combine(params string[] parts) =>
            System.IO.Path.Combine(new[] { Path }.Concat(parts).ToArray());

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* test cleanup */ }
        }
    }

    private static CliOptions CliFor(string root)
    {
        var configPath = Path.Combine(root, "config.json");
        var json = JsonSerializer.Serialize(new
        {
            version = 2,
            inDir = Path.Combine(root, "In"),
            outDir = Path.Combine(root, "Out"),
            processedDir = Path.Combine(root, "Processed"),
            oneCScanSettingsEnabled = true,
        });
        File.WriteAllText(configPath, json);
        return CliOptions.Parse(new[] { "--config", configPath });
    }

    [Fact]
    public void Startup_WritesTheSettingsFileNextToTheExe()
    {
        using var temp = new TempDir();
        using var app = new AppBootstrap(CliFor(temp.Path), oneCSettingsDirectory: temp.Path);
        var target = Path.Combine(temp.Path, OneCSettingsWriter.FileName);

        var lines = File.ReadAllLines(target);
        Assert.Equal("http://127.0.0.1:" + app.Config.Current.Port, lines[0]);
        Assert.Equal(app.Config.Current.ScanApiKey, lines[1]);
        Assert.Equal(2, lines.Length);
    }

    [Fact]
    public void PortAndKeyChanges_UpdateTheFile_AndKeepLines3And4()
    {
        using var temp = new TempDir();
        var target = Path.Combine(temp.Path, OneCSettingsWriter.FileName);
        using var app = new AppBootstrap(CliFor(temp.Path), oneCSettingsDirectory: temp.Path);

        // 1С saved its interval and cursor.
        File.AppendAllText(target, "\n500\n42");

        app.Config.Update(c => c.Port = 19000);
        var afterPort = File.ReadAllLines(target);
        Assert.Equal("http://127.0.0.1:19000", afterPort[0]);
        Assert.Equal("500", afterPort[2]);
        Assert.Equal("42", afterPort[3]);

        var newKey = "new-scan-key-0123456789";
        app.Config.Update(c => c.ScanApiKey = newKey);
        var afterKey = File.ReadAllLines(target);
        Assert.Equal(newKey, afterKey[1]);
        Assert.Equal("500", afterKey[2]);
        Assert.Equal("42", afterKey[3]);
    }

    [Fact]
    public void DisabledSwitch_DoesNotRewriteTheFile()
    {
        using var temp = new TempDir();
        var target = Path.Combine(temp.Path, OneCSettingsWriter.FileName);
        using var app = new AppBootstrap(CliFor(temp.Path), oneCSettingsDirectory: temp.Path);
        var before = File.ReadAllText(target);

        app.Config.Update(c =>
        {
            c.OneCScanSettingsEnabled = false;
            c.Port = 19001;
        });

        Assert.Equal(before, File.ReadAllText(target));
        var manual = app.WriteOneCSettingsNow();
        Assert.True(manual.Ok);
        Assert.False(manual.Changed);
        Assert.Equal(before, File.ReadAllText(target));
    }

    [Fact]
    public void UnavailableExeDirectory_WarnsButDoesNotCrash()
    {
        using var temp = new TempDir();
        var blocker = temp.Combine("not-a-directory");
        File.WriteAllText(blocker, "file, not a folder");

        using var app = new AppBootstrap(CliFor(temp.Path), oneCSettingsDirectory: blocker);

        var result = app.WriteOneCSettingsNow();
        Assert.False(result.Ok);

        var logFile = Directory.GetFiles(temp.Combine("logs")).Single();
        var log = File.ReadAllText(logFile);
        Assert.Contains("1С: файл настроек не обновлён", log, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_DoesNotWriteProgramDataOrDocuments()
    {
        var programData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ZnakScan", OneCSettingsWriter.FileName);
        var documents = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "ZnakScan", OneCSettingsWriter.FileName);
        var programDataBefore = Snapshot(programData);
        var documentsBefore = Snapshot(documents);

        using var temp = new TempDir();
        using var app = new AppBootstrap(CliFor(temp.Path), oneCSettingsDirectory: temp.Path);
        Assert.True(File.Exists(Path.Combine(temp.Path, OneCSettingsWriter.FileName)));

        Assert.Equal(programDataBefore, Snapshot(programData));
        Assert.Equal(documentsBefore, Snapshot(documents));
    }

    private static (bool Exists, string? Hash) Snapshot(string path)
    {
        try
        {
            if (!File.Exists(path))
                return (false, null);
            return (true, TestFilesSha(path));
        }
        catch
        {
            return (File.Exists(path), null);
        }
    }

    private static string TestFilesSha(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
}
