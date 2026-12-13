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
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var inPath = Path.Combine(profile, "Documents", "ZnakScan", "In");
        File.WriteAllText(Path.Combine(_dir, "bridge-20260101.log"),
            "2026-01-01 10:00:00.000 INFO  started\n" +
            "2026-01-01 10:00:01.000 WARN  relay retry «Чужой телефон» from 10.0.0.5\n" +
            "2026-01-01 10:00:02.000 INFO  file " + Path.Combine(inPath, "task001.csv") + "\n");

        var config = new AppConfig
        {
            ScanApiKey = "SUPER-SECRET-TOKEN",
            RelayBridgeKey = "RELAY-KEY-SECRET",
            RelayDeviceSecret = "DEVICE-SECRET",
            RelayEnabled = true,
            InDir = inPath,
            OutDir = Path.Combine(profile, "Documents", "ZnakScan", "Out"),
            ProcessedDir = Path.Combine(profile, "Documents", "ZnakScan", "Processed"),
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
        Assert.DoesNotContain(Environment.UserName, info);
        Assert.Contains("pairedDevices: 1", info);
        Assert.Contains("relayEnabled: True", info);
        Assert.Contains("версия: ", info);

        var log = Read(zip, names.Single(name => name.StartsWith("logs/bridge-", StringComparison.Ordinal)));
        Assert.Contains("relay retry", log);
        Assert.DoesNotContain("Чужой телефон", log);
        Assert.DoesNotContain("10.0.0.5", log);
        Assert.DoesNotContain("task001.csv", log);
        Assert.DoesNotContain(Environment.UserName, log);
        Assert.Contains(SupportLogMasker.PhonePlaceholder, log);
        Assert.Contains(SupportLogMasker.IpPlaceholder, log);
        Assert.Contains(SupportLogMasker.FilePlaceholder, log);
    }

    [Fact]
    public void ReportZip_StaysUnderTheServerSafetyLimit()
    {
        var random = new Random(123456);
        for (var i = 0; i < 3; i++)
        {
            var bytes = new byte[4 * 1024 * 1024];
            random.NextBytes(bytes);
            File.WriteAllBytes(Path.Combine(_dir, $"bridge-2026010{i}.log"), bytes);
        }

        var config = new AppConfig
        {
            InDir = Path.Combine(_dir, "In"),
            OutDir = Path.Combine(_dir, "Out"),
            ProcessedDir = Path.Combine(_dir, "Processed"),
        };

        var path = Diagnostics.BuildReport(config, _dir, Path.Combine(_dir, "config.json"));

        Assert.True(File.Exists(path));
        Assert.True(new FileInfo(path).Length <= SupportReportDefaults.MaxZipBytes,
            $"report={new FileInfo(path).Length} bytes");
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
