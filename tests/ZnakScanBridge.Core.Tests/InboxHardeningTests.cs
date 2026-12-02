using System.Diagnostics;
using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>Hostile/oversized files in In and results from the phone must not hurt Bridge.</summary>
public sealed class InboxHardeningTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Config = new ConfigStore(Temp.Combine("config.json"), Temp.Path);
            Cfg = Config.Load();
            Tasks = new TaskStore(Cfg.InDir, Cfg.OutDir, Cfg.ProcessedDir,
                Temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });
        }

        public TempDir Temp { get; } = new();
        public ConfigStore Config { get; }
        public AppConfig Cfg { get; }
        public TaskStore Tasks { get; }
        public string InDir => Cfg.InDir;
        public string OutDir => Cfg.OutDir;
        public string RejectedDir => Path.Combine(Cfg.InDir, "rejected");

        public string Write(string name, string content) => Write(name, Encoding.UTF8.GetBytes(content));

        public string Write(string name, byte[] content)
        {
            var path = Path.Combine(Cfg.InDir, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        public void Dispose() => Temp.Dispose();
    }

    [Fact]
    public void LargeOrdinaryJsonTask_IsAccepted_WithTheTwentyMegabyteLimit()
    {
        using var f = new Fixture();
        var codes = string.Join(',',
            Enumerable.Range(0, 100_000).Select(i => $"\"460000000000{i % 10}\""));
        var path = f.Write("task_large_json.json",
            "{\"type\":\"task\",\"codes\":[" + codes + "]}");

        Assert.True(new FileInfo(path).Length > 1024 * 1024, "test file must be > 1 MB");

        f.Tasks.Refresh();
        var view = Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal(TaskKind.Task, view.Kind);
        Assert.Equal("task_large_json.json", view.File);
    }

    [Fact]
    public void LargeCsvTask_IsAccepted_WithTheTwentyMegabyteLimit()
    {
        using var f = new Fixture();
        var rows = new StringBuilder("code,gtin,serial\n");
        for (var i = 0; i < 60_000; i++)
            rows.Append("4600000000001,1234567890123,SN").Append(i).Append('\n');
        var path = f.Write("task_large_csv.csv", rows.ToString());

        Assert.True(new FileInfo(path).Length > 1024 * 1024, "test file must be > 1 MB");

        f.Tasks.Refresh();
        var view = Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal(TaskKind.Task, view.Kind);
        Assert.Equal("task_large_csv.csv", view.File);
    }

    [Fact]
    public void LargeCsvCollectRequest_IsRejected()
    {
        using var f = new Fixture();
        f.Write("collect_big_request_ok.csv",
            "# request;R-BIG\n# title;" + new string('x', 70 * 1024) + "\n");

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "collect_big_request_ok.csv")));
    }

    [Fact]
    public void SparseOneGigabyteFile_IsRejectedWithoutReading()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.InDir, "task_sparse_1gb.csv");
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            stream.SetLength(1024L * 1024 * 1024);

        var sw = Stopwatch.StartNew();
        f.Tasks.Refresh();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "scan must not read a sparse file");
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "task_sparse_1gb.csv")));
    }

    [Fact]
    public void FileOverTwentyMegabytes_IsRejected_AndNextFileIsProcessed()
    {
        using var f = new Fixture();
        f.Write("task_too_big.csv", new byte[21 * 1024 * 1024]);

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "task_too_big.csv")));

        f.Write("task_ok_after_big.csv", "code,gtin\n4600000000001,123\n");
        var view = Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal("task_ok_after_big.csv", view.File);
    }

    [Fact]
    public void JsonCollectRequestOverSixtyFourKilobytes_IsRejected()
    {
        using var f = new Fixture();
        var padding = new string('x', 70 * 1024);
        f.Write("task_big_collect.json",
            "{\"type\":\"collect\",\"request_id\":\"R-1\",\"title\":\"" + padding + "\"}");

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "task_big_collect.json")));

        f.Write("task_ok.json",
            "{\"type\":\"collect\",\"request_id\":\"R-2\"}");
        var view = Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal(TaskKind.Collect, view.Kind);
        Assert.Equal("R-2", view.RequestId);
    }

    [Fact]
    public void TenMegabyteCollectHeader_IsRejected()
    {
        using var f = new Fixture();
        var content = "# request;R-3\n# title;" + new string('a', 10 * 1024 * 1024) + "\n";
        f.Write("collect_huge_header.csv", content);

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "collect_huge_header.csv")));
    }

    [Fact]
    public void BrokenJson_IsRejected_AndNextFileIsProcessed()
    {
        using var f = new Fixture();
        f.Write("task_broken.json", "{\"type\":\"collect\", \"request_id\": ");

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "task_broken.json")));

        f.Write("task_ok_after_broken.json", "{\"type\":\"collect\",\"request_id\":\"R-4\"}");
        Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
    }

    [Theory]
    [InlineData("{\"type\":\"other\",\"request_id\":\"R\"}")]
    [InlineData("{\"type\":\"collect\",\"request_id\":{\"nested\":true}}")]
    public void JsonWithoutCollectType_IsRejected(string json)
    {
        using var f = new Fixture();
        f.Write("task_not_collect.json", json);

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "task_not_collect.json")));
    }

    [Theory]
    [InlineData("[{\"code\":\"0104600000000015\"}]")]
    [InlineData("\"single\"")]
    [InlineData("{}")]
    public void JsonArrayAndScalar_AreOrdinaryTasks(string json)
    {
        using var f = new Fixture();
        f.Write("ship_01.json", json);

        f.Tasks.Refresh();
        var view = Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal(TaskKind.Task, view.Kind);
        Assert.Equal("ship_01.json", view.File);
    }

    [Fact]
    public void NestedKnownField_DoesNotCrash_AndTitleIsIgnored()
    {
        using var f = new Fixture();
        f.Write("task_nested.json",
            "{\"type\":\"collect\",\"request_id\":\"R-5\",\"title\":{\"x\":[1,2,3]}}");

        f.Tasks.Refresh();
        var view = Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal("R-5", view.RequestId);
        Assert.Null(view.Title);
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    [InlineData("a\tb")]
    [InlineData("AT&T")]
    public void JsonRequestIdWithPathOrControl_IsRejected(string requestId)
    {
        using var f = new Fixture();
        var json = System.Text.Json.JsonSerializer.Serialize(
            new { type = "collect", request_id = requestId });
        f.Write("task_bad_id.json", json);

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "task_bad_id.json")));
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("AT&T")]
    public void CsvRequestIdWithPath_IsRejected(string requestId)
    {
        using var f = new Fixture();
        f.Write("collect_bad_id.csv", $"# request;{requestId}\n");

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.True(File.Exists(Path.Combine(f.RejectedDir, "collect_bad_id.csv")));
    }

    [Fact]
    public void RequestIdLongerThanSixtyFour_IsRejected_ButCyrillicIsFine()
    {
        using var f = new Fixture();
        f.Write("collect_long_id.csv", "# request;" + new string('a', 65) + "\n");
        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));

        f.Write("collect_cyrillic.csv", "# request;УПД-12345\n");
        var view = Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal("УПД-12345", view.RequestId);
    }

    [Fact]
    public void GiantTitle_IsTruncated()
    {
        using var f = new Fixture();
        f.Write("task_big_title.json",
            "{\"type\":\"collect\",\"request_id\":\"R-6\",\"title\":\"" + new string('t', 10_000) + "\"}");

        f.Tasks.Refresh();
        var view = Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal(128, view.Title!.Length);
    }

    [Fact]
    public void NullBytesAndBrokenUtf8_DoNotCrash()
    {
        using var f = new Fixture();
        var bytes = new byte[] { 0x23, 0x20, 0x72, 0x65, 0x71, 0x75, 0x65, 0x73, 0x74, 0x3B, // "# request;"
                                 0xFF, 0xFE, 0x00, 0x01, 0x0A };
        f.Write("collect_binary.csv", bytes);

        f.Tasks.Refresh();
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));

        f.Write("task_ok_after_binary.csv", "code,gtin\n1,2\n");
        Assert.Single(f.Tasks.GetTasks(PackageStatus.Pending));
    }

    [Fact]
    public void CsvGuard_RejectsHugeHeaderColumnsRowsAndFields()
    {
        var bigHeader = Encoding.UTF8.GetBytes(new string('a', 5000) + "\n1\n");
        Assert.Equal("csv_header_too_long", CsvGuard.Validate(bigHeader).Error);

        var manyColumns = Encoding.UTF8.GetBytes(string.Join(',', Enumerable.Repeat("c", 200)) + "\n");
        Assert.Equal("csv_too_many_columns", CsvGuard.Validate(manyColumns).Error);

        // A million columns is rejected too (the header cap fires first).
        var millionColumns = Encoding.UTF8.GetBytes(
            string.Join(',', Enumerable.Repeat("c", 1_000_000)) + "\n");
        Assert.False(CsvGuard.Validate(millionColumns).Ok);

        var manyRows = Encoding.UTF8.GetBytes("a\n" + string.Concat(Enumerable.Repeat("1\n", 100_001)));
        Assert.Equal("csv_too_many_rows", CsvGuard.Validate(manyRows).Error);

        var longField = Encoding.UTF8.GetBytes("a\n" + new string('x', 5000) + "\n");
        Assert.Equal("csv_field_too_long", CsvGuard.Validate(longField).Error);

        Assert.True(CsvGuard.Validate(Encoding.UTF8.GetBytes(
            "code,gtin,serial\n4600000000001,1234567890123,SN1\n")).Ok);
        Assert.True(CsvGuard.Validate(Encoding.UTF8.GetBytes("code,gtin\n\0\0,1\n")).Ok);
    }

    [Fact]
    public void SaveResult_RejectsOversizedCsv_AndKeepsThePackageOpen()
    {
        using var f = new Fixture();
        f.Write("task_ok.csv", "code,gtin\n1,2\n");
        var task = f.Tasks.GetTasks(PackageStatus.Pending).Single();

        var tooManyColumns = Encoding.UTF8.GetBytes(string.Join(',', Enumerable.Repeat("c", 65)) + "\n");
        var outcome = f.Tasks.SaveResult(task.Id, task.File, tooManyColumns,
            "result.csv", "text/csv", "relay", "Интернет");
        Assert.Equal(ResultStatus.Conflict, outcome.Status);
        Assert.Empty(Directory.GetFiles(f.OutDir, "result_*"));

        var good = Encoding.UTF8.GetBytes("code,gtin\n4600000000001,123\n");
        var ok = f.Tasks.SaveResult(task.Id, task.File, good,
            "result.csv", "text/csv", "relay", "Интернет");
        Assert.Equal(ResultStatus.Ok, ok.Status);
        Assert.Single(Directory.GetFiles(f.OutDir, "result_*"));
    }
}
