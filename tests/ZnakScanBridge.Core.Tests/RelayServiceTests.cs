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

    private sealed class FakeRelayClient : IRelayClient
    {
        public string? PeerPublicKey { get; set; }
        public bool NoContentWithPeer { get; set; }
        public List<RelayEnvelope> Posted { get; } = new();
        public Queue<RelayMessage> Inbox { get; } = new();
        public RelayCreatedSession? Created { get; private set; }
        public int PollCount;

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
            Posted.Add(envelope);
            return Task.CompletedTask;
        }

        public Task DeleteSessionAsync(string sid, string token, CancellationToken ct) => Task.CompletedTask;
    }
}
