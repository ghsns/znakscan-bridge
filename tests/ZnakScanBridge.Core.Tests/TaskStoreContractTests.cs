using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class TaskStoreContractTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture(Action<string>? afterHash = null)
        {
            Clock.UtcNow = DateTimeOffset.UtcNow;
            In = Temp.Combine("In");
            Out = Temp.Combine("Out");
            Processed = Temp.Combine("Processed");
            Directory.CreateDirectory(In);
            Directory.CreateDirectory(Out);
            Directory.CreateDirectory(Processed);

            Store = new TaskStore(
                In, Out, Processed,
                Temp.Combine("state.json"),
                new TaskStoreOptions
                {
                    StableAge = TimeSpan.Zero,
                    AfterHashForTests = afterHash,
                },
                Clock);
        }

        public TempDir Temp { get; } = new();
        public TestClock Clock { get; } = new();
        public TaskStore Store { get; }
        public string In { get; }
        public string Out { get; }
        public string Processed { get; }

        public string WriteTask(string name, string content)
        {
            var path = Path.Combine(In, name);
            File.WriteAllText(path, content, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, Clock.UtcNow.AddSeconds(-2).UtcDateTime);
            return path;
        }

        public void Dispose() => Temp.Dispose();
    }

    private const string DocTask =
        "doc;code;name;qty;line;units\n" +
        "DOC-42;DEMO-SER-001;Демо-товар;1;1;1\n";

    [Fact]
    public void TaskGetsDocumentFromColumn()
    {
        using var f = new Fixture();
        f.WriteTask("task_DOC-42_20261201-120000.csv", DocTask);

        var task = Assert.Single(f.Store.GetTasks(PackageStatus.Pending));

        Assert.Equal("DOC-42", task.Doc);
    }

    [Fact]
    public void TaskGetsDocumentFromFileName()
    {
        using var f = new Fixture();
        f.WriteTask("task_DOC-77_20261201-120000.csv", "code;name;qty;line;units\n0104;Демо;1;1;1\n");

        var task = Assert.Single(f.Store.GetTasks(PackageStatus.Pending));

        Assert.Equal("DOC-77", task.Doc);
    }

    [Fact]
    public void Result_CarriesTaskNameAndDocument()
    {
        using var f = new Fixture();
        f.WriteTask("task_DOC-42_20261201-120000.csv", DocTask);
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;

        var upload = Encoding.UTF8.GetBytes(
            "# task;task.csv\n# required;1\ncode;name;gtin;cell;required;found;units;status;first_at;last_at;cz_status;duplicate;scanned\n" +
            "0104;Демо;;;1;1;1;OK;;;INTRODUCED;0;0104\n");

        var result = f.Store.SaveResult(id, null, upload, "result.csv", "text/csv", "phone");
        Assert.Equal(ResultStatus.Ok, result.Status);

        var saved = result.Saved!;
        var lines = File.ReadAllLines(saved.FullPath);
        Assert.Equal("# task;task_DOC-42_20261201-120000.csv", lines[0]);
        Assert.Equal("# doc;DOC-42", lines[1]);
        Assert.Equal("# required;1", lines[2]);
        Assert.StartsWith("code;name;gtin;cell;required;found;", lines[3]);
        Assert.Equal("0104;Демо;;;1;1;1;OK;;;INTRODUCED;0;0104", lines[4]);

        // The stored size/hash describe the rewritten file, not the upload.
        Assert.Equal(new FileInfo(saved.FullPath).Length, saved.Size);
        Assert.Equal(TestFiles.Sha256Hex(File.ReadAllBytes(saved.FullPath)), saved.Sha256);
    }

    [Fact]
    public void Ack_LeavesOnlyTimestampedResult_NoResultCsv()
    {
        using var f = new Fixture();
        f.WriteTask("task_DOC-42_20261201-120000.csv", DocTask);
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;
        var upload = Encoding.UTF8.GetBytes("# task;task.csv\ncode;name\n0104;Демо\n");
        var saved = f.Store.SaveResult(id, null, upload, "result.csv", "text/csv", "phone").Saved!;

        Assert.Equal(AckStatus.Ok, f.Store.Ack(id).Status);

        Assert.True(File.Exists(saved.FullPath));
        Assert.False(File.Exists(Path.Combine(f.Out, "result.csv")));

        var only = Assert.Single(Directory.GetFiles(f.Out));
        Assert.Equal(saved.FullPath, only);
        Assert.StartsWith("result_", Path.GetFileName(only), StringComparison.Ordinal);

        // A repeated ack (phone retried) must not create the alias either.
        Assert.Equal(AckStatus.AlreadyDone, f.Store.Ack(id).Status);
        Assert.Single(Directory.GetFiles(f.Out));
        Assert.False(File.Exists(Path.Combine(f.Out, "result.csv")));
    }

    [Fact]
    public void OldResultCsvFromPreviousVersion_IsNeverOverwrittenOrRecreated()
    {
        using var f = new Fixture();
        var legacy = Path.Combine(f.Out, "result.csv");
        File.WriteAllText(legacy, "old-from-1.3.14");
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(legacy, stamp);

        f.WriteTask("task_DOC-42_20261201-120000.csv", DocTask);
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;
        f.Store.SaveResult(id, null, Encoding.UTF8.GetBytes("code;name\n0104;Демо\n"), "result.csv", "text/csv", "phone");
        Assert.Equal(AckStatus.Ok, f.Store.Ack(id).Status);

        // The old file stays exactly as it is: not deleted, not rewritten.
        Assert.Equal("old-from-1.3.14", File.ReadAllText(legacy));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(legacy));
        Assert.Equal(2, Directory.GetFiles(f.Out).Length);
    }

    [Fact]
    public void FileRewrittenDuringRead_IsNotQueuedUntilStable()
    {
        var mutated = false;
        using var f = new Fixture(afterHash: path =>
        {
            if (mutated)
                return;
            mutated = true;
            // Simulate 1С overwriting task.csv while Bridge is hashing it.
            File.AppendAllText(path, "DOC-99;DEMO-SER-002;Демо;1;2;1\n");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-5));
        });

        f.WriteTask("task_DOC-42_20261201-120000.csv", DocTask);

        Assert.Empty(f.Store.GetTasks());

        var task = Assert.Single(f.Store.GetTasks());
        Assert.Equal("DOC-42", task.Doc);
        Assert.Equal(new FileInfo(Path.Combine(f.In, "task_DOC-42_20261201-120000.csv")).Length, task.Size);
    }

    [Fact]
    public void StableFile_IsQueuedOnce()
    {
        using var f = new Fixture();
        f.WriteTask("task_DOC-42_20261201-120000.csv", DocTask);

        var first = Assert.Single(f.Store.GetTasks());
        var second = Assert.Single(f.Store.GetTasks());

        Assert.Equal(first.Id, second.Id);
    }
}
