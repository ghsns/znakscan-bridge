using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>Several phones at once: independent sessions, one package — one phone.</summary>
public sealed class MultiPhoneRelayTests
{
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
            Fake = new MultiRelayClient();
            Relay = new RelayService(
                Config, Tasks, Log, new OperationLog(), Temp.Combine("relay-state.json"), _ => Fake);
        }

        public TempDir Temp { get; } = new();
        public ConfigStore Config { get; }
        public TaskStore Tasks { get; }
        public BridgeLog Log { get; }
        public MultiRelayClient Fake { get; }
        public RelayService Relay { get; }
        public string InDir { get; }
        public string OutDir { get; }

        public RelaySession Session(string sid) => Config.Current.RelaySessions.Single(s => s.Sid == sid);

        private readonly Dictionary<string, RelayCrypto.KeyPair> _phones = new(StringComparer.Ordinal);

        /// <summary>Fake relay "phone joins": learns the key and marks the session connected.</summary>
        public RelayCrypto.KeyPair Join(string sid)
        {
            var phone = RelayCrypto.CreateKeyPair();
            _phones[sid] = phone;
            Fake.For(sid).PeerPublicKey = phone.PublicKey;
            return phone;
        }

        public RelayCrypto.KeyPair Phone(string sid) => _phones[sid];

        public async Task<PackageView> QueueTaskAsync(string fileName)
        {
            await File.WriteAllTextAsync(Path.Combine(InDir, fileName), "{\"items\":[1]}");
            Tasks.Refresh();
            Relay.QueuePendingTasks();
            return Tasks.GetTasks(PackageStatus.Pending).Single(t => t.File == fileName);
        }

        public RelayTaskPayload DecryptTask(string sid, RelayCrypto.KeyPair phone, RelayEnvelope envelope)
        {
            var session = Session(sid);
            var keys = RelayCrypto.DeriveSessionKeys(
                RelayCrypto.SharedSecret(phone.PrivateKey, phone.PublicKey, session.PublicKey), session.Sid);
            var plain = RelayCrypto.Decrypt(
                keys.BridgeToPhone, envelope.Nonce, envelope.Ct,
                RelayCrypto.BuildAad(2, session.Sid, envelope.Id, envelope.Type, envelope.From,
                    envelope.Ts, envelope.Size, envelope.AckOf));
            return JsonSerializer.Deserialize<RelayTaskPayload>(plain, JsonDefaults.Api)!;
        }

        public RelayMessage PhoneMessage(string sid, RelayCrypto.KeyPair phone, string type, byte[] plain)
        {
            var session = Session(sid);
            var keys = RelayCrypto.DeriveSessionKeys(
                RelayCrypto.SharedSecret(phone.PrivateKey, phone.PublicKey, session.PublicKey), session.Sid);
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

    [Fact]
    public async Task TwoPhones_EachPackageGoesToExactlyOne_AndSecondGetsAnother()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("Касса 1");
        var b = await f.Relay.AddPhoneAsync("Касса 2");
        Assert.NotEqual(a.Sid, b.Sid);
        Assert.Equal(2, f.Config.Current.RelaySessions.Count);

        var phoneA = f.Join(a.Sid);
        var phoneB = f.Join(b.Sid);
        Assert.True(await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None));
        Assert.True(await f.Relay.PollOnceAsync(b.Sid, CancellationToken.None));

        var first = await f.QueueTaskAsync("task_multi_1.json");
        var second = await f.QueueTaskAsync("task_multi_2.json");

        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));

        var posts = f.Fake.AllTaskPosts();
        Assert.Equal(2, posts.Count);
        Assert.Equal(2, posts.Select(p => p.Sid).Distinct().Count());

        var sentIds = new List<string>();
        foreach (var (sid, envelope) in posts)
        {
            var phone = sid == a.Sid ? phoneA : phoneB;
            sentIds.Add(f.DecryptTask(sid, phone, envelope).TaskId);
        }

        Assert.Equal(2, sentIds.Distinct().Count());
        Assert.Contains(first.Id, sentIds);
        Assert.Contains(second.Id, sentIds);

        // Each package is claimed by exactly the phone that got it.
        Assert.Equal(PackageStatus.Claimed, f.Tasks.GetTaskView(first.Id)!.Status);
        Assert.Equal(PackageStatus.Claimed, f.Tasks.GetTaskView(second.Id)!.Status);
        Assert.StartsWith("relay:", f.Tasks.GetTaskView(first.Id)!.ClaimedBy);
        Assert.NotEqual(f.Tasks.GetTaskView(first.Id)!.ClaimedBy, f.Tasks.GetTaskView(second.Id)!.ClaimedBy);

        // Nothing is left free: no duplicates on a third run.
        Assert.False(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Equal(2, f.Fake.AllTaskPosts().Count);
    }

    [Fact]
    public async Task HttpTask_IsSentWithContentMetadataAndScenario()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("Приёмка");
        var phone = f.Join(a.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);

        const string content = "doc;code;qty\nDOC-HTTP;0104;1\n";
        const string file = "accept_http_1.csv";
        await File.WriteAllTextAsync(Path.Combine(f.InDir, file), content, new UTF8Encoding(false));
        var view = f.Tasks.TryRegisterHttpTaskFile(file, "REQ-HTTP-1", "Приёмка по УПД", "receiving");
        Assert.NotNull(view);

        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        var post = Assert.Single(f.Fake.AllTaskPosts());
        var payload = f.DecryptTask(post.Sid, phone, post.Envelope);

        Assert.Null(payload.Kind);
        Assert.Equal("REQ-HTTP-1", payload.RequestId);
        Assert.Equal("Приёмка по УПД", payload.Title);
        Assert.Equal("receiving", payload.Scenario);
        Assert.Equal(file, payload.TaskName);
        Assert.Equal("text/csv; charset=utf-8", payload.ContentType);

        var bytes = Convert.FromBase64String(payload.DataBase64);
        Assert.Equal(Encoding.UTF8.GetBytes(content), bytes);
        Assert.Equal(bytes.Length, payload.Size);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), payload.Sha256);
    }

    [Fact]
    public async Task ReleaseAfterClaim_ReturnsPackageToThePool()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        var b = await f.Relay.AddPhoneAsync("B");
        var phoneA = f.Join(a.Sid);
        f.Join(b.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);
        await f.Relay.PollOnceAsync(b.Sid, CancellationToken.None);

        var task = await f.QueueTaskAsync("task_release_multi.json");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Equal(PackageStatus.Claimed, f.Tasks.GetTaskView(task.Id)!.Status);

        Assert.Equal(ReleaseStatus.Ok, f.Tasks.Release(task.Id).Status);
        Assert.Equal(PackageStatus.Pending, f.Tasks.GetTaskView(task.Id)!.Status);

        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        var posts = f.Fake.AllTaskPosts();
        Assert.Equal(2, posts.Count);
        Assert.Equal(task.Id, f.DecryptTask(posts[0].Sid, f.Phone(posts[0].Sid), posts[0].Envelope).TaskId);
    }

    [Fact]
    public async Task ResultFromAnySession_ClosesThePackage()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        var b = await f.Relay.AddPhoneAsync("B");
        var phoneA = f.Join(a.Sid);
        var phoneB = f.Join(b.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);
        await f.Relay.PollOnceAsync(b.Sid, CancellationToken.None);

        var task = await f.QueueTaskAsync("task_cross_session.json");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        var posts = f.Fake.AllTaskPosts();
        var sentTo = posts[0].Sid;
        var sentToPhone = sentTo == a.Sid ? phoneA : phoneB;
        Assert.Equal(task.Id, f.DecryptTask(sentTo, sentToPhone, posts[0].Envelope).TaskId);

        // The result arrives in the *other* session: it is still bound by task_name.
        var otherSid = sentTo == a.Sid ? b.Sid : a.Sid;
        var otherPhone = sentTo == a.Sid ? phoneB : phoneA;
        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
        var payload = new RelayResultPayload
        {
            TaskName = task.File,
            Name = "result.json",
            ContentType = "application/json",
            Size = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            DataBase64 = Convert.ToBase64String(bytes),
        };
        var message = f.PhoneMessage(otherSid, otherPhone, "result",
            JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Api));
        f.Fake.For(otherSid).Inbox.Enqueue(message);

        Assert.True(await f.Relay.PollOnceAsync(otherSid, CancellationToken.None));
        Assert.Equal(PackageStatus.Done, f.Tasks.GetTaskView(task.Id)!.Status);
        Assert.Contains(f.Fake.For(otherSid).Posted, e => e.Type == "ack" && e.AckOf == message.Id);
    }

    [Fact]
    public async Task SasAndState_ArePerSession()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        var b = await f.Relay.AddPhoneAsync("B");
        var phoneA = f.Join(a.Sid);
        var phoneB = f.Join(b.Sid);

        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);
        await f.Relay.PollOnceAsync(b.Sid, CancellationToken.None);

        var phones = f.Relay.Phones;
        Assert.Equal(2, phones.Count);
        Assert.All(phones, p => Assert.Equal(RelayState.Connected, p.Status.State));
        Assert.All(phones, p => Assert.Equal(3, p.Status.Sas?.Length));

        var sa = f.Session(a.Sid);
        var sb = f.Session(b.Sid);
        Assert.Equal(RelayCrypto.PairSas(sa.Sid, sa.PublicKey, phoneA.PublicKey),
            phones.Single(p => p.Sid == a.Sid).Status.Sas);
        Assert.Equal(RelayCrypto.PairSas(sb.Sid, sb.PublicKey, phoneB.PublicKey),
            phones.Single(p => p.Sid == b.Sid).Status.Sas);
        Assert.NotEqual(
            phones.Single(p => p.Sid == a.Sid).Status.Sas,
            phones.Single(p => p.Sid == b.Sid).Status.Sas);

        // Deleting a phone frees its claim and leaves the other session alone.
        var task = await f.QueueTaskAsync("task_delete_phone.json");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        var claimedBy = f.Tasks.GetTaskView(task.Id)!.ClaimedBy!;
        var removedSid = claimedBy == "relay:" + a.Sid ? a.Sid : b.Sid;
        Assert.True(await f.Relay.RemoveSessionAsync(removedSid));
        Assert.Single(f.Config.Current.RelaySessions);
        Assert.Equal(PackageStatus.Pending, f.Tasks.GetTaskView(task.Id)!.Status);
    }

    [Fact]
    public async Task ConcurrentDispatchers_NeverSendTheSamePackageTwice()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        var b = await f.Relay.AddPhoneAsync("B");
        f.Join(a.Sid);
        f.Join(b.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);
        await f.Relay.PollOnceAsync(b.Sid, CancellationToken.None);

        for (var i = 0; i < 6; i++)
            await f.QueueTaskAsync($"task_race_{i}.json");

        // Two senders take from the same queue at the same time.
        var results = await Task.WhenAll(
            f.Relay.SendNextTaskAsync(CancellationToken.None),
            f.Relay.SendNextTaskAsync(CancellationToken.None));

        var posts = f.Fake.AllTaskPosts();
        Assert.True(results[0] || results[1]);
        Assert.InRange(posts.Count, 1, 2);

        var ids = new List<string>();
        foreach (var (sid, envelope) in posts)
            ids.Add(f.DecryptTask(sid, f.Phone(sid), envelope).TaskId);
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void OldSingleStateFile_IsMigratedToPerSession()
    {
        using var temp = new TempDir();
        var path = temp.Combine("relay-state.json");
        var sid = new string('c', 32);
        var legacy = new RelayRuntimeState
        {
            Sid = sid,
            After = "01ABC",
            PhonePublicKey = "peer-key",
            License = new RelayLicenseReport("active", null, null, null, null, DateTimeOffset.UtcNow),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(legacy, JsonDefaults.Config));

        var file = new RelayStateFile(path);
        var state = file.ForSession(sid).Current;
        Assert.Equal("01ABC", state.After);
        Assert.Equal("peer-key", state.PhonePublicKey);
        Assert.Equal("active", state.License!.Tier);

        Assert.Contains("\"sessions\"", File.ReadAllText(path));

        // Other phones start empty, and updates are isolated per session.
        var otherSid = new string('d', 32);
        Assert.Null(file.ForSession(otherSid).Current.PhonePublicKey);
        Assert.Null(file.ForSession(otherSid).Current.After);
        file.ForSession(sid).Update(st => st.After = "02XYZ");
        Assert.Null(file.ForSession(otherSid).Current.After);
        Assert.Equal("02XYZ", file.ForSession(sid).Current.After);
    }

    [Fact]
    public async Task LegacyFlatState_SentIds_BecomeClaims_AndAreNotResent()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        config.Load();

        var bridge = RelayCrypto.CreateKeyPair();
        var phone = RelayCrypto.CreateKeyPair();
        var sid = new string('e', 32);
        var now = DateTimeOffset.UtcNow;
        config.Update(c =>
        {
            c.RelayEnabled = true;
            c.RelayUrl = "https://relay.test";
            c.RelaySessions.Add(new RelaySession
            {
                Sid = sid,
                Token = $"v2.{sid}.{new string('B', 43)}",
                ShortCode = "K7M2Q9XA",
                Sas = "Q9X",
                PublicKey = bridge.PublicKey,
                PrivateKey = bridge.PrivateKey,
                Fingerprint = RelayCrypto.Fingerprint(bridge.PublicKey),
                CreatedAt = now,
                ExpiresAt = now.AddDays(30),
                Name = "Телефон 1",
            });
        });

        var cfg = config.Current;
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir,
            temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });
        File.WriteAllText(Path.Combine(cfg.InDir, "task_old_1.csv"), "code,gtin\n1,2\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "task_old_2.csv"), "code,gtin\n3,4\n");
        File.WriteAllText(Path.Combine(cfg.InDir, "task_old_done.csv"), "code,gtin\n5,6\n");

        var initial = tasks.GetTasks(PackageStatus.Pending);
        var id1 = initial.Single(v => v.File == "task_old_1.csv").Id;
        var id2 = initial.Single(v => v.File == "task_old_2.csv").Id;
        var doneId = initial.Single(v => v.File == "task_old_done.csv").Id;
        Assert.Equal(AckStatus.Ok, tasks.Ack(doneId).Status);

        // ≤1.3.1 flat relay-state: sent/processed without package claims.
        var relayStatePath = temp.Combine("relay-state.json");
        var legacy = new RelayRuntimeState
        {
            Sid = sid,
            PhonePublicKey = phone.PublicKey,
            Sent = { id1, id2, doneId },
            Queue = { id1, id2 },
            Processed = { doneId },
        };
        File.WriteAllText(relayStatePath, JsonSerializer.Serialize(legacy, JsonDefaults.Config));

        using var log = new BridgeLog(temp.Combine("logs"));
        var fake = new MultiRelayClient();
        using var relay = new RelayService(config, tasks, log, new OperationLog(), relayStatePath, _ => fake);

        foreach (var id in new[] { id1, id2 })
        {
            var view = tasks.GetTaskView(id)!;
            Assert.Equal(PackageStatus.Claimed, view.Status);
            Assert.Equal("relay:" + sid, view.ClaimedBy);
            Assert.Equal("Телефон 1 (интернет)", view.ClaimedByName);
            Assert.Null(view.ClaimExpiresAt);
        }

        // Already finished packages are never touched.
        Assert.Equal(PackageStatus.Done, tasks.GetTaskView(doneId)!.Status);

        // The state file is rewritten in the multi-session shape.
        Assert.Contains("\"sessions\"", File.ReadAllText(relayStatePath));

        // No resend of the migrated packages.
        relay.QueuePendingTasks();
        Assert.False(await relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Empty(fake.AllTaskPosts());

        // A genuinely new package still goes out, exactly once.
        File.WriteAllText(Path.Combine(cfg.InDir, "task_new_after_migration.csv"), "code,gtin\n7,8\n");
        tasks.Refresh();
        var newId = tasks.GetTasks(PackageStatus.Pending).Single(v =>
            v.File == "task_new_after_migration.csv").Id;
        relay.QueuePendingTasks();

        Assert.True(await relay.SendNextTaskAsync(CancellationToken.None));
        var post = Assert.Single(fake.AllTaskPosts());
        Assert.Equal(sid, post.Sid);

        var keys = RelayCrypto.DeriveSessionKeys(
            RelayCrypto.SharedSecret(phone.PrivateKey, phone.PublicKey, bridge.PublicKey), sid);
        var plain = RelayCrypto.Decrypt(
            keys.BridgeToPhone, post.Envelope.Nonce, post.Envelope.Ct,
            RelayCrypto.BuildAad(2, sid, post.Envelope.Id, post.Envelope.Type,
                post.Envelope.From, post.Envelope.Ts, post.Envelope.Size, post.Envelope.AckOf));
        var payload = JsonSerializer.Deserialize<RelayTaskPayload>(plain, JsonDefaults.Api)!;
        Assert.Equal(newId, payload.TaskId);

        Assert.Equal(PackageStatus.Claimed, tasks.GetTaskView(newId)!.Status);
    }

    [Fact]
    public async Task Dispatcher_DoesNotSendPackageAlreadyClaimedByThisPhone()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        f.Join(a.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);

        var task = await f.QueueTaskAsync("task_preclaimed.csv");
        Assert.True(f.Tasks.TryClaimForRelay(task.Id, "relay:" + a.Sid, "A (интернет)"));

        Assert.False(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Empty(f.Fake.AllTaskPosts());
        Assert.Equal(PackageStatus.Claimed, f.Tasks.GetTaskView(task.Id)!.Status);
    }

    [Fact]
    public async Task Restart_RestoresClaimFromSent_WhenClaimWasLost()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        f.Join(a.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);

        var task = await f.QueueTaskAsync("task_lost_claim.csv");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Single(f.Fake.AllTaskPosts());

        // Simulate 1.3.1: the package came back to Pending while `sent` still has it.
        f.Relay.Dispose();
        Assert.Equal(ReleaseStatus.Ok, f.Tasks.Release(task.Id).Status);
        Assert.Equal(PackageStatus.Pending, f.Tasks.GetTaskView(task.Id)!.Status);

        using var restarted = new RelayService(
            f.Config, f.Tasks, f.Log, new OperationLog(),
            f.Temp.Combine("relay-state.json"), _ => f.Fake);

        var view = f.Tasks.GetTaskView(task.Id)!;
        Assert.Equal(PackageStatus.Claimed, view.Status);
        Assert.Equal("relay:" + a.Sid, view.ClaimedBy);

        restarted.QueuePendingTasks();
        Assert.False(await restarted.SendNextTaskAsync(CancellationToken.None));
        Assert.Single(f.Fake.AllTaskPosts());
    }

    [Fact]
    public async Task Pause_StopsDispatch_KeepsClaim_AndResumeRestarts()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        var phone = f.Join(a.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);

        var claimed = await f.QueueTaskAsync("task_pause_claim.json");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Single(f.Fake.AllTaskPosts());

        var pause = f.PhoneMessage(a.Sid, phone, RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes("{\"kind\":\"pause\"}"));
        f.Fake.For(a.Sid).Inbox.Enqueue(pause);
        Assert.True(await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None));

        Assert.True(f.Relay.Phones.Single().Status.Paused);
        Assert.Contains(f.Fake.For(a.Sid).Posted, e => e.Type == "ack" && e.AckOf == pause.Id);

        // Pause never releases an already claimed package.
        var view = f.Tasks.GetTaskView(claimed.Id)!;
        Assert.Equal(PackageStatus.Claimed, view.Status);
        Assert.Equal("relay:" + a.Sid, view.ClaimedBy);

        // A new package waits while the phone is in the local channel.
        var pending = await f.QueueTaskAsync("task_pause_pending.json");
        Assert.False(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        Assert.Single(f.Fake.AllTaskPosts());
        Assert.Equal(PackageStatus.Pending, f.Tasks.GetTaskView(pending.Id)!.Status);

        var resume = f.PhoneMessage(a.Sid, phone, RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes("{\"kind\":\"resume\"}"));
        f.Fake.For(a.Sid).Inbox.Enqueue(resume);
        Assert.True(await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None));

        Assert.False(f.Relay.Phones.Single().Status.Paused);
        Assert.Contains(f.Fake.For(a.Sid).Posted, e => e.Type == "ack" && e.AckOf == resume.Id);

        // Resume makes the same session eligible again.
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        var posts = f.Fake.AllTaskPosts();
        Assert.Equal(2, posts.Count);
        Assert.Equal(pending.Id, f.DecryptTask(a.Sid, phone, posts[1].Envelope).TaskId);
    }

    [Fact]
    public async Task Pause_DoesNotAffectOtherPhone()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        var b = await f.Relay.AddPhoneAsync("B");
        var phoneA = f.Join(a.Sid);
        var phoneB = f.Join(b.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);
        await f.Relay.PollOnceAsync(b.Sid, CancellationToken.None);

        var pause = f.PhoneMessage(a.Sid, phoneA, RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes("{\"kind\":\"pause\"}"));
        f.Fake.For(a.Sid).Inbox.Enqueue(pause);
        Assert.True(await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None));

        Assert.True(f.Relay.Phones.Single(p => p.Sid == a.Sid).Status.Paused);
        Assert.False(f.Relay.Phones.Single(p => p.Sid == b.Sid).Status.Paused);

        // The dispatcher skips the paused session and uses the other phone.
        var task = await f.QueueTaskAsync("task_pause_other_phone.json");
        Assert.True(await f.Relay.SendNextTaskAsync(CancellationToken.None));
        var post = Assert.Single(f.Fake.AllTaskPosts());
        Assert.Equal(b.Sid, post.Sid);
        Assert.Equal(task.Id, f.DecryptTask(b.Sid, phoneB, post.Envelope).TaskId);
        Assert.DoesNotContain(f.Fake.For(a.Sid).Posted, e => e.Type == "task");
    }

    [Fact]
    public async Task Pause_SurvivesRestart_AndResumeAfterRestartDispatches()
    {
        using var f = new Fixture();
        var a = await f.Relay.AddPhoneAsync("A");
        var phone = f.Join(a.Sid);
        await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None);

        var pause = f.PhoneMessage(a.Sid, phone, RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes("{\"kind\":\"pause\"}"));
        f.Fake.For(a.Sid).Inbox.Enqueue(pause);
        Assert.True(await f.Relay.PollOnceAsync(a.Sid, CancellationToken.None));
        Assert.True(f.Relay.Phones.Single().Status.Paused);

        var statePath = f.Temp.Combine("relay-state.json");
        Assert.Contains("\"paused\": true", File.ReadAllText(statePath));

        f.Relay.Dispose();
        using var restarted = new RelayService(
            f.Config, f.Tasks, f.Log, new OperationLog(), statePath, _ => f.Fake);

        Assert.True(restarted.Phones.Single().Status.Paused);

        var task = await f.QueueTaskAsync("task_pause_restart.json");
        restarted.QueuePendingTasks();
        Assert.False(await restarted.SendNextTaskAsync(CancellationToken.None));
        Assert.Empty(f.Fake.AllTaskPosts());

        var resume = f.PhoneMessage(a.Sid, phone, RelayLicense.ProgressType,
            Encoding.UTF8.GetBytes("{\"kind\":\"resume\"}"));
        f.Fake.For(a.Sid).Inbox.Enqueue(resume);
        Assert.True(await restarted.PollOnceAsync(a.Sid, CancellationToken.None));

        Assert.False(restarted.Phones.Single().Status.Paused);
        Assert.Contains(f.Fake.For(a.Sid).Posted, e => e.Type == "ack" && e.AckOf == resume.Id);

        Assert.True(await restarted.SendNextTaskAsync(CancellationToken.None));
        var post = Assert.Single(f.Fake.AllTaskPosts());
        Assert.Equal(task.Id, f.DecryptTask(a.Sid, phone, post.Envelope).TaskId);
    }

    [Fact]
    public void TaskStore_ConcurrentClaim_OnlyOneWinner()
    {
        using var temp = new TempDir();
        var config = new ConfigStore(temp.Combine("config.json"), temp.Path);
        var cfg = config.Load();
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir,
            temp.Combine("state.json"), new TaskStoreOptions { StableAge = TimeSpan.Zero });

        File.WriteAllText(Path.Combine(cfg.InDir, "task_race_store.json"), "{\"items\":[1]}");
        var id = tasks.GetTasks(PackageStatus.Pending).Single().Id;

        var wins = 0;
        Parallel.For(0, 32, i =>
        {
            if (tasks.TryClaimForRelay(id, $"relay:{i:x2}", $"Телефон {i}"))
                Interlocked.Increment(ref wins);
        });

        Assert.Equal(1, wins);
        Assert.Equal(PackageStatus.Claimed, tasks.GetTaskView(id)!.Status);
    }

    private sealed class MultiRelayClient : IRelayClient
    {
        public sealed class SessionClient
        {
            public string? PeerPublicKey { get; set; }
            public List<RelayEnvelope> Posted { get; } = new();
            public Queue<RelayMessage> Inbox { get; } = new();
        }

        private readonly Dictionary<string, SessionClient> _bySid = new(StringComparer.Ordinal);

        public SessionClient For(string sid) => Get(sid);

        private SessionClient Get(string sid)
        {
            if (!_bySid.TryGetValue(sid, out var client))
            {
                client = new SessionClient();
                _bySid[sid] = client;
            }

            return client;
        }

        public List<(string Sid, RelayEnvelope Envelope)> AllTaskPosts()
        {
            return _bySid
                .SelectMany(pair => pair.Value.Posted
                    .Where(e => e.Type == "task")
                    .Select(e => (pair.Key, e)))
                .ToList();
        }

        public Task<RelayCreatedSession> CreateSessionAsync(
            string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null)
        {
            var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _bySid[sid] = new SessionClient();
            var created = new RelayCreatedSession(
                sid,
                $"v2.{sid}.{new string('B', 43)}",
                "K7M2Q9XA",
                RelayCrypto.CodeSas(bridgePublicKey),
                RelayCrypto.Fingerprint(bridgePublicKey),
                DateTimeOffset.UtcNow.AddDays(30),
                label);
            return Task.FromResult(created);
        }

        public Task<RelayPollResult> GetMessagesAsync(
            string sid, string token, string? after, int waitSeconds, CancellationToken ct)
        {
            var fake = Get(sid);
            if (fake.Inbox.Count == 0)
                return Task.FromResult(new RelayPollResult(
                    true, after, fake.PeerPublicKey, Array.Empty<RelayMessage>(), false, null));

            var messages = fake.Inbox.ToArray();
            fake.Inbox.Clear();
            return Task.FromResult(new RelayPollResult(
                false, messages[^1].Id, fake.PeerPublicKey, messages, false, null));
        }

        public Task PostMessageAsync(string sid, string token, RelayEnvelope envelope, CancellationToken ct)
        {
            Get(sid).Posted.Add(envelope);
            return Task.CompletedTask;
        }

        public Task DeleteSessionAsync(string sid, string token, CancellationToken ct) => Task.CompletedTask;
    }
}
