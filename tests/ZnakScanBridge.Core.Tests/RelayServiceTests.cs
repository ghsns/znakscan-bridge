using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class RelayServiceTests
{
    [Fact]
    public async Task Create_Join_SendTask_ReceiveResult_And_Ack()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        config.Load();
        config.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelayUrl = "https://relay.test";
        });

        var cfg = config.Current;
        var tasks = new TaskStore(
            cfg.InDir, cfg.OutDir, cfg.ProcessedDir, temp.Combine("state.json"),
            new TaskStoreOptions { StableAge = TimeSpan.Zero });
        using var log = new BridgeLog(temp.Combine("logs"));
        var ops = new OperationLog();
        var fake = new FakeRelayClient();
        using var relay = new RelayService(
            config, tasks, log, ops, temp.Combine("relay-state.json"), _ => fake);

        var session = await relay.EnsureSessionAsync(force: false);
        Assert.Equal(32, session.Sid.Length);
        Assert.Equal($"v2.{session.Sid}.", session.Token[..(session.Sid.Length + 4)]);
        Assert.Matches("^hmac:[0-9a-f]{16,128}$", fake.LastDeviceId);
        Assert.Contains("relayDeviceSecret", File.ReadAllText(config.ConfigPath));
        Assert.Contains("\"pk\":", relay.BuildQrPayload());
        Assert.Contains(session.PublicKey, relay.BuildQrPayload());

        var taskBytes = Encoding.UTF8.GetBytes("{\"items\":[1,2,3]}");
        var taskName = "task_test.json";
        await File.WriteAllBytesAsync(Path.Combine(cfg.InDir, taskName), taskBytes);
        tasks.Refresh();
        relay.QueuePendingTasks();
        var task = Assert.Single(tasks.GetTasks());
        Assert.Equal(taskName, task.File);

        // No phone public key yet: the queue must wait.
        Assert.False(await relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Empty(fake.Posted);

        var phone = RelayCrypto.CreateKeyPair();
        fake.PeerPublicKey = phone.PublicKey;
        await relay.PollOnceAsync(CancellationToken.None);
        Assert.Equal(phone.PublicKey, relay.State.PhonePublicKey);

        Assert.True(await relay.SendNextTaskAsync(CancellationToken.None));
        var taskEnvelope = Assert.Single(fake.Posted);
        Assert.Equal("task", taskEnvelope.Type);
        Assert.Equal("bridge", taskEnvelope.From);

        var envelopeJson = JsonSerializer.Serialize(taskEnvelope, JsonDefaults.Api);
        Assert.DoesNotContain("\"filename\"", envelopeJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"name\"", envelopeJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(taskName, envelopeJson, StringComparison.Ordinal);

        var bridgeKeys = RelayCrypto.DeriveSessionKeys(
            RelayCrypto.SharedSecret(phone.PrivateKey, phone.PublicKey, session.PublicKey), session.Sid);
        var taskPlain = RelayCrypto.Decrypt(
            bridgeKeys.BridgeToPhone,
            taskEnvelope.Nonce,
            taskEnvelope.Ct,
            RelayCrypto.BuildAad(2, session.Sid, taskEnvelope.Id, taskEnvelope.Type,
                taskEnvelope.From, taskEnvelope.Ts, taskEnvelope.Size, taskEnvelope.AckOf));
        var taskPayload = JsonSerializer.Deserialize<RelayTaskPayload>(taskPlain, JsonDefaults.Api)!;
        Assert.Equal(task.Id, taskPayload.TaskId);
        Assert.Equal(taskName, taskPayload.TaskName);
        Assert.Equal(taskBytes, Convert.FromBase64String(taskPayload.DataBase64));

        // Phone sends a result inside type=result.
        var resultBytes = Encoding.UTF8.GetBytes("{\"ok\":true,\"scanned\":42}");
        var resultPayload = new RelayResultPayload
        {
            TaskId = task.Id,
            TaskName = taskName,
            Name = "result_task_test.json",
            ContentType = "application/json",
            Size = resultBytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(resultBytes)).ToLowerInvariant(),
            DataBase64 = Convert.ToBase64String(resultBytes),
        };
        var resultPlain = JsonSerializer.SerializeToUtf8Bytes(resultPayload, JsonDefaults.Api);
        var phoneKeys = RelayCrypto.DeriveSessionKeys(
            RelayCrypto.SharedSecret(phone.PrivateKey, phone.PublicKey, session.PublicKey), session.Sid);
        var resultId = RelayCrypto.NewUlid();
        var ts = RelayCrypto.Timestamp(DateTimeOffset.UtcNow);
        var resultAad = RelayCrypto.BuildAad(2, session.Sid, resultId, "result", "phone",
            ts, resultPlain.Length, null);
        var (resultNonce, resultCt) = RelayCrypto.Encrypt(phoneKeys.PhoneToBridge, resultPlain, resultAad);
        fake.Inbox.Enqueue(new RelayMessage(
            2, resultId, session.Sid, "result", "phone", ts, resultNonce, resultCt,
            resultPlain.Length, null));

        Assert.True(await relay.PollOnceAsync(CancellationToken.None));
        var saved = Assert.Single(Directory.GetFiles(cfg.OutDir, "result_task_test*.json"));
        Assert.Equal(resultBytes, await File.ReadAllBytesAsync(saved));
        Assert.Contains(fake.Posted, e => e.Type == "ack" && e.AckOf == resultId);
        Assert.Equal(PackageStatus.Done, tasks.GetTaskView(task.Id)?.Status);
    }

    [Fact]
    public async Task Poll_204_WithPeerHeader_LearnsPhoneKey_AndUnblocksSending()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        config.Load();
        config.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelayUrl = "https://relay.test";
        });

        var cfg = config.Current;
        var tasks = new TaskStore(
            cfg.InDir, cfg.OutDir, cfg.ProcessedDir, temp.Combine("state.json"),
            new TaskStoreOptions { StableAge = TimeSpan.Zero });
        using var log = new BridgeLog(temp.Combine("logs"));
        var fake = new FakeRelayClient { NoContentWithPeer = true };
        using var relay = new RelayService(
            config, tasks, log, new OperationLog(), temp.Combine("relay-state.json"), _ => fake);

        await relay.EnsureSessionAsync(force: false);
        var phone = RelayCrypto.CreateKeyPair();
        fake.PeerPublicKey = phone.PublicKey;
        Assert.True(await relay.PollOnceAsync(CancellationToken.None));
        Assert.Equal(phone.PublicKey, relay.State.PhonePublicKey);
        Assert.Equal(RelayState.Connected, relay.Status.State);

        var taskName = "task_204.json";
        await File.WriteAllTextAsync(Path.Combine(cfg.InDir, taskName), "{\"ok\":1}");
        tasks.Refresh();
        relay.QueuePendingTasks();
        Assert.True(await relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Contains(fake.Posted, e => e.Type == "task");
    }

    [Fact]
    public async Task SparsePolling_AfterIdle_WakesOnEvent()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        config.Load();
        config.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelayUrl = "https://relay.test";
        });

        var cfg = config.Current;
        var tasks = new TaskStore(
            cfg.InDir, cfg.OutDir, cfg.ProcessedDir, temp.Combine("state.json"),
            new TaskStoreOptions { StableAge = TimeSpan.Zero });
        using var log = new BridgeLog(temp.Combine("logs"));
        var fake = new FakeRelayClient();
        var policy = new RelayPollPolicy(
            TimeSpan.FromMilliseconds(150),
            TimeSpan.FromMilliseconds(700));
        using var relay = new RelayService(
            config, tasks, log, new OperationLog(), temp.Combine("relay-state.json"),
            _ => fake, pollPolicy: policy);

        await relay.EnsureSessionAsync(force: false);
        // Sparse mode only applies after the phone joined: before that the poller
        // keeps a short window so a join is noticed within seconds.
        var phone = RelayCrypto.CreateKeyPair();
        fake.PeerPublicKey = phone.PublicKey;
        Assert.True(await relay.PollOnceAsync(CancellationToken.None));
        Assert.Equal(RelayState.Connected, relay.Status.State);
        relay.Start();

        await WaitUntilAsync(() => relay.Status.Sparse, TimeSpan.FromSeconds(5));
        Assert.True(relay.Status.Sparse, "poll did not enter sparse mode");

        var atSparse = Volatile.Read(ref fake.PollCount);
        await Task.Delay(400);
        Assert.InRange(Volatile.Read(ref fake.PollCount) - atSparse, 0, 1);

        // Manual action ("Проверить сейчас") wakes the poller immediately.
        relay.Wake();
        Assert.False(relay.Status.Sparse);
        await WaitUntilAsync(() => Volatile.Read(ref fake.PollCount) > atSparse,
            TimeSpan.FromSeconds(2));

        // A new file in In also wakes it before the sparse pause expires.
        await WaitUntilAsync(() => relay.Status.Sparse, TimeSpan.FromSeconds(5));
        var beforeFile = Volatile.Read(ref fake.PollCount);
        var taskPath = Path.Combine(cfg.InDir, "task_new.json");
        await File.WriteAllTextAsync(taskPath, "{\"items\":[1]}");
        tasks.Refresh();
        await WaitUntilAsync(() => !relay.Status.Sparse, TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => Volatile.Read(ref fake.PollCount) > beforeFile,
            TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Poll_UsesShortWait_BeforeJoin_AndFullWait_After()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        config.Load();
        config.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelayUrl = "https://relay.test";
        });

        var cfg = config.Current;
        var tasks = new TaskStore(
            cfg.InDir, cfg.OutDir, cfg.ProcessedDir, temp.Combine("state.json"),
            new TaskStoreOptions { StableAge = TimeSpan.Zero });
        using var log = new BridgeLog(temp.Combine("logs"));
        var fake = new FakeRelayClient();
        using var relay = new RelayService(
            config, tasks, log, new OperationLog(), temp.Combine("relay-state.json"), _ => fake);

        await relay.EnsureSessionAsync(force: false);
        Assert.True(string.IsNullOrEmpty(relay.State.PhonePublicKey));

        // Phone not joined yet: the request must return quickly, otherwise the
        // join (reported only in the response) stays unnoticed for the whole window.
        await relay.PollOnceAsync(CancellationToken.None);
        Assert.Equal(RelayPollPolicy.Default.WaitSecondsFor(null), fake.LastWaitSeconds);
        Assert.InRange(fake.LastWaitSeconds, 1, 5);
        Assert.Equal(RelayState.WaitingPhone, relay.Status.State);
        Assert.Null(relay.Status.Sas);

        // First 204 that carries X-Peer-Pub: the key is stored and the UI immediately
        // gets Connected + SAS; the *next* poll uses the full window again.
        var phone = RelayCrypto.CreateKeyPair();
        fake.PeerPublicKey = phone.PublicKey;
        Assert.True(await relay.PollOnceAsync(CancellationToken.None));
        Assert.Equal(RelayPollPolicy.Default.WaitSecondsFor(null), fake.LastWaitSeconds);
        Assert.Equal(RelayState.Connected, relay.Status.State);
        Assert.Equal(3, relay.Status.Sas?.Length);
        Assert.Equal(
            RelayCrypto.PairSas(config.Current.RelaySessions[0].Sid,
                config.Current.RelaySessions[0].PublicKey, phone.PublicKey),
            relay.Status.Sas);

        await relay.PollOnceAsync(CancellationToken.None);
        Assert.Equal(25, fake.LastWaitSeconds);
        Assert.Equal(RelayState.Connected, relay.Status.State);
    }

    [Fact]
    public async Task BeforeJoin_ShortWait_IsUsed_EvenAfterIdle()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        config.Load();
        config.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelayUrl = "https://relay.test";
        });

        var cfg = config.Current;
        var tasks = new TaskStore(
            cfg.InDir, cfg.OutDir, cfg.ProcessedDir, temp.Combine("state.json"),
            new TaskStoreOptions { StableAge = TimeSpan.Zero });
        using var log = new BridgeLog(temp.Combine("logs"));
        var fake = new FakeRelayClient();
        // Aggressive sparse policy: without the "no phone yet" guard the poller
        // would drop into sparse mode after 50 ms and miss the join.
        var policy = new RelayPollPolicy(
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200));
        using var relay = new RelayService(
            config, tasks, log, new OperationLog(), temp.Combine("relay-state.json"),
            _ => fake, pollPolicy: policy);

        await relay.EnsureSessionAsync(force: false);
        relay.Start();
        await Task.Delay(500);

        Assert.False(relay.Status.Sparse);
        Assert.True(Volatile.Read(ref fake.PollCount) > 2, "poller stalled before join");
        Assert.InRange(fake.LastWaitSeconds, 1, 5);
        Assert.Equal(RelayState.WaitingPhone, relay.Status.State);
    }

    [Fact]
    public void PollPolicy_AdaptiveWindow_ShortOnlyForFreshQr()
    {
        var policy = RelayPollPolicy.Default;
        var window = TimeSpan.FromMinutes(3);

        Assert.Equal(4, policy.WaitSeconds(false, false, TimeSpan.FromSeconds(5), window));
        Assert.Equal(4, policy.WaitSeconds(false, false, TimeSpan.FromMinutes(2.9), window));
        Assert.Equal(25, policy.WaitSeconds(false, false, TimeSpan.FromMinutes(3), window));
        Assert.Equal(25, policy.WaitSeconds(false, false, TimeSpan.FromHours(2), window));

        // A phone that ever joined never returns to the short window.
        Assert.Equal(25, policy.WaitSeconds(true, false, TimeSpan.Zero, window));
        Assert.Equal(25, policy.WaitSeconds(false, true, TimeSpan.Zero, window));

        // Window disabled (0 minutes) means 25 s from the start.
        Assert.Equal(25, policy.WaitSeconds(false, false, TimeSpan.Zero, TimeSpan.Zero));

        // Negative clock skew is clamped to zero.
        Assert.Equal(4, policy.WaitSeconds(false, false, TimeSpan.FromSeconds(-30), window));
    }

    [Fact]
    public void TrafficMeter_CountsAllTimeHourAndMinute()
    {
        var meter = new RelayTrafficMeter();
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

        meter.Record(100, 900, t0);
        meter.Record(100, 900, t0.AddSeconds(10));
        meter.Record(100, 900, t0.AddSeconds(20));

        var now = meter.Snapshot(t0.AddSeconds(20));
        Assert.Equal(3, now.TotalRequests);
        Assert.Equal(3000, now.TotalBytes);
        Assert.Equal(3, now.HourRequests);
        Assert.Equal(3, now.MinuteRequests);

        var later = meter.Snapshot(t0.AddSeconds(120));
        Assert.Equal(0, later.MinuteRequests);
        Assert.Equal(3, later.HourRequests);
        Assert.Equal(3000, later.HourBytes);
        Assert.Equal(3, later.TotalRequests);

        var hourLater = meter.Snapshot(t0.AddHours(1).AddSeconds(120));
        Assert.Equal(0, hourLater.HourRequests);
        Assert.Equal(3, hourLater.TotalRequests);

        Assert.Equal("—", RelayTrafficText.Short(default));
        Assert.Contains("3/мин", RelayTrafficText.Short(now));
    }

    [Fact]
    public async Task Phones_ExposeTrafficCounters()
    {
        using var f = new Fixture();
        await f.JoinAsync();

        var before = f.Relay.Phones.Single().Traffic;
        await f.Relay.PollOnceAsync(CancellationToken.None);
        var after = f.Relay.Phones.Single().Traffic;

        Assert.True(after.TotalRequests > before.TotalRequests);
        Assert.True(after.TotalBytes > 0);
        Assert.True(after.MinuteRequests >= 1);
    }

    [Fact]
    public void PollPolicy_ShortWait_UntilPhoneKey_IsKnown()
    {
        var policy = RelayPollPolicy.Default;
        Assert.Equal(4, policy.WaitSecondsFor(null));
        Assert.Equal(4, policy.WaitSecondsFor("   "));
        Assert.Equal(25, policy.WaitSecondsFor("BPxyz"));

        // Custom values are clamped into the range relay accepts.
        Assert.Equal(25, (policy with { WaitingPhoneWaitSeconds = 100 }).WaitSecondsFor(null));
        Assert.Equal(1, (policy with { WaitingPhoneWaitSeconds = 0 }).WaitSecondsFor(null));
        Assert.Equal(5, (policy with { WaitingPhoneWaitSeconds = 5 }).WaitSecondsFor(null));
    }

    [Fact]
    public async Task Send_MarksPackageClaimed_AndQueueDoesNotResend()
    {
        using var f = new Fixture();
        var task = await f.JoinAndQueueTaskAsync("task_relay_claim.json");

        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));

        var view = f.Tasks.GetTaskView(task.Id)!;
        Assert.Equal(PackageStatus.Claimed, view.Status);
        Assert.StartsWith("relay:", view.ClaimedBy);
        Assert.Equal("Телефон 1 (интернет)", view.ClaimedByName);
        Assert.Null(view.ClaimExpiresAt);
        Assert.False(view.ResultReceived);
        Assert.Single(f.Fake.Posted, e => e.Type == "task");

        // Rebuilding the queue (e.g. after a config change) must not resend it.
        f.Relay.QueuePendingTasks(force: true);
        Assert.False(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Single(f.Fake.Posted, e => e.Type == "task");
    }

    [Fact]
    public async Task CrashDuringSendLease_IsReleasedOnRestart_AndPackageIsResent()
    {
        using var f = new Fixture();
        var task = await f.JoinAndQueueTaskAsync("task_relay_crash_lease.json");
        var session = f.Config.Current.RelaySessions[0];

        // Simulate a crash after claiming the send lease but before the relay POST.
        Assert.True(f.Tasks.TryClaimForRelay(task.Id, "relay:" + session.Sid,
            "Телефон 1 (интернет)", TimeSpan.FromMinutes(2)));
        Assert.Equal(PackageStatus.Claimed, f.Tasks.GetTaskView(task.Id)!.Status);
        f.Relay.Dispose();

        using var restarted = new RelayService(
            f.Config, f.Tasks, f.Log, new OperationLog(),
            f.Temp.Combine("relay-state.json"), _ => f.Fake);
        Assert.Equal(PackageStatus.Pending, f.Tasks.GetTaskView(task.Id)!.Status);

        restarted.QueuePendingTasks();
        Assert.True(await restarted.SendNextTaskAsync(CancellationToken.None));
        var posted = Assert.Single(f.Fake.Posted, e => e.Type == "task");
        var view = f.Tasks.GetTaskView(task.Id)!;
        Assert.Equal(PackageStatus.Claimed, view.Status);
        Assert.Null(view.ClaimExpiresAt);
        _ = posted;
    }

    [Fact]
    public async Task SendFailure_ReleasesSendLeaseBackToPending()
    {
        using var f = new Fixture();
        var task = await f.JoinAndQueueTaskAsync("task_relay_post_fail.json");
        f.Fake.FailPost = true;

        Assert.False(await f.Relay.SendNextTaskAsync(CancellationToken.None));

        var view = f.Tasks.GetTaskView(task.Id)!;
        Assert.Equal(PackageStatus.Pending, view.Status);
        Assert.Null(view.ClaimedBy);
        Assert.Null(view.ClaimExpiresAt);
        Assert.Empty(f.Fake.Posted);
    }

    [Fact]
    public async Task Release_AfterRelaySend_ReturnsPackageToPhone()
    {
        using var f = new Fixture();
        var task = await f.JoinAndQueueTaskAsync("task_relay_release.json");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Equal(PackageStatus.Claimed, f.Tasks.GetTaskView(task.Id)!.Status);

        var release = f.Tasks.Release(task.Id);

        Assert.Equal(ReleaseStatus.Ok, release.Status);
        Assert.Equal(PackageStatus.Pending, f.Tasks.GetTaskView(task.Id)!.Status);

        // The relay must forget it was already sent, otherwise the released package
        // would never reach the phone again.
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Equal(2, f.Fake.Posted.Count(e => e.Type == "task"));
        Assert.Equal(PackageStatus.Claimed, f.Tasks.GetTaskView(task.Id)!.Status);
    }

    [Fact]
    public async Task ResultWithTaskNameOnly_ClosesPackage_AndNamesFileResult()
    {
        using var f = new Fixture();
        var task = await f.JoinAndQueueTaskAsync("task_relay_result.json");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        var session = f.Config.Current.RelaySessions[0];

        // Phone 0.1.56 sends the task file name but no task id.
        var resultBytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
        var payload = new RelayResultPayload
        {
            TaskName = task.File,
            Name = "scan.json",
            ContentType = "application/json",
            Size = resultBytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(resultBytes)).ToLowerInvariant(),
            DataBase64 = Convert.ToBase64String(resultBytes),
        };
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api);
        var keys = RelayCrypto.DeriveSessionKeys(
            RelayCrypto.SharedSecret(f.Phone.PrivateKey, f.Phone.PublicKey, session.PublicKey), session.Sid);

        var resultId = RelayCrypto.NewUlid();
        var ts = RelayCrypto.Timestamp(DateTimeOffset.UtcNow);
        var aad = RelayCrypto.BuildAad(2, session.Sid, resultId, "result", "phone", ts, plain.Length, null);
        var (nonce, ct) = RelayCrypto.Encrypt(keys.PhoneToBridge, plain, aad);
        f.Fake.Inbox.Enqueue(new RelayMessage(
            2, resultId, session.Sid, "result", "phone", ts, nonce, ct, plain.Length, null));

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Single(Directory.GetFiles(f.OutDir, "result_task_relay_result*.json"));
        Assert.Equal(PackageStatus.Done, f.Tasks.GetTaskView(task.Id)!.Status);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == resultId);
        Assert.Empty(f.Tasks.GetTasks(PackageStatus.Pending));
        Assert.Empty(f.Relay.State.Queue);
    }

    [Fact]
    public async Task ProgressLicense_IsStoredAcked_AndDoesNotChangeConnection()
    {
        using var f = new Fixture();
        await f.JoinAndQueueTaskAsync("task_license.json");
        Assert.Equal(RelayState.Connected, f.Relay.Status.State);

        var json =
            "{\"kind\":\"license\",\"tier\":\"active\",\"source\":\"rustore\",\"plan\":\"pro\"," +
            "\"expires_at\":\"2027-03-12T00:00:00Z\",\"grace_until\":null," +
            "\"checked_at\":\"2026-12-02T05:00:00Z\"}";
        var message = f.PhoneMessage(RelayLicense.ProgressType, Encoding.UTF8.GetBytes(json));
        f.Fake.Inbox.Enqueue(message);

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        var license = f.Relay.Status.License;
        Assert.NotNull(license);
        Assert.Equal("active", license!.Tier);
        Assert.Equal("pro", license.Plan);
        Assert.True(license.ReceivedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Equal("active", f.Relay.State.License!.Tier);

        // Ack/processed bookkeeping works exactly like for results.
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == message.Id);
        Assert.Contains(message.Id, f.Relay.State.Processed);
        Assert.DoesNotContain(message.Id, f.Relay.State.PendingAcks);

        // Information only: the connection state is untouched.
        Assert.Equal(RelayState.Connected, f.Relay.Status.State);
        Assert.Equal("Подключено", f.Relay.Status.Detail);
    }

    [Fact]
    public async Task ProgressUnknownKind_And_BrokenJson_AreIgnoredButAcked()
    {
        using var f = new Fixture();
        await f.JoinAndQueueTaskAsync("task_license_unknown.json");

        var unknown = f.PhoneMessage(RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes("{\"kind\":\"sync\",\"state\":\"whatever\"}"));
        var broken = f.PhoneMessage(RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes("not a json"));
        f.Fake.Inbox.Enqueue(unknown);
        f.Fake.Inbox.Enqueue(broken);

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Null(f.Relay.Status.License);
        Assert.Null(f.Relay.State.License);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == unknown.Id);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == broken.Id);
        Assert.Equal(RelayState.Connected, f.Relay.Status.State);
    }

    [Fact]
    public async Task CollectRequest_IsSentAsMeta_AndPhoneCanReleaseIt()
    {
        using var f = new Fixture();
        await f.JoinAsync();
        var collect = await f.QueueFileAsync("collect_pickup.csv",
            "# request;УПД-77\n# title;Приёмка 02.12\n");
        Assert.Equal(TaskKind.Collect, collect.Kind);

        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));

        var envelope = f.Fake.Posted.Last(e => e.Type == "task");
        var payload = JsonSerializer.Deserialize<RelayTaskPayload>(f.Decrypt(envelope), JsonDefaults.Api)!;
        Assert.Equal(TaskKind.Collect, payload.Kind);
        Assert.Equal("УПД-77", payload.RequestId);
        Assert.Equal("Приёмка 02.12", payload.Title);
        Assert.Equal(collect.File, payload.TaskName);
        Assert.Equal("", payload.DataBase64);
        Assert.Equal(0, payload.Size);

        // The phone frees the package: it goes back to the pool, nothing is closed.
        var release = f.PhoneMessage(RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes($"{{\"kind\":\"release\",\"task_id\":\"{collect.Id}\"}}"));
        f.Fake.Inbox.Enqueue(release);

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));
        Assert.Equal(PackageStatus.Pending, f.Tasks.GetTaskView(collect.Id)!.Status);
        Assert.False(f.Tasks.GetTaskView(collect.Id)!.ResultReceived);
        Assert.Contains(release.Id, f.Relay.State.Processed);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == release.Id);
    }

    [Fact]
    public async Task CollectResult_IsSavedAsResultCollect_AndClosesPackage()
    {
        using var f = new Fixture();
        await f.JoinAsync();
        var collect = await f.QueueFileAsync("collect_pickup.csv",
            "# request;УПД-78\n# title;Отгрузка\n");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));

        var csv = "code,gtin,serial,status,scanned_at\n" +
                  "4600000000001,1234567890123,SN1,ok,2026-12-02T10:00:00Z\n" +
                  "4600000000002,1234567890124,SN2,ok,2026-12-02T10:00:05Z\n";
        var bytes = Encoding.UTF8.GetBytes(csv);
        var payload = new RelayResultPayload
        {
            TaskName = collect.File,
            RequestId = "УПД-78",
            Name = "collect.csv",
            ContentType = "text/csv",
            Size = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            DataBase64 = Convert.ToBase64String(bytes),
        };

        var message = f.PhoneMessage("result",
            JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api));
        f.Fake.Inbox.Enqueue(message);

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        var saved = Assert.Single(Directory.GetFiles(f.OutDir, "result_collect_*.csv"));
        Assert.StartsWith("result_collect_УПД-78_", Path.GetFileName(saved));
        var text = await File.ReadAllTextAsync(saved);
        Assert.Contains("code,gtin,serial,status,scanned_at", text);
        Assert.Contains("4600000000001", text);
        Assert.Contains("# task;", text);
        Assert.Equal(PackageStatus.Done, f.Tasks.GetTaskView(collect.Id)!.Status);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == message.Id);
    }

    [Fact]
    public async Task HugeDeclaredResult_IsIgnored_WithoutWritingOut()
    {
        using var f = new Fixture();
        await f.JoinAsync();
        var session = f.Config.Current.RelaySessions[0];
        var id = RelayCrypto.NewUlid();
        var ts = RelayCrypto.Timestamp(DateTimeOffset.UtcNow);
        var message = new RelayMessage(2, id, session.Sid, "result", "phone", ts,
            "nonce", "ct", RelayCrypto.MaxPlainBytes + 1, null);
        f.Fake.Inbox.Enqueue(message);

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Empty(Directory.GetFiles(f.OutDir));
        Assert.Contains(id, f.Relay.State.Processed);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == id);
    }

    [Fact]
    public async Task MalformedResult_NonBase64_IsSkippedAckedAndCursorAdvances()
    {
        using var f = new Fixture();
        await f.JoinAsync();
        var session = f.Config.Current.RelaySessions[0];
        var badId = RelayCrypto.NewUlid();
        var ts = RelayCrypto.Timestamp(DateTimeOffset.UtcNow);
        var malformed = new RelayMessage(2, badId, session.Sid, "result", "phone", ts,
            "!!!not-base64!!!", "!!!not-base64!!!", 100, null);
        f.Fake.Inbox.Enqueue(malformed);
        // A valid progress message after the malformed one must still be handled.
        var progress = f.PhoneMessage(RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes("{\"kind\":\"sync\"}"));
        f.Fake.Inbox.Enqueue(progress);

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Contains(badId, f.Relay.State.Processed);
        Assert.Contains(progress.Id, f.Relay.State.Processed);
        Assert.Equal(progress.Id, f.Relay.State.After);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == badId);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == progress.Id);
    }

    [Fact]
    public async Task MalformedResult_InvalidJson_IsSkippedAcked()
    {
        using var f = new Fixture();
        await f.JoinAsync();
        var message = f.PhoneMessage("result", Encoding.UTF8.GetBytes("definitely not json"));
        f.Fake.Inbox.Enqueue(message);

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Contains(message.Id, f.Relay.State.Processed);
        Assert.Equal(message.Id, f.Relay.State.After);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == message.Id);
        Assert.Empty(Directory.GetFiles(f.OutDir));
    }

    [Fact]
    public async Task InvalidPeerPublicKey_IsIgnoredAndDoesNotWedgePoll()
    {
        using var f = new Fixture();
        await f.JoinAsync();
        var original = f.Relay.State.PhonePublicKey;
        f.Fake.PeerPublicKey = "not-a-valid-p256-key";

        Assert.False(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Equal(original, f.Relay.State.PhonePublicKey);
        Assert.NotEqual(default, f.Relay.State.PhonePublicKey);
        var lastSuccess = f.Relay.Phones.Single().Status;
        Assert.Equal(RelayState.Connected, lastSuccess.State);
    }

    [Fact]
    public async Task ProgressPresence_SetsPhoneName_AndRenamesActiveClaim()
    {
        using var f = new Fixture();
        var task = await f.JoinAndQueueTaskAsync("task_relay_presence_name.json");
        Assert.Equal("Телефон 1", f.Relay.Phones.Single().Name);

        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Equal("Телефон 1 (интернет)", f.Tasks.GetTaskView(task.Id)!.ClaimedByName);

        // Android 0.3.3: имя задано в «Связь с ПК» и приходит внутри E2E-payload.
        var presence = f.PhoneMessage(RelayLicense.ProgressType, Encoding.UTF8.GetBytes(
            "{\"kind\":\"presence\",\"device_name\":\"Приёмка Иван\"}"));
        f.Fake.Inbox.Enqueue(presence);

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Equal("Приёмка Иван", f.Relay.Phones.Single().Name);
        Assert.Equal("Приёмка Иван", f.Relay.State.PhoneDisplayName);
        Assert.Equal("Приёмка Иван (интернет)", f.Tasks.GetTaskView(task.Id)!.ClaimedByName);
        Assert.Single(f.Config.Current.RelaySessions);
        Assert.Contains(presence.Id, f.Relay.State.Processed);
        Assert.Contains(f.Fake.Posted, e => e.Type == "ack" && e.AckOf == presence.Id);
        Assert.Equal(RelayState.Connected, f.Relay.Status.State);
    }

    [Fact]
    public async Task ProgressPresence_NameChange_KeepsSession_AndPersists_BlankKeepsOld()
    {
        using var f = new Fixture();
        await f.JoinAsync();
        var sid = f.Relay.Phones.Single().Sid;

        f.Fake.Inbox.Enqueue(f.PhoneMessage(RelayLicense.ProgressType, Encoding.UTF8.GetBytes(
            "{\"kind\":\"presence\",\"device_name\":\"Приёмка Анна\"}")));
        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));
        Assert.Equal("Приёмка Анна", f.Relay.Phones.Single().Name);

        f.Fake.Inbox.Enqueue(f.PhoneMessage(RelayLicense.ProgressType, Encoding.UTF8.GetBytes(
            "{\"kind\":\"presence\",\"device_name\":\"Отгрузка Олег\"}")));
        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Single(f.Config.Current.RelaySessions);
        Assert.Equal(sid, f.Relay.Phones.Single().Sid);
        Assert.Equal("Отгрузка Олег", f.Relay.Phones.Single().Name);
        Assert.Equal("Отгрузка Олег", f.Relay.State.PhoneDisplayName);
        Assert.Equal("Отгрузка Олег",
            new RelayStateFile(f.Temp.Combine("relay-state.json")).ForSession(sid).Current.PhoneDisplayName);

        // Пустое имя и старые сообщения без поля не должны стирать известное имя.
        f.Fake.Inbox.Enqueue(f.PhoneMessage(RelayLicense.ProgressType, Encoding.UTF8.GetBytes(
            "{\"kind\":\"presence\",\"device_name\":\"   \"}")));
        f.Fake.Inbox.Enqueue(f.PhoneMessage(RelayLicense.ProgressType, Encoding.UTF8.GetBytes(
            "{\"kind\":\"pause\"}")));
        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));
        Assert.Equal("Отгрузка Олег", f.Relay.Phones.Single().Name);
        Assert.True(f.Relay.State.Paused);
    }

    [Fact]
    public async Task ResultWithDeviceName_UsesItForResultBy_AndNextClaim()
    {
        using var f = new Fixture();
        var task = await f.JoinAndQueueTaskAsync("task_relay_named_result.json");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));

        var resultBytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
        var payload = new RelayResultPayload
        {
            TaskId = task.Id,
            TaskName = task.File,
            Name = "result.json",
            ContentType = "application/json",
            Size = resultBytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(resultBytes)).ToLowerInvariant(),
            DataBase64 = Convert.ToBase64String(resultBytes),
            DeviceName = "Приёмка Мария",
        };
        f.Fake.Inbox.Enqueue(f.PhoneMessage("result",
            JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api)));

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        var view = f.Tasks.GetTaskView(task.Id)!;
        Assert.Equal("Приёмка Мария", view.ResultByName);
        Assert.Equal("Приёмка Мария (интернет)", view.ClaimedByName);
        Assert.Equal("Приёмка Мария", f.Relay.Phones.Single().Name);

        var next = await f.QueueFileAsync("task_relay_named_next.json", "{\"items\":[2]}");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Equal("Приёмка Мария (интернет)", f.Tasks.GetTaskView(next.Id)!.ClaimedByName);
    }

    [Fact]
    public async Task MessagesWithoutDeviceName_KeepSessionLabel_ForOldAndroids()
    {
        using var f = new Fixture();
        var task = await f.JoinAndQueueTaskAsync("task_relay_old_client.json");
        Assert.Equal("Телефон 1", f.Relay.Phones.Single().Name);
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Equal("Телефон 1 (интернет)", f.Tasks.GetTaskView(task.Id)!.ClaimedByName);

        var resultBytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
        var payload = new RelayResultPayload
        {
            TaskId = task.Id,
            TaskName = task.File,
            Name = "result.json",
            ContentType = "application/json",
            Size = resultBytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(resultBytes)).ToLowerInvariant(),
            DataBase64 = Convert.ToBase64String(resultBytes),
        };
        f.Fake.Inbox.Enqueue(f.PhoneMessage("result",
            JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api)));
        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        Assert.Equal("Телефон 1", f.Relay.Phones.Single().Name);
        var view = f.Tasks.GetTaskView(task.Id)!;
        Assert.Equal("Телефон 1", view.ResultByName);
        Assert.Equal("Телефон 1 (интернет)", view.ClaimedByName);
    }

    [Fact]
    public async Task ProgressPresence_SanitizesName_AndLimitsTo64Chars()
    {
        using var f = new Fixture();
        await f.JoinAsync();
        var raw = "  " + new string('И', 70) + "\u0001  ";
        var json = JsonSerializer.SerializeToUtf8Bytes(
            new Dictionary<string, object?> { ["kind"] = "presence", ["device_name"] = raw },
            JsonDefaults.Api);
        f.Fake.Inbox.Enqueue(f.PhoneMessage(RelayLicense.ProgressType, json));

        Assert.True(await f.Relay.PollOnceAsync(CancellationToken.None));

        var expected = new string('И', 64);
        Assert.Equal(expected, f.Relay.Phones.Single().Name);
        Assert.Equal(expected, f.Relay.State.PhoneDisplayName);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }

        Assert.True(condition(), $"condition was not met within {timeout.TotalSeconds:0.#} s");
    }

    [Fact]
    public void Backoff_Grows_And_Caps()
    {
        var d0 = RelayBackoff.Delay(0, new Random(1));
        var d2 = RelayBackoff.Delay(2, new Random(1));
        var d99 = RelayBackoff.Delay(99, new Random(1));
        Assert.InRange(d0.TotalSeconds, 2.0, 2.4);
        Assert.InRange(d2.TotalSeconds, 15.0, 18.0);
        Assert.InRange(d99.TotalSeconds, 300.0, 360.0);

        var retry = RelayBackoff.ForApiError(
            new RelayApiException(429, "rate_limited", "busy", retryAfter: 77), 0);
        Assert.Equal(77, retry.TotalSeconds);
    }

    /// <summary>Relay service with a fake relay client, a phone that already joined and queued packages.</summary>
    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Config = new ConfigStore(Temp.Combine("config.json"), Temp.Path);
            Config.Load();
            Config.Update(c =>
            {
                c.RelayEnabled = true;
                c.RelayUrl = "https://relay.test";
            });

            var cfg = Config.Current;
            InDir = cfg.InDir;
            OutDir = cfg.OutDir;
            Tasks = new TaskStore(
                cfg.InDir, cfg.OutDir, cfg.ProcessedDir, Temp.Combine("state.json"),
                new TaskStoreOptions { StableAge = TimeSpan.Zero });
            Log = new BridgeLog(Temp.Combine("logs"));
            Fake = new FakeRelayClient();
            Relay = new RelayService(
                Config, Tasks, Log, new OperationLog(), Temp.Combine("relay-state.json"), _ => Fake);
        }

        public TempDir Temp { get; } = new();
        public ConfigStore Config { get; }
        public TaskStore Tasks { get; }
        public BridgeLog Log { get; }
        public FakeRelayClient Fake { get; }
        public RelayService Relay { get; }
        public string InDir { get; }
        public string OutDir { get; }
        public RelayCrypto.KeyPair Phone { get; private set; } = null!;

        /// <summary>Creates a session, learns the phone key (no tasks queued).</summary>
        public async Task JoinAsync()
        {
            await Relay.EnsureSessionAsync(force: false);
            Phone = RelayCrypto.CreateKeyPair();
            Fake.PeerPublicKey = Phone.PublicKey;
            await Relay.PollOnceAsync(CancellationToken.None);
        }

        /// <summary>Creates a session, learns the phone key and puts one task file in the queue.</summary>
        public async Task<PackageView> JoinAndQueueTaskAsync(string fileName)
        {
            await JoinAsync();
            return await QueueFileAsync(fileName, "{\"items\":[1]}");
        }

        public async Task<PackageView> QueueFileAsync(string fileName, string content)
        {
            await File.WriteAllTextAsync(Path.Combine(InDir, fileName), content);
            Tasks.Refresh();
            Relay.QueuePendingTasks();
            return Tasks.GetTasks(PackageStatus.Pending).Single(t => t.File == fileName);
        }

        /// <summary>Decrypts a bridge→phone envelope with the fake phone key.</summary>
        public byte[] Decrypt(RelayEnvelope envelope)
        {
            var session = Config.Current.RelaySessions[0];
            var keys = RelayCrypto.DeriveSessionKeys(
                RelayCrypto.SharedSecret(Phone.PrivateKey, Phone.PublicKey, session.PublicKey), session.Sid);
            return RelayCrypto.Decrypt(
                keys.BridgeToPhone, envelope.Nonce, envelope.Ct,
                RelayCrypto.BuildAad(2, session.Sid, envelope.Id, envelope.Type, envelope.From,
                    envelope.Ts, envelope.Size, envelope.AckOf));
        }

        /// <summary>Encrypts a phone→bridge message the same way the Android client does.</summary>
        public RelayMessage PhoneMessage(string type, byte[] plain)
        {
            var session = Config.Current.RelaySessions[0]
                ?? throw new InvalidOperationException("session is not created");
            var keys = RelayCrypto.DeriveSessionKeys(
                RelayCrypto.SharedSecret(Phone.PrivateKey, Phone.PublicKey, session.PublicKey), session.Sid);
            var id = RelayCrypto.NewUlid();
            var ts = RelayCrypto.Timestamp(DateTimeOffset.UtcNow);
            var aad = RelayCrypto.BuildAad(2, session.Sid, id, type, "phone", ts, plain.Length, null);
            var (nonce, ct) = RelayCrypto.Encrypt(keys.PhoneToBridge, plain, aad);
            return new RelayMessage(2, id, session.Sid, type, "phone", ts, nonce, ct, plain.Length, null);
        }

        public void Dispose()
        {
            Relay.Dispose();
            Log.Dispose();
            Temp.Dispose();
        }
    }

    private sealed class FakeRelayClient : IRelayClient
    {
        public string? PeerPublicKey { get; set; }
        public bool NoContentWithPeer { get; set; }
        public bool FailPost { get; set; }
        public List<RelayEnvelope> Posted { get; } = new();
        public Queue<RelayMessage> Inbox { get; } = new();
        public RelayCreatedSession? Created { get; private set; }
        public int PollCount;
        public int LastWaitSeconds;

        public string? LastDeviceId { get; private set; }

        public Task<RelayCreatedSession> CreateSessionAsync(
            string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null)
        {
            LastDeviceId = deviceId;
            var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var token = $"v2.{sid}.{new string('B', 43)}";
            Created = new RelayCreatedSession(
                sid,
                token,
                "K7M2Q9XA",
                RelayCrypto.CodeSas(bridgePublicKey),
                RelayCrypto.Fingerprint(bridgePublicKey),
                DateTimeOffset.UtcNow.AddDays(30),
                label);
            return Task.FromResult(Created);
        }

        public Task<RelayPollResult> GetMessagesAsync(
            string sid, string token, string? after, int waitSeconds, CancellationToken ct)
        {
            Interlocked.Increment(ref PollCount);
            LastWaitSeconds = waitSeconds;
            if (Inbox.Count == 0)
                return Task.FromResult(new RelayPollResult(NoContentWithPeer, after, PeerPublicKey,
                    Array.Empty<RelayMessage>(), false, null));

            var messages = Inbox.ToArray();
            Inbox.Clear();
            return Task.FromResult(new RelayPollResult(
                false, messages[^1].Id, PeerPublicKey, messages, false, null));
        }

        public Task PostMessageAsync(string sid, string token, RelayEnvelope envelope, CancellationToken ct)
        {
            if (FailPost)
                return Task.FromException(new IOException("send failed"));
            Posted.Add(envelope);
            return Task.CompletedTask;
        }

        public Task DeleteSessionAsync(string sid, string token, CancellationToken ct) => Task.CompletedTask;
    }
}
