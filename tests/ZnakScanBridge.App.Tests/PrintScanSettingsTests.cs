using System.Text.Json;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

public sealed class PrintScanSettingsTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "znakscan-app-tests",
                "scan-settings-" + Guid.NewGuid().ToString("N")[..10]);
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

    [Fact]
    public void PrintScanSettings_WritesAddressAndKey()
    {
        using var temp = new TempDir();
        var configPath = temp.Combine("config.json");
        var output = temp.Combine("settings.json");
        var cli = CliOptions.Parse(new[] { "--config", configPath, "--print-scan-settings", output });
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = Program.PrintScanSettings(cli, stdout, stderr);

        Assert.Equal(0, code);
        Assert.Equal("", stderr.ToString());
        Assert.True(File.Exists(output));

        var config = new ConfigStore(configPath).Load();
        using var doc = JsonDocument.Parse(File.ReadAllText(output));
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("http://127.0.0.1:" + config.Port, root.GetProperty("address").GetString());
        Assert.Equal(config.ScanApiKey, root.GetProperty("key").GetString());
        Assert.Equal(config.Port, root.GetProperty("port").GetInt32());
        Assert.Equal(AppInfo.Version, root.GetProperty("version").GetString());

        // The key goes only to the file.
        Assert.DoesNotContain(config.ScanApiKey, stdout.ToString());
        Assert.DoesNotContain(config.ScanApiKey, stderr.ToString());
    }

    [Fact]
    public void PrintScanSettings_UsesTheDataDirOption()
    {
        using var temp = new TempDir();
        var dataDir = temp.Combine("data");
        var output = temp.Combine("settings.json");
        var cli = CliOptions.Parse(new[] { "--data-dir", dataDir, "--print-scan-settings", output });
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = Program.PrintScanSettings(cli, stdout, stderr);

        Assert.Equal(0, code);
        Assert.True(File.Exists(Path.Combine(dataDir, "config.json")));
        var config = new ConfigStore(Path.Combine(dataDir, "config.json")).Load();
        using var doc = JsonDocument.Parse(File.ReadAllText(output));
        Assert.Equal(config.ScanApiKey, doc.RootElement.GetProperty("key").GetString());
    }

    [Fact]
    public void PrintScanSettings_AppliesThePortOptionToAddress()
    {
        using var temp = new TempDir();
        var configPath = temp.Combine("config.json");
        var output = temp.Combine("settings.json");
        var cli = CliOptions.Parse(new[]
        {
            "--config", configPath, "--port", "19000", "--print-scan-settings", output,
        });
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = Program.PrintScanSettings(cli, stdout, stderr);

        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(File.ReadAllText(output));
        Assert.Equal("http://127.0.0.1:19000", doc.RootElement.GetProperty("address").GetString());
    }

    [Fact]
    public void PrintScanSettings_ServiceConfig_IsReadOnlyAndUsesLocalMachineScope()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var configPath = temp.Combine("config.json");
        var output = temp.Combine("settings.json");
        var service = new ConfigStore(configPath, temp.Path, DpapiScope.LocalMachine);
        service.Load();
        Assert.True(service.Save());
        var key = service.Current.ScanApiKey;
        var before = File.ReadAllBytes(configPath);

        var cli = CliOptions.Parse(new[] { "--config", configPath, "--print-scan-settings", output });
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = Program.PrintScanSettings(cli, stdout, stderr);

        Assert.Equal(0, code);
        Assert.Equal("", stderr.ToString());
        Assert.Equal(before, File.ReadAllBytes(configPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(output));
        Assert.Equal(key, doc.RootElement.GetProperty("key").GetString());

        // The service-scope config is still readable by LocalMachine afterwards.
        var reloaded = new ConfigStore(configPath, temp.Path, DpapiScope.LocalMachine);
        Assert.Equal(key, reloaded.LoadReadOnly().ScanApiKey);
    }

    [Fact]
    public void PrintScanSettings_ForeignProtectedKey_FailsWithoutModifyingConfig()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var configPath = temp.Combine("config.json");
        var output = temp.Combine("settings.json");
        var cfg = AppConfig.CreateDefault(temp.Path);
        cfg.ScanApiKey = SecretProtector.Prefix + Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("foreign-machine"));
        File.WriteAllText(configPath, JsonSerializer.Serialize(cfg, JsonDefaults.Config));
        var before = File.ReadAllBytes(configPath);

        var cli = CliOptions.Parse(new[] { "--config", configPath, "--print-scan-settings", output });
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = Program.PrintScanSettings(cli, stdout, stderr);

        Assert.Equal(2, code);
        Assert.False(File.Exists(output));
        Assert.Equal(before, File.ReadAllBytes(configPath));
        Assert.DoesNotContain(cfg.ScanApiKey, stderr.ToString());
    }

    [Fact]
    public void PrintScanSettings_WithoutPathFailsWithExitCode2()
    {
        var cli = CliOptions.Parse(new[] { "--print-scan-settings" });
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = Program.PrintScanSettings(cli, stdout, stderr);

        Assert.Equal(2, code);
        Assert.Equal("", stdout.ToString());
        Assert.Contains("путь", stderr.ToString());
    }

    [Fact]
    public void PrintScanSettings_DoesNotWriteTheOldDocumentsFile()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            return;

        // The previous auto-write design targeted Документы\ZnakScan\1c_scan_settings.txt.
        var probe = Path.Combine(documents, "ZnakScan", "1c_scan_settings.txt");
        var existed = File.Exists(probe);
        var before = existed ? File.ReadAllBytes(probe) : null;

        using var temp = new TempDir();
        var cli = CliOptions.Parse(new[]
        {
            "--config", temp.Combine("config.json"),
            "--print-scan-settings", temp.Combine("settings.json"),
        });
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(0, Program.PrintScanSettings(cli, stdout, stderr));

        Assert.Equal(existed, File.Exists(probe));
        if (existed)
            Assert.Equal(before, File.ReadAllBytes(probe));
    }
}
