using System.Diagnostics;
using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class TaskStoreTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture(TimeSpan? claimTtl = null, bool deleteAfterProcess = false)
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
                    ClaimTtl = claimTtl ?? TimeSpan.FromMinutes(10),
                },
                Clock);
            if (deleteAfterProcess)
                Store.Configure(In, Out, Processed, true);
        }

        public TempDir Temp { get; } = new();
        public TestClock Clock { get; } = new();
        public TaskStore Store { get; }
        public string In { get; }
        public string Out { get; }
        public string Processed { get; }

        public string WriteTask(string name, string content = "code,value\r\n123,ok\r\n", DateTime? lastWriteUtc = null)
        {
            var path = Path.Combine(In, name);
            File.WriteAllText(path, content, new UTF8Encoding(false));
            var mtime = lastWriteUtc ?? Clock.UtcNow.AddSeconds(-2).UtcDateTime;
            File.SetLastWriteTimeUtc(path, mtime);
            return path;
        }

        public void Dispose() => Temp.Dispose();
    }

    [Fact]
    public void Refresh_FindsTaskAndComputesSha()
    {
        using var f = new Fixture();
        var content = "code,value\r\n777,ok\r\n";
        f.WriteTask("task001.csv", content);

        var task = Assert.Single(f.Store.GetTasks(PackageStatus.Pending));

        Assert.Equal("task001.csv", task.File);
        Assert.Equal(TestFiles.Sha256Hex(content), task.Sha256);
        Assert.Equal(Encoding.UTF8.GetByteCount(content), task.Size);
        Assert.Equal(PackageStatus.Pending, task.Status);
        Assert.False(task.ResultReceived);
        Assert.StartsWith("pkg_", task.Id);
    }

    [Fact]
    public void OnlyTaskFilesAreQueued()
    {
        using var f = new Fixture();
        f.WriteTask("task001.csv");
        f.WriteTask("other.csv");
        f.WriteTask("task002.txt");
        File.WriteAllText(Path.Combine(f.In, "~$task003.csv"), "lock");
        File.WriteAllText(Path.Combine(f.In, ".hidden.csv"), "hidden");
        File.WriteAllText(Path.Combine(f.In, "download.csv.part"), "partial");
        File.WriteAllText(Path.Combine(f.In, "thumbs.db"), "junk");
        File.WriteAllText(Path.Combine(f.In, "notes"), "no extension");

        var tasks = f.Store.GetTasks();

        Assert.Single(tasks);
        Assert.Equal("task001.csv", tasks[0].File);
    }

    [Fact]
    public void Claim_SecondDeviceRejected_FirstCanRenew()
    {
        using var f = new Fixture();
        f.WriteTask("task001.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;

        var first = f.Store.Claim(id, "phone-A");
        Assert.Equal(ClaimStatus.Ok, first.Status);
        Assert.Equal("phone-A", first.Task!.ClaimedBy);
        Assert.Equal(PackageStatus.Claimed, first.Task.Status);
        Assert.NotNull(first.Task.ClaimExpiresAt);

        var second = f.Store.Claim(id, "phone-B");
        Assert.Equal(ClaimStatus.ClaimedByOther, second.Status);

        var renew = f.Store.Claim(id, "phone-A");
        Assert.Equal(ClaimStatus.Ok, renew.Status);
    }

    [Fact]
    public void Claim_ExpiresAfterTtl_AndTaskReturnsToPending()
    {
        using var f = new Fixture(TimeSpan.FromMinutes(10));
        f.WriteTask("task001.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;

        Assert.Equal(ClaimStatus.Ok, f.Store.Claim(id, "phone-A").Status);
        Assert.Empty(f.Store.GetTasks(PackageStatus.Pending));

        f.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        var pending = Assert.Single(f.Store.GetTasks(PackageStatus.Pending));
        Assert.Equal(id, pending.Id);
        Assert.Null(pending.ClaimedBy);
        Assert.Null(pending.ClaimedByName);
        Assert.Equal(ClaimStatus.Ok, f.Store.Claim(id, "phone-B").Status);
    }

    [Fact]
    public void Claim_StoresDeviceName()
    {
        using var f = new Fixture();
        f.WriteTask("task001.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;

        var claim = f.Store.Claim(id, "phone-A", "Приёмка Иван");

        Assert.Equal(ClaimStatus.Ok, claim.Status);
        Assert.Equal("Приёмка Иван", claim.Task!.ClaimedByName);
        Assert.Equal("Приёмка Иван", f.Store.GetTaskView(id)!.ClaimedByName);

        // Renewal without a name keeps the previously stored name.
        var renew = f.Store.Claim(id, "phone-A");
        Assert.Equal("Приёмка Иван", renew.Task!.ClaimedByName);

        // Another device after expiry must not inherit the name.
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        var pending = Assert.Single(f.Store.GetTasks(PackageStatus.Pending));
        Assert.Null(pending.ClaimedByName);
        Assert.Equal(ClaimStatus.Ok, f.Store.Claim(id, "phone-B").Status);
        Assert.Null(f.Store.GetTaskView(id)!.ClaimedByName);
    }

    [Fact]
    public void MarkSentToPhone_ClaimsWithoutTtl_AndReleaseReopens()
    {
        using var f = new Fixture();
        f.WriteTask("task010.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;

        var releasedIds = new List<string>();
        f.Store.Released += ids => releasedIds.AddRange(ids);

        Assert.True(f.Store.MarkSentToPhone(id));
        var claimed = f.Store.GetTaskView(id)!;
        Assert.Equal(PackageStatus.Claimed, claimed.Status);
        Assert.Equal(TaskStore.RelayDevice, claimed.ClaimedBy);
        Assert.Equal(TaskStore.RelayDeviceName, claimed.ClaimedByName);
        Assert.Null(claimed.ClaimExpiresAt);
        Assert.DoesNotContain(f.Store.GetTasks(PackageStatus.Pending), v => v.Id == id);

        // No TTL: a scan hours later keeps the package claimed (no silent resend).
        f.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(PackageStatus.Claimed, f.Store.GetTaskView(id)!.Status);

        var release = f.Store.Release(id);
        Assert.Equal(ReleaseStatus.Ok, release.Status);
        Assert.Equal(PackageStatus.Pending, f.Store.GetTaskView(id)!.Status);
        Assert.Contains(id, releasedIds);
    }

    [Fact]
    public void RelaySendLease_IsShortLived_ReleasedOnStartup_AndConfirmedAfterSend()
    {
        using var f = new Fixture();
        f.WriteTask("task011.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;

        Assert.True(f.Store.TryClaimForRelay(id, "relay:sid1", "Телефон 1 (интернет)",
            TimeSpan.FromMinutes(2)));
        var leased = f.Store.GetTaskView(id)!;
        Assert.Equal(PackageStatus.Claimed, leased.Status);
        Assert.NotNull(leased.ClaimExpiresAt);
        Assert.Contains("relaySendStartedAt", File.ReadAllText(f.Temp.Combine("state.json")));

        // Simulate a crash/restart while the lease is still in the future.
        var restarted = new TaskStore(f.In, f.Out, f.Processed, f.Temp.Combine("state.json"),
            new TaskStoreOptions { StableAge = TimeSpan.Zero }, f.Clock);
        Assert.Equal(PackageStatus.Claimed, restarted.GetTaskView(id)!.Status);
        Assert.Equal(1, restarted.ReconcileInterruptedRelaySends());
        var pending = restarted.GetTaskView(id)!;
        Assert.Equal(PackageStatus.Pending, pending.Status);
        Assert.Null(pending.ClaimedBy);
        Assert.Null(pending.ClaimExpiresAt);

        // A confirmed send becomes a permanent claim: no TTL, never reconciled.
        Assert.True(restarted.TryClaimForRelay(id, "relay:sid1", "Телефон 1 (интернет)",
            TimeSpan.FromMinutes(2)));
        Assert.True(restarted.ConfirmRelaySend(id, "relay:sid1"));
        Assert.Null(restarted.GetTaskView(id)!.ClaimExpiresAt);
        f.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(0, restarted.ReconcileInterruptedRelaySends());
        Assert.Equal(PackageStatus.Claimed, restarted.GetTaskView(id)!.Status);
    }

    [Fact]
    public void RelaySendLease_ExpiresByTtl_WhenNotReconciled()
    {
        using var f = new Fixture();
        f.WriteTask("task012.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;
        Assert.True(f.Store.TryClaimForRelay(id, "relay:sid2", "Телефон 2 (интернет)",
            TimeSpan.FromMinutes(2)));

        f.Clock.Advance(TimeSpan.FromMinutes(3));

        var view = f.Store.GetTaskView(id)!;
        Assert.Equal(PackageStatus.Pending, view.Status);
        Assert.Null(view.ClaimedBy);
    }

    [Fact]
    public void Release_RemovesClaim_AndAllowsAnotherDevice()
    {
        using var f = new Fixture();
        f.WriteTask("task001.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;
        f.Store.Claim(id, "phone-A", "Приёмка Иван");

        var release = f.Store.Release(id);

        Assert.Equal(ReleaseStatus.Ok, release.Status);
        Assert.Equal("Приёмка Иван / phone-A", release.PreviousClaim);
        Assert.Equal(PackageStatus.Pending, release.Task!.Status);
        Assert.Null(release.Task.ClaimedBy);
        Assert.Null(release.Task.ClaimedByName);
        Assert.Null(release.Task.ClaimExpiresAt);

        var pending = Assert.Single(f.Store.GetTasks(PackageStatus.Pending));
        Assert.Equal(id, pending.Id);
        Assert.Equal(ClaimStatus.Ok, f.Store.Claim(id, "phone-B").Status);
    }

    [Fact]
    public void Release_IsIdempotent()
    {
        using var f = new Fixture();
        f.WriteTask("task001.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;
        f.Store.Claim(id, "phone-A");

        Assert.Equal(ReleaseStatus.Ok, f.Store.Release(id).Status);
        var again = f.Store.Release(id);

        Assert.Equal(ReleaseStatus.AlreadyPending, again.Status);
        Assert.Equal(PackageStatus.Pending, again.Task!.Status);
    }

    [Fact]
    public void Release_AfterResult_IsRejected()
    {
        using var f = new Fixture();
        f.WriteTask("task001.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;
        f.Store.Claim(id, "phone-A", "Приёмка Иван");
        f.Store.SaveResult(id, null, Encoding.UTF8.GetBytes("a,b\r\n"), "r.csv", "text/csv", "phone-A");

        var release = f.Store.Release(id);

        Assert.Equal(ReleaseStatus.ResultReceived, release.Status);
        Assert.Equal(PackageStatus.Claimed, f.Store.GetTaskView(id)!.Status);
        Assert.True(f.Store.GetTaskView(id)!.ResultReceived);
        Assert.Equal(AckStatus.Ok, f.Store.Ack(id).Status);
    }

    [Fact]
    public void Release_AfterTtlExpiry_IsAlreadyPending()
    {
        using var f = new Fixture(TimeSpan.FromMinutes(10));
        f.WriteTask("task001.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;
        f.Store.Claim(id, "phone-A");

        f.Clock.Advance(TimeSpan.FromMinutes(11));

        Assert.Equal(ReleaseStatus.AlreadyPending, f.Store.Release(id).Status);
    }

    [Fact]
    public void Ack_MovesTaskToProcessed_AndNeverReoffersIt()
    {
        using var f = new Fixture();
        var path = f.WriteTask("task001.csv");
        var originalMtime = File.GetLastWriteTimeUtc(path);
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;

        var ack = f.Store.Ack(id);

        Assert.Equal(AckStatus.Ok, ack.Status);
        Assert.False(File.Exists(path));
        Assert.NotNull(ack.ProcessedPath);
        Assert.True(File.Exists(ack.ProcessedPath));
        Assert.Empty(f.Store.GetTasks());
        Assert.Equal(PackageStatus.Done, f.Store.GetTaskDetails(id)!.Task.Status);

        var again = f.Store.Ack(id);
        Assert.Equal(AckStatus.AlreadyDone, again.Status);

        // Putting the same file back (same name/size/mtime/content => same package id)
        // must not make it pending again.
        File.Copy(ack.ProcessedPath!, path);
        File.SetLastWriteTimeUtc(path, originalMtime);
        Assert.Empty(f.Store.GetTasks(PackageStatus.Pending));
        Assert.Equal(PackageStatus.Done, f.Store.GetTaskDetails(id)!.Task.Status);
    }

    [Fact]
    public void Ack_WithDeleteAfterProcess_DeletesFile()
    {
        using var f = new Fixture(deleteAfterProcess: true);
        var path = f.WriteTask("task001.csv");
        var id = f.Store.GetTasks(PackageStatus.Pending).Single().Id;

        var ack = f.Store.Ack(id);

        Assert.Equal(AckStatus.Ok, ack.Status);
        Assert.True(ack.Deleted);
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(f.Processed));
        Assert.Equal(PackageStatus.Done, f.Store.GetTaskDetails(id)!.Task.Status);
    }

    [Fact]
    public void Ack_WithoutClaim_IsAllowed()
    {
        using var f = new Fixture();
        f.WriteTask("task001.csv");
        var id = f.Store.GetTasks().Single().Id;

        Assert.Equal(AckStatus.Ok, f.Store.Ack(id).Status);
        Assert.Empty(f.Store.GetTasks());
    }

    [Fact]
    public void Result_IsBoundToTaskId_AndDoesNotTouchOtherTasks()
    {
        using var f = new Fixture();
        f.WriteTask("taskA.csv", "a");
        f.WriteTask("taskB.csv", "b");

        var tasks = f.Store.GetTasks();
        var a = tasks.Single(t => t.File == "taskA.csv");
        var b = tasks.Single(t => t.File == "taskB.csv");

        var result = f.Store.SaveResult(b.Id, null, Encoding.UTF8.GetBytes("code,result\r\n1,ok\r\n"),
            "result.csv", "text/csv", "phone-A");

        Assert.Equal(ResultStatus.Ok, result.Status);
        Assert.True(File.Exists(result.Saved!.FullPath));
        Assert.Contains("taskB", result.Saved.Name);
        Assert.Equal(b.Id, result.Saved.TaskId);

        var bAfter = f.Store.GetTaskDetails(b.Id)!;
        Assert.NotNull(bAfter.ResultReceivedAt);
        Assert.True(bAfter.Task.ResultReceived);
        Assert.Equal(PackageStatus.Claimed, bAfter.Task.Status);

        var aAfter = f.Store.GetTaskDetails(a.Id)!;
        Assert.Null(aAfter.ResultReceivedAt);
        Assert.Equal(PackageStatus.Pending, aAfter.Task.Status);
    }

    [Fact]
    public void Result_DuplicateUpload_IsIdempotent()
    {
        using var f = new Fixture();
        f.WriteTask("taskA.csv");
        var id = f.Store.GetTasks().Single().Id;
        var data = Encoding.UTF8.GetBytes("a,b\r\n");

        var first = f.Store.SaveResult(id, null, data, "r.csv", "text/csv", "phone");
        var second = f.Store.SaveResult(id, null, data, "r.csv", "text/csv", "phone");

        Assert.Equal(ResultStatus.Ok, first.Status);
        Assert.Equal(ResultStatus.Ok, second.Status);
        Assert.True(second.Saved!.Duplicate);
        Assert.Equal(first.Saved!.FullPath, second.Saved.FullPath);
        Assert.Single(f.Store.ListResults());
    }

    [Fact]
    public void Result_ForUnknownTask_NotFound()
    {
        using var f = new Fixture();
        var result = f.Store.SaveResult("pkg_missing", null, new byte[] { 1 }, "r.csv", "text/csv", "phone");
        Assert.Equal(ResultStatus.NotFound, result.Status);
    }

    [Fact]
    public void Result_AfterAck_IsConflict()
    {
        using var f = new Fixture();
        f.WriteTask("taskA.csv");
        var id = f.Store.GetTasks().Single().Id;
        Assert.Equal(AckStatus.Ok, f.Store.Ack(id).Status);

        var result = f.Store.SaveResult(id, null, Encoding.UTF8.GetBytes("x"), "r.csv", "text/csv", "phone");
        Assert.Equal(ResultStatus.Conflict, result.Status);
    }

    [Fact]
    public void Result_RejectsNonCsvJsonExtension()
    {
        using var f = new Fixture();
        f.WriteTask("taskA.csv");
        var id = f.Store.GetTasks().Single().Id;

        var result = f.Store.SaveResult(id, null, Encoding.UTF8.GetBytes("x"), "r.txt", "text/plain", "phone");
        Assert.Equal(ResultStatus.Conflict, result.Status);
    }

    [Fact]
    public void Result_Received_ClaimDoesNotExpire()
    {
        using var f = new Fixture(TimeSpan.FromMinutes(10));
        f.WriteTask("taskA.csv");
        var id = f.Store.GetTasks().Single().Id;
        f.Store.Claim(id, "phone-A");
        f.Store.SaveResult(id, null, Encoding.UTF8.GetBytes("a,b\r\n"), "r.csv", "text/csv", "phone-A");

        f.Clock.Advance(TimeSpan.FromMinutes(30));

        Assert.Empty(f.Store.GetTasks(PackageStatus.Pending));
        var claimed = Assert.Single(f.Store.GetTasks(PackageStatus.Claimed));
        Assert.True(claimed.ResultReceived);
    }

    [Fact]
    public void Claim_AfterResult_IsRejectedForAnotherDevice()
    {
        using var f = new Fixture();
        f.WriteTask("taskA.csv");
        var id = f.Store.GetTasks().Single().Id;
        Assert.Equal(ClaimStatus.Ok, f.Store.Claim(id, "phone-A").Status);
        Assert.Equal(ResultStatus.Ok,
            f.Store.SaveResult(id, null, Encoding.UTF8.GetBytes("a,b\r\n"), "r.csv", "text/csv", "phone-A").Status);

        var other = f.Store.Claim(id, "phone-B");
        Assert.Equal(ClaimStatus.ClaimedByOther, other.Status);
        Assert.Equal("phone-A", other.Task!.ClaimedBy);

        var same = f.Store.Claim(id, "phone-A");
        Assert.Equal(ClaimStatus.Ok, same.Status);
    }

    [Fact]
    public async Task WaitForClaimedOnly_ReturnsImmediately()
    {
        using var f = new Fixture();
        f.WriteTask("taskA.csv");
        var id = f.Store.GetTasks().Single().Id;
        f.Store.Claim(id, "phone-A");

        var sw = Stopwatch.StartNew();
        var tasks = await f.Store.WaitForTasksAsync(TimeSpan.FromSeconds(5), PackageStatus.Claimed, CancellationToken.None);
        sw.Stop();

        Assert.Single(tasks);
        Assert.InRange(sw.ElapsedMilliseconds, 0, 1500);
    }

    [Fact]
    public void State_PersistsAcrossInstances()
    {
        using var f = new Fixture();
        f.WriteTask("taskA.csv");
        var id = f.Store.GetTasks().Single().Id;
        f.Store.Claim(id, "phone-A");

        var second = new TaskStore(
            f.In, f.Out, f.Processed,
            f.Temp.Combine("state.json"),
            new TaskStoreOptions { StableAge = TimeSpan.Zero, ClaimTtl = TimeSpan.FromMinutes(10) },
            f.Clock);

        var tasks = second.GetTasks();
        var task = Assert.Single(tasks);
        Assert.Equal(id, task.Id);
        Assert.Equal(PackageStatus.Claimed, task.Status);
        Assert.Equal("phone-A", task.ClaimedBy);
    }

    [Fact]
    public async Task LongPoll_WakesWhenTaskArrives()
    {
        using var f = new Fixture();

        var waiter = f.Store.WaitForTasksAsync(TimeSpan.FromSeconds(10), null, CancellationToken.None);
        await Task.Delay(200);
        f.WriteTask("taskLP.csv");
        f.Store.Refresh();

        var completed = await Task.WhenAny(waiter, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(waiter, completed);

        var tasks = await waiter;
        Assert.Contains(tasks, t => t.File == "taskLP.csv");
    }

    [Fact]
    public async Task LongPoll_ReturnsEmptyOnTimeout()
    {
        using var f = new Fixture();
        var sw = Stopwatch.StartNew();

        var tasks = await f.Store.WaitForTasksAsync(TimeSpan.FromMilliseconds(300), null, CancellationToken.None);

        sw.Stop();
        Assert.Empty(tasks);
        Assert.InRange(sw.ElapsedMilliseconds, 150, 3000);
    }

    [Fact]
    public void MissingFile_BecomesMissing_AndNotListed()
    {
        using var f = new Fixture();
        var path = f.WriteTask("taskA.csv");
        var id = f.Store.GetTasks().Single().Id;

        File.Delete(path);
        f.Store.Refresh();

        var details = f.Store.GetTaskDetails(id)!;
        Assert.Equal(PackageStatus.Missing, details.Task.Status);
        Assert.Empty(f.Store.GetTasks());
    }

    [Fact]
    public void RewrittenFile_GetsNewPackage_OldOneBecomesMissing()
    {
        using var f = new Fixture();
        var path = f.WriteTask("taskRewrite.csv", "code,value\r\n111,ok\r\n");
        var first = Assert.Single(f.Store.GetTasks());

        // 1С overwrites the same name with different content and a new mtime.
        f.WriteTask("taskRewrite.csv", "code,value\r\n222,ok\r\n999,ok\r\n");
        var tasks = f.Store.GetTasks();

        var current = Assert.Single(tasks);
        Assert.NotEqual(first.Id, current.Id);
        Assert.Equal("taskRewrite.csv", current.File);
        Assert.Equal(PackageStatus.Pending, current.Status);

        var old = f.Store.GetTaskDetails(first.Id)!;
        Assert.Equal(PackageStatus.Missing, old.Task.Status);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void SaveUpload_WritesSafeNameToOut_AndRepeatedUploadCreatesNewFile()
    {
        using var f = new Fixture();
        var data = Encoding.UTF8.GetBytes("png-bytes");

        var first = f.Store.SaveUpload("../../passport 1.png", data);
        var second = f.Store.SaveUpload("../../passport 1.png", data);

        Assert.StartsWith("upload_", first.Name);
        Assert.Contains("passport_1.png", first.Name);
        Assert.DoesNotContain("..", first.Name);
        Assert.Equal(f.Out, Path.GetDirectoryName(first.FullPath));
        Assert.True(File.Exists(first.FullPath));
        Assert.Equal(data, File.ReadAllBytes(first.FullPath));
        Assert.Equal(TestFiles.Sha256Hex(data), first.Sha256);

        Assert.NotEqual(first.FullPath, second.FullPath);
        Assert.True(File.Exists(second.FullPath));
    }

    [Fact]
    public void SaveUpload_KeepsAResultNameForOneC()
    {
        using var f = new Fixture();
        var data = Encoding.UTF8.GetBytes("code;name\n0104600000000015;тест\n");

        var file = f.Store.SaveUpload("result_task040_20261130-180001.csv", data);

        Assert.Equal("result_task040_20261130-180001.csv", file.Name);
        Assert.Equal(f.Out, Path.GetDirectoryName(file.FullPath));
        Assert.True(File.Exists(file.FullPath));
        Assert.Equal(data, File.ReadAllBytes(file.FullPath));
    }

    [Fact]
    public void Configure_SwitchesFolders()
    {        using var f = new Fixture();
        f.WriteTask("taskA.csv");
        Assert.Single(f.Store.GetTasks());

        var newIn = f.Temp.Combine("In2");
        var newOut = f.Temp.Combine("Out2");
        var newProcessed = f.Temp.Combine("Processed2");
        Directory.CreateDirectory(newIn);
        f.Store.Configure(newIn, newOut, newProcessed, false);

        Assert.Empty(f.Store.GetTasks());
        File.WriteAllText(Path.Combine(newIn, "taskB.json"), "{}");
        File.SetLastWriteTimeUtc(Path.Combine(newIn, "taskB.json"), f.Clock.UtcNow.AddSeconds(-2).UtcDateTime);

        var task = Assert.Single(f.Store.GetTasks());
        Assert.Equal("taskB.json", task.File);
    }
}
