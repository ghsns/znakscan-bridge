using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// Relay-канал «Информация о товаре»: телефон присылает lookup_request внутри
/// type=result, Bridge отвечает type=task kind=lookup_result. Типы relay не
/// меняются; обрыв/рестарт не теряет карточку, повторной доставки нет.
/// </summary>
public sealed class LookupRelayTests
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
            OutDir = cfg.OutDir;
            Tasks = new TaskStore(
                cfg.InDir, cfg.OutDir, cfg.ProcessedDir, Temp.Combine("state.json"),
                new TaskStoreOptions { StableAge = TimeSpan.Zero });
            Log = new BridgeLog(Temp.Combine("logs"));
            Store = new LookupStore(Temp.Combine("lookup-queue.json"));
            Fake = new FakeRelayClient();
            Relay = new RelayService(
                Config, Tasks, Log, new OperationLog(), Temp.Combine("relay-state.json"),
                _ => Fake, lookup: Store);
        }

        public TempDir Temp { get; } = new();
        public ConfigStore Config { get; }
        public TaskStore Tasks { get; }
        public BridgeLog Log { get; }
        public LookupStore Store { get; }
        public FakeRelayClient Fake { get; }
        public RelayService Relay { get; }
        public string OutDir { get; }

        public RelaySession Session(string sid) => Config.Current.RelaySessions.Single(s => s.Sid == sid);

        private readonly Dictionary<string, RelayCrypto.KeyPair> _phones = new(StringComparer.Ordinal);

        public RelayCrypto.KeyPair Join(string sid)
        {
            var phone = RelayCrypto.CreateKeyPair();
            _phones[sid] = phone;
            Fake.PeerPublicKey = phone.PublicKey;
            return phone;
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

        public RelayLookupResultPayload DecryptLookupResult(string sid, RelayCrypto.KeyPair phone, RelayEnvelope envelope)
        {
            var session = Session(sid);
            var keys = RelayCrypto.DeriveSessionKeys(
                RelayCrypto.SharedSecret(phone.PrivateKey, phone.PublicKey, session.PublicKey), session.Sid);
            var plain = RelayCrypto.Decrypt(
                keys.BridgeToPhone, envelope.Nonce, envelope.Ct,
                RelayCrypto.BuildAad(2, session.Sid, envelope.Id, envelope.Type, envelope.From,
                    envelope.Ts, envelope.Size, envelope.AckOf));
            return JsonSerializer.Deserialize<RelayLookupResultPayload>(plain, JsonDefaults.Api)!;
        }

        public RelayEnvelope QueueLookupRequest(string sid, RelayCrypto.KeyPair phone, string requestId,
            string code = "DEMO-QR-1")
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "lookup_request",
                requests = new[] { new { request_id = requestId, code, format = "QRCode", ts = "2026-12-08T10:00:00Z" } },
            }, JsonDefaults.Api);
            var message = PhoneMessage(sid, phone, "result", plain);
            Fake.Inbox.Enqueue(message);
            return new RelayEnvelope(2, message.Id, sid, message.Type, message.From, message.Ts,
                message.Nonce, message.Ct, message.Size, message.AckOf);
        }

        public void Dispose()
        {
            Relay.Dispose();
            Log.Dispose();
            Temp.Dispose();
        }
    }

    [Fact]
    public async Task LookupRequest_IsQueued_AndResultIsSentAsTaskKindLookupResult()
    {
        using var f = new Fixture();
        var phone = await f.Relay.AddPhoneAsync("Касса 1");
        var keys = f.Join(phone.Sid);
        await f.Relay.PollOnceAsync(phone.Sid, CancellationToken.None);

        f.QueueLookupRequest(phone.Sid, keys, "req-1");
        Assert.True(await f.Relay.PollOnceAsync(phone.Sid, CancellationToken.None));

        var entry = f.Store.Find("req-1");
        Assert.NotNull(entry);
        Assert.Equal(LookupStatus.Pending, entry!.Status);
        Assert.Equal("relay:" + phone.Sid, entry.Owner);
        Assert.Equal("Касса 1", entry.Device);
        Assert.Equal("DEMO-QR-1", entry.Code);
        // lookup_request не должен превращаться в файл результата.
        Assert.Empty(Directory.GetFiles(f.OutDir));

        f.Store.AcceptResults(new[]
        {
            new LookupResultInput("req-1", LookupStatus.Ready, true, Title: "Демо-товар",
                Fields: new[] { new LookupField { Label = "Артикул", Value = "A-1", Group = "Основное" } }),
        });

        Assert.True(await f.Relay.SendNextLookupResultsAsync(CancellationToken.None));
        var envelope = Assert.Single(f.Fake.Posted, e => e.Type == "task");
        Assert.Equal("bridge", envelope.From);

        var payload = f.DecryptLookupResult(phone.Sid, keys, envelope);
        Assert.Equal("lookup_result", payload.Kind);
        var card = Assert.Single(payload.Results);
        Assert.Equal("req-1", card["request_id"]!.ToString());
        Assert.Equal("ready", card["status"]!.ToString());
        Assert.Equal("Демо-товар", card["title"]!.ToString());

        // Повторно та же карточка не отправляется.
        Assert.False(await f.Relay.SendNextLookupResultsAsync(CancellationToken.None));
        Assert.Single(f.Fake.Posted, e => e.Type == "task");
    }

    [Fact]
    public async Task ResultSurvivesPause_AndIsSentAfterResume()
    {
        using var f = new Fixture();
        var phone = await f.Relay.AddPhoneAsync("Касса 1");
        var keys = f.Join(phone.Sid);
        await f.Relay.PollOnceAsync(phone.Sid, CancellationToken.None);

        f.QueueLookupRequest(phone.Sid, keys, "req-2");
        await f.Relay.PollOnceAsync(phone.Sid, CancellationToken.None);
        f.Store.AcceptResults(new[] { new LookupResultInput("req-2", LookupStatus.NotFound, false) });

        // Телефон ушёл в локальную сеть: через relay карточку не шлём.
        var pause = JsonSerializer.SerializeToUtf8Bytes(new { kind = "pause" }, JsonDefaults.Api);
        f.Fake.Inbox.Enqueue(f.PhoneMessage(phone.Sid, keys, "progress", pause));
        await f.Relay.PollOnceAsync(phone.Sid, CancellationToken.None);
        Assert.False(await f.Relay.SendNextLookupResultsAsync(CancellationToken.None));
        Assert.DoesNotContain(f.Fake.Posted, e => e.Type == "task");

        // Вернулся в интернет: карточка всё ещё в очереди и уходит.
        var resume = JsonSerializer.SerializeToUtf8Bytes(new { kind = "resume" }, JsonDefaults.Api);
        f.Fake.Inbox.Enqueue(f.PhoneMessage(phone.Sid, keys, "progress", resume));
        await f.Relay.PollOnceAsync(phone.Sid, CancellationToken.None);
        Assert.True(await f.Relay.SendNextLookupResultsAsync(CancellationToken.None));
        Assert.Single(f.Fake.Posted, e => e.Type == "task");
    }

    [Fact]
    public async Task UndeliveredCard_SurvivesRelayServiceRestart()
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
        var tasks = new TaskStore(cfg.InDir, cfg.OutDir, cfg.ProcessedDir, temp.Combine("state.json"),
            new TaskStoreOptions { StableAge = TimeSpan.Zero });
        using var log = new BridgeLog(temp.Combine("logs"));
        var fake = new FakeRelayClient();
        var store = new LookupStore(temp.Combine("lookup-queue.json"));
        var statePath = temp.Combine("relay-state.json");

        string sid;
        RelayCrypto.KeyPair keys;
        using (var relay = new RelayService(config, tasks, log, new OperationLog(), statePath, _ => fake, lookup: store))
        {
            var phone = await relay.AddPhoneAsync("Касса 1");
            sid = phone.Sid;
            keys = RelayCrypto.CreateKeyPair();
            fake.PeerPublicKey = keys.PublicKey;
            await relay.PollOnceAsync(sid, CancellationToken.None);

            var plain = JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "lookup_request",
                requests = new[] { new { request_id = "req-3", code = "DEMO-QR-3", format = "EAN13" } },
            }, JsonDefaults.Api);
            fake.Inbox.Enqueue(NewMessage(config, sid, keys, "result", plain));
            await relay.PollOnceAsync(sid, CancellationToken.None);
            store.AcceptResults(new[] { new LookupResultInput("req-3", LookupStatus.Ready, true, Title: "После рестарта") });
            // Рестарт до отправки: карточка осталась в store.
        }

        using var restarted = new RelayService(config, tasks, log, new OperationLog(), statePath, _ => fake, lookup: store);
        Assert.True(await restarted.SendNextLookupResultsAsync(CancellationToken.None));

        var envelope = Assert.Single(fake.Posted, e => e.Type == "task");
        var session = config.Current.RelaySessions.Single(s => s.Sid == sid);
        var derived = RelayCrypto.DeriveSessionKeys(
            RelayCrypto.SharedSecret(keys.PrivateKey, keys.PublicKey, session.PublicKey), session.Sid);
        var plainOut = RelayCrypto.Decrypt(
            derived.BridgeToPhone, envelope.Nonce, envelope.Ct,
            RelayCrypto.BuildAad(2, session.Sid, envelope.Id, envelope.Type, envelope.From,
                envelope.Ts, envelope.Size, envelope.AckOf));
        var payload = JsonSerializer.Deserialize<RelayLookupResultPayload>(plainOut, JsonDefaults.Api)!;
        Assert.Equal("req-3", Assert.Single(payload.Results)["request_id"]!.ToString());
    }

    private static RelayMessage NewMessage(
        ConfigStore config, string sid, RelayCrypto.KeyPair phone, string type, byte[] plain)
    {
        var session = config.Current.RelaySessions.Single(s => s.Sid == sid);
        var keys = RelayCrypto.DeriveSessionKeys(
            RelayCrypto.SharedSecret(phone.PrivateKey, phone.PublicKey, session.PublicKey), session.Sid);
        var id = RelayCrypto.NewUlid();
        var ts = RelayCrypto.Timestamp(DateTimeOffset.UtcNow);
        var aad = RelayCrypto.BuildAad(2, session.Sid, id, type, "phone", ts, plain.Length, null);
        var (nonce, ct) = RelayCrypto.Encrypt(keys.PhoneToBridge, plain, aad);
        return new RelayMessage(2, id, session.Sid, type, "phone", ts, nonce, ct, plain.Length, null);
    }

    private sealed class FakeRelayClient : IRelayClient
    {
        public string? PeerPublicKey { get; set; }
        public List<RelayEnvelope> Posted { get; } = new();
        public Queue<RelayMessage> Inbox { get; } = new();

        public Task<RelayCreatedSession> CreateSessionAsync(
            string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null)
        {
            var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var token = $"v2.{sid}.{new string('B', 43)}";
            return Task.FromResult(new RelayCreatedSession(
                sid, token, "K7M2Q9XA",
                RelayCrypto.CodeSas(bridgePublicKey),
                RelayCrypto.Fingerprint(bridgePublicKey),
                DateTimeOffset.UtcNow.AddDays(30),
                label));
        }

        public Task<RelayPollResult> GetMessagesAsync(
            string sid, string token, string? after, int waitSeconds, CancellationToken ct)
        {
            if (Inbox.Count == 0)
                return Task.FromResult(new RelayPollResult(false, after, PeerPublicKey,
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
