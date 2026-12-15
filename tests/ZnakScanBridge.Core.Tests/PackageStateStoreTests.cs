using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class PackageStateStoreTests
{
    private static PackageState State(string id, string status = PackageStatus.Pending) => new()
    {
        Id = id,
        FileName = $"task_{id}.csv",
        Size = 10,
        Sha256 = new string('a', 64),
        CreatedAt = DateTimeOffset.UtcNow,
        FirstSeenAt = DateTimeOffset.UtcNow,
        Status = status,
    };

    [Fact]
    public void Dispose_FlushesDirtyState()
    {
        using var temp = new TempDir();
        var path = temp.Combine("state.json");
        var store = new PackageStateStore(path);
        store.Put(State("pkg_1"));
        Assert.False(File.Exists(path));

        store.Dispose();

        Assert.True(File.Exists(path));
        var reloaded = new PackageStateStore(path);
        Assert.Equal("pkg_1", reloaded.Get("pkg_1")?.Id);
        reloaded.Dispose();
    }

    [Fact]
    public void SaveFailure_RollsBackInMemoryState_AndThrows()
    {
        using var temp = new TempDir();
        var path = temp.Combine("state.json");
        var seed = new PackageStateStore(path);
        seed.Put(State("pkg_1"));
        seed.Dispose();

        var store = new PackageStateStore(path);
        var current = store.Get("pkg_1")!;
        current.Status = PackageStatus.Claimed;
        current.ClaimedBy = "phone-A";
        store.Put(current);

        IOException failure;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failure = Assert.Throws<PackageStateSaveException>(() => store.SaveIfDirty());
        }

        Assert.Contains("state.json", failure.Message);
        Assert.NotNull(store.LastSaveError);
        var rolledBack = store.Get("pkg_1")!;
        Assert.Equal(PackageStatus.Pending, rolledBack.Status);
        Assert.Null(rolledBack.ClaimedBy);
        store.Dispose();
    }
}

public sealed class TaskStoreSaveFailureTests
{
    private sealed class Setup : IDisposable
    {
        public Setup()
        {
            In = Temp.Combine("In");
            Out = Temp.Combine("Out");
            Processed = Temp.Combine("Processed");
            Directory.CreateDirectory(In);
            Directory.CreateDirectory(Out);
            Directory.CreateDirectory(Processed);
            StatePath = Temp.Combine("state.json");
            Store = new TaskStore(In, Out, Processed, StatePath,
                new TaskStoreOptions { StableAge = TimeSpan.Zero });
            TaskPath = Path.Combine(In, "task001.csv");
            File.WriteAllText(TaskPath, "code,value\r\n123,ok\r\n");
            File.SetLastWriteTimeUtc(TaskPath, DateTime.UtcNow.AddSeconds(-2));
            Id = Store.GetTasks(PackageStatus.Pending).Single().Id;
            Assert.True(File.Exists(StatePath));
        }

        public TempDir Temp { get; } = new();
        public string In { get; }
        public string Out { get; }
        public string Processed { get; }
        public string StatePath { get; }
        public string TaskPath { get; }
        public TaskStore Store { get; }
        public string Id { get; }

        public IDisposable LockState() =>
            new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        public void Dispose()
        {
            Store.Dispose();
            Temp.Dispose();
        }
    }

    [Fact]
    public void Claim_StateSaveFailure_ReturnsErrorAndRollsBack()
    {
        using var s = new Setup();
        using (s.LockState())
        {
            var outcome = s.Store.Claim(s.Id, "phone-A", "A");
            Assert.Equal(ClaimStatus.Error, outcome.Status);
            Assert.False(string.IsNullOrWhiteSpace(outcome.Message));
        }

        var view = s.Store.GetTaskView(s.Id)!;
        Assert.Equal(PackageStatus.Pending, view.Status);
        Assert.Null(view.ClaimedBy);
        Assert.Equal(ClaimStatus.Ok, s.Store.Claim(s.Id, "phone-A", "A").Status);
    }

    [Fact]
    public void SaveResult_StateSaveFailure_ReturnsErrorAndRemovesWrittenFile()
    {
        using var s = new Setup();
        byte[] data = System.Text.Encoding.UTF8.GetBytes("a,b\r\n1,2\r\n");
        using (s.LockState())
        {
            var outcome = s.Store.SaveResult(s.Id, null, data, "result.csv", "text/csv", "phone-A", "A");
            Assert.Equal(ResultStatus.Error, outcome.Status);
        }

        Assert.Empty(Directory.GetFiles(s.Out));
        var view = s.Store.GetTaskView(s.Id)!;
        Assert.Equal(PackageStatus.Pending, view.Status);
        Assert.False(view.ResultReceived);
        Assert.Equal(ResultStatus.Ok,
            s.Store.SaveResult(s.Id, null, data, "result.csv", "text/csv", "phone-A", "A").Status);
    }

    [Fact]
    public void TryClaimForRelay_StateSaveFailure_ReturnsFalseAndRollsBack()
    {
        using var s = new Setup();
        using (s.LockState())
        {
            Assert.False(s.Store.TryClaimForRelay(s.Id, "relay:sid", "Телефон", TimeSpan.FromMinutes(2)));
        }

        var view = s.Store.GetTaskView(s.Id)!;
        Assert.Equal(PackageStatus.Pending, view.Status);
        Assert.Null(view.ClaimedBy);
        Assert.Null(view.ClaimExpiresAt);
    }

    [Fact]
    public void Ack_StateSaveFailure_RollsBackMovedFileAndClaim()
    {
        using var s = new Setup();
        Assert.Equal(ClaimStatus.Ok, s.Store.Claim(s.Id, "phone-A", "A").Status);
        using (s.LockState())
        {
            var outcome = s.Store.Ack(s.Id, owner: "phone-A");
            Assert.Equal(AckStatus.Error, outcome.Status);
        }

        Assert.True(File.Exists(s.TaskPath), "task file must be moved back to In after failed state save");
        Assert.Empty(Directory.GetFiles(s.Processed));
        var view = s.Store.GetTaskView(s.Id)!;
        Assert.Equal(PackageStatus.Claimed, view.Status);
        Assert.Equal("phone-A", view.ClaimedBy);

        var retry = s.Store.Ack(s.Id, owner: "phone-A");
        Assert.Equal(AckStatus.Ok, retry.Status);
        Assert.False(File.Exists(s.TaskPath));
        Assert.Single(Directory.GetFiles(s.Processed));
    }
}
