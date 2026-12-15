using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>«Сбор кодов» requests: JSON and CSV-header formats, validation, mixed files.</summary>
public sealed class CollectTaskTests
{
    private static CollectInfo Read(string content, string name = "collect_001.csv")
    {
        using var temp = new TempDir();
        var path = temp.Combine(name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return CollectTask.TryRead(path);
    }

    [Fact]
    public void ScenarioPrefixes_AreAcceptedAsTasks()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = config.Load();
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir,
            temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });

        File.WriteAllText(Path.Combine(cfg.InDir, "accept_001.csv"), "code,gtin\n1,2\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "ship_01.json"), "{\"items\":[1]}");
        File.WriteAllText(Path.Combine(cfg.InDir, "invent_7.csv"), "code,gtin\n3,4\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "returns_2.json"), "{}");
        File.WriteAllText(Path.Combine(cfg.InDir, "приёмка_3.csv"), "code,gtin\n5,6\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "отгрузка_4.json"), "{\"codes\":[]}");
        File.WriteAllText(Path.Combine(cfg.InDir, "инвентаризация_5.csv"), "code,gtin\n7,8\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "возвраты_6.json"), "[]");
        File.WriteAllText(Path.Combine(cfg.InDir, "УПД-123.csv"), "code,gtin\n9,9\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "result.csv"), "code,gtin\n9,9\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "random name.csv"), "code,gtin\n9,9\n");

        var views = tasks.GetTasks(PackageStatus.Pending);

        Assert.Equal(8, views.Count);
        Assert.All(views, v => Assert.Equal(TaskKind.Task, v.Kind));
        Assert.Contains(views, v => v.File == "accept_001.csv");
        Assert.Contains(views, v => v.File == "ship_01.json");
        Assert.Contains(views, v => v.File == "приёмка_3.csv");
        Assert.Contains(views, v => v.File == "возвраты_6.json");
    }

    [Fact]
    public void CollectHeader_WorksWithScenarioFileName()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = config.Load();
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir,
            temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });

        File.WriteAllText(Path.Combine(cfg.InDir, "accept_500.csv"),
            "# request;R-500\n# title;Инвентаризация\n");

        var view = Assert.Single(tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal(TaskKind.Collect, view.Kind);
        Assert.Equal("R-500", view.RequestId);
        Assert.Equal("accept_500.csv", view.File);
    }

    [Fact]
    public void Json_Request_IsParsed()
    {
        var info = Read("{\"type\":\"collect\",\"request_id\":\"УПД-12345\",\"title\":\"Приёмка 02.12\"}");

        Assert.True(info.IsValid);
        Assert.Equal("УПД-12345", info.RequestId);
        Assert.Equal("Приёмка 02.12", info.Title);
    }

    [Fact]
    public void Json_WithoutRequestId_IsInvalidCollect()
    {
        var info = Read("{\"type\":\"collect\",\"title\":\"Приёмка\"}");

        Assert.True(info.IsCollect);
        Assert.False(info.IsValid);
        Assert.NotNull(info.Error);
    }

    [Theory]
    [InlineData("# request;УПД-12345\n")]
    [InlineData("# request_id;УПД-12345\n")]
    [InlineData("# запрос;УПД-12345\n")]
    [InlineData("#request;УПД-12345\r\n")]
    [InlineData("\uFEFF# request;УПД-12345\n# title;Приёмка 02.12\n")]
    [InlineData("\n\n# request;УПД-12345\n\n")]
    public void CsvHeader_Request_IsParsed(string content)
    {
        var info = Read(content);

        Assert.True(info.IsValid);
        Assert.Equal("УПД-12345", info.RequestId);
    }

    [Fact]
    public void CsvHeader_Title_IsParsed()
    {
        var info = Read("# request;УПД-12345\n# title;Приёмка 02.12\n");

        Assert.True(info.IsValid);
        Assert.Equal("Приёмка 02.12", info.Title);
    }

    [Theory]
    [InlineData("# request;\n")]
    [InlineData("# request;   \n# title;Приёмка\n")]
    public void CsvHeader_EmptyRequestId_IsInvalidCollect(string content)
    {
        var info = Read(content);

        Assert.True(info.IsCollect);
        Assert.False(info.IsValid);
        Assert.NotNull(info.Error);
    }

    [Fact]
    public void CsvHeader_WithCodeRows_IsAnOrdinaryTask()
    {
        var info = Read("# request;УПД-12345\n# title;Приёмка\ncode;gtin\n4600000000001;1234567890123\n");

        Assert.False(info.IsCollect);
    }

    [Theory]
    [InlineData("code,gtin,serial\n4600000000001,123,SN\n")]
    [InlineData("# doc;УПД-1\ncode;gtin\n")]
    [InlineData("")]
    [InlineData("   \n\n")]
    public void NoRequestHeader_IsAnOrdinaryTask(string content)
    {
        Assert.False(Read(content).IsCollect);
    }

    [Fact]
    public void ExtensionDoesNotMatter()
    {
        foreach (var name in new[] { "collect_1.csv", "collect_1.txt", "collect_1.json" })
        {
            var info = Read("# request;R-7\n# title;Склад\n", name);
            Assert.True(info.IsValid);
            Assert.Equal("R-7", info.RequestId);
        }
    }

    [Fact]
    public void OtherComments_AreIgnored()
    {
        var info = Read("# request;R-9\n# created;2026-12-02\n# оператор;Иван\n");

        Assert.True(info.IsValid);
        Assert.Equal("R-9", info.RequestId);
        Assert.Null(info.Title);
        Assert.Null(info.Error);
    }

    [Fact]
    public void TaskStore_AcceptsBothFormats_AsCollectPackages()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = config.Load();
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir,
            temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });

        File.WriteAllText(Path.Combine(cfg.InDir, "task_collect_json.json"),
            "{\"type\":\"collect\",\"request_id\":\"УПД-1\",\"title\":\"Приёмка\"}");
        File.WriteAllText(Path.Combine(cfg.InDir, "collect_002.txt"),
            "# request;УПД-2\n# title;Отгрузка\n");

        var views = tasks.GetTasks(PackageStatus.Pending);

        Assert.Equal(2, views.Count);
        Assert.All(views, v => Assert.Equal(TaskKind.Collect, v.Kind));

        var json = views.Single(v => v.RequestId == "УПД-1");
        Assert.Equal("Приёмка", json.Title);
        Assert.Equal("task_collect_json.json", json.File);

        var csv = views.Single(v => v.RequestId == "УПД-2");
        Assert.Equal("Отгрузка", csv.Title);
        Assert.Equal("collect_002.txt", csv.File);
    }

    [Fact]
    public void TaskStore_RejectsCollectWithoutRequestId()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = config.Load();
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir,
            temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });

        File.WriteAllText(Path.Combine(cfg.InDir, "collect_empty.csv"), "# request;\n# title;Приёмка\n");

        Assert.Empty(tasks.GetTasks(PackageStatus.Pending));
    }

    [Fact]
    public void TaskStore_MixedHeaderAndCodes_StaysOrdinaryTask()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = config.Load();
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir,
            temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });

        File.WriteAllText(Path.Combine(cfg.InDir, "task_mixed.csv"),
            "# request;УПД-3\ncode;gtin\n4600000000001;1234567890123\n");

        var view = Assert.Single(tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal(TaskKind.Task, view.Kind);
        Assert.Null(view.RequestId);
    }

    [Fact]
    public void TaskStore_RejectsDuplicateActiveRequestId()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = config.Load();
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir,
            temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });

        File.WriteAllText(Path.Combine(cfg.InDir, "collect_a.csv"), "# request;R-DUP\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "collect_b.csv"), "# request;R-DUP\n");

        var view = Assert.Single(tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal("R-DUP", view.RequestId);

        // The first request finishes: the second file becomes active on the next scan.
        Assert.Equal(AckStatus.Ok, tasks.Ack(view.Id).Status);

        var second = Assert.Single(tasks.GetTasks(PackageStatus.Pending));
        Assert.Equal("R-DUP", second.RequestId);
        Assert.NotEqual(view.Id, second.Id);
    }

    [Fact]
    public void TryReadFromStream_ShortReads_AreLoopedUntilFullJson()
    {
        var json = "{\"type\":\"collect\",\"request_id\":\"SHORT-1\",\"title\":\"Приёмка\"}";
        var bytes = Encoding.UTF8.GetBytes(json);
        using var shortStream = new ShortReadStream(bytes, maxChunk: 3);

        var info = CollectTask.TryReadFromStream(shortStream, bytes.Length, isJsonFile: true);

        Assert.True(info.IsValid, info.Error);
        Assert.True(info.IsCollect);
        Assert.Equal("SHORT-1", info.RequestId);
        Assert.Equal("Приёмка", info.Title);
    }

    private sealed class ShortReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxChunk;
        private int _position;

        public ShortReadStream(byte[] data, int maxChunk)
        {
            _data = data;
            _maxChunk = maxChunk;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _data.Length)
                return 0;
            var take = Math.Min(Math.Min(count, _maxChunk), _data.Length - _position);
            Array.Copy(_data, _position, buffer, offset, take);
            _position += take;
            return take;
        }
    }
}
