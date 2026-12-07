using System.IO.Compression;
using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

public sealed class DiagnosticsTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "znakscan-diag-" + Guid.NewGuid().ToString("N"));

    public DiagnosticsTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    [Fact]
    public void ReportCarriesInfoAndLogsButNoSecrets()
    {
        File.WriteAllText(Path.Combine(_dir, "bridge-20260101.log"),
            "2026-01-01 10:00:00.000 INFO  started\n2026-01-01 10:00:01.000 WARN  relay retry\n");

        var config = new AppConfig
        {
            ScanApiKey = "SUPER-SECRET-TOKEN",
            RelayBridgeKey = "RELAY-KEY-SECRET",
            RelayDeviceSecret = "DEVICE-SECRET",
            RelayEnabled = true,
            InDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "ZnakScan", "In"),
        };
        config.PairedDevices.Add(new PairedDevice { Name = "Чужой телефон", Ip = "10.0.0.5" });

        var path = Diagnostics.BuildReport(config, _dir, Path.Combine(_dir, "config.json"));
        Assert.True(File.Exists(path));

        using var zip = ZipFile.OpenRead(path);
        var names = zip.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Contains("info.txt", names);
        Assert.Contains("README.txt", names);
        Assert.Contains(names, name => name.StartsWith("logs/bridge-", StringComparison.Ordinal));

        var info = Read(zip, "info.txt");
        Assert.DoesNotContain("SUPER-SECRET-TOKEN", info);
        Assert.DoesNotContain("RELAY-KEY-SECRET", info);
        Assert.DoesNotContain("DEVICE-SECRET", info);
        Assert.DoesNotContain("Чужой телефон", info);
        Assert.Contains("pairedDevices: 1", info);
        Assert.Contains("relayEnabled: True", info);
        Assert.Contains("версия: ", info);

        var log = Read(zip, names.Single(name => name.StartsWith("logs/bridge-", StringComparison.Ordinal)));
        Assert.Contains("relay retry", log);
    }

    [Fact]
    public void RecentCrash_IgnoresOldRecords()
    {
        var crash = Path.Combine(_dir, "crash-20260101.log");
        File.WriteAllText(crash, "boom");
        File.SetLastWriteTimeUtc(crash, DateTime.UtcNow.AddDays(-30));

        Assert.Null(Diagnostics.RecentCrash(_dir, TimeSpan.FromDays(7)));

        File.SetLastWriteTimeUtc(crash, DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(crash, Diagnostics.RecentCrash(_dir, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void RecentCrash_MissingFolderIsNotAnError()
    {
        Assert.Null(Diagnostics.RecentCrash(Path.Combine(_dir, "missing")));
    }

    private static string Read(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open());
        return reader.ReadToEnd();
    }
}
