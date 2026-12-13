using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// Живучесть цикла long-poll: таймаут HttpClient приходит как TaskCanceledException
/// (это OperationCanceledException), и раньше он молча убивал Task — Мост навсегда
/// оставался «подключённым», не делая ни одного запроса к relay.
/// </summary>
public sealed class RelayWorkerLivenessTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly ConfigStore _config;
    private readonly TaskStore _tasks;
    private readonly BridgeLog _log;
    private readonly OperationLog _ops;
    private readonly RelaySession _session;

    public RelayWorkerLivenessTests()
    {
        _config = new ConfigStore(_temp.Combine("config.json"), _temp.Path);
        _config.Load();
        _config.Update(c => c.RelayEnabled = true);

        var cfg = _config.Current;
        _log = new BridgeLog(_temp.Combine("logs"));
        _ops = new OperationLog();
        _tasks = new TaskStore(
            cfg.InDir, cfg.OutDir, cfg.ProcessedDir, _config.StatePath,
            new TaskStoreOptions { StableAge = TimeSpan.Zero }, log: _log);

        var keys = RelayCrypto.CreateKeyPair();
        _session = new RelaySession
        {
            Sid = new string('a', 32),
            Token = "v2.test",
            PublicKey = keys.PublicKey,
            PrivateKey = keys.PrivateKey,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            Name = "Телефон",
        };
    }

    public void Dispose()
    {
        _log.Dispose();
        _temp.Dispose();
    }

    private RelaySessionWorker CreateWorker(
        IRelayClient client, TimeProvider? time = null, RelayStateStore? state = null) =>
        new(
            _session,
            state ?? new RelayStateFile(_temp.Combine("relay-state.json")).ForSession(_session.Sid),
            _config,
            _tasks,
            _log,
            _ops,
            _ => client,
            time ?? TimeProvider.System,
            RelayPollPolicy.Default,
            new TransferActivity(),
            _ => { });

    [Fact]
    public async Task Timeout_DoesNotKillPollLoop_AndItRetries()
    {
        var client = new TimeoutClient();
        using var worker = CreateWorker(client);
        worker.Start();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (client.Calls < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(100);

        Assert.True(client.Calls >= 2, $"опрос не повторился, вызовов: {client.Calls}");
        Assert.False(worker.IsPollLoopDead);
        Assert.True(worker.LastSuccessUtc == default);
    }

    [Fact]
    public async Task Status_ReportsRelaySilence_WhenLastSuccessIsStale()
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var client = new EmptyClient();
        using var worker = CreateWorker(client, time);

        Assert.False(await worker.PollOnceAsync(CancellationToken.None));
        Assert.NotEqual(default, worker.LastSuccessUtc);

        time.Advance(TimeSpan.FromSeconds(120));
        worker.RefreshStatusForTests();

        Assert.Equal(RelayState.Error, worker.Status.State);
        Assert.Contains("relay не отвечает", worker.Status.Detail);
    }

    [Fact]
    public async Task StaleProtocolAcks_AreDroppedInsteadOfRetriedForever()
    {
        var time = new TestClock { UtcNow = DateTimeOffset.UtcNow };
        var client = new FailingAckClient();
        var state = new RelayStateFile(_temp.Combine("relay-state-stale.json")).ForSession(_session.Sid);
        var phone = RelayCrypto.CreateKeyPair();
        state.Update(st =>
        {
            st.PhonePublicKey = phone.PublicKey;
            st.PendingAcks.Add("old-message-id");
            st.PendingAcksSince = time.UtcNow - TimeSpan.FromMinutes(16);
        });

        using var worker = CreateWorker(client, time, state);
        await worker.FlushAcksAsync(CancellationToken.None);

        Assert.Empty(state.Current.PendingAcks);
        Assert.Null(state.Current.PendingAcksSince);
        Assert.Equal(0, client.Posts);
        Assert.Contains(_log.Tail(), l => l.Contains("отброшены", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedAcks_UseBackoff_AndLogTheTransitionOnce()
    {
        var time = new TestClock { UtcNow = DateTimeOffset.UtcNow };
        var client = new FailingAckClient();
        var state = new RelayStateFile(_temp.Combine("relay-state-backoff.json")).ForSession(_session.Sid);
        var phone = RelayCrypto.CreateKeyPair();
        state.Update(st =>
        {
            st.PhonePublicKey = phone.PublicKey;
            st.PendingAcks.Add("message-id");
            st.PendingAcksSince = time.UtcNow;
        });

        using var worker = CreateWorker(client, time, state);

        await worker.FlushAcksAsync(CancellationToken.None);
        Assert.Equal(1, client.Posts);
        Assert.Single(state.Current.PendingAcks);

        // The next poll must not hammer the relay with the same ack.
        await worker.FlushAcksAsync(CancellationToken.None);
        Assert.Equal(1, client.Posts);

        // After the backoff window a single retry is made, still without a new log line.
        time.Advance(TimeSpan.FromSeconds(31));
        await worker.FlushAcksAsync(CancellationToken.None);
        Assert.Equal(2, client.Posts);

        var warnings = _log.Tail().Count(l =>
            l.Contains("WARN", StringComparison.Ordinal) &&
            l.Contains("ack", StringComparison.OrdinalIgnoreCase) &&
            l.Contains("не отправлен", StringComparison.Ordinal));
        Assert.Equal(1, warnings);

        // The count is visible to the UI instead of being confused with user work.
        worker.RefreshStatusForTests();
        Assert.Equal(1, worker.Status.PendingAcks);
    }

    private sealed class TimeoutClient : IRelayClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<RelayPollResult> GetMessagesAsync(
            string sid, string token, string? after, int waitSeconds, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            // Так выглядит HttpClient.Timeout: это OperationCanceledException,
            // но ct НЕ отменён.
            return Task.FromException<RelayPollResult>(new TaskCanceledException("timeout"));
        }

        public Task PostMessageAsync(string sid, string token, RelayEnvelope envelope, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<RelayCreatedSession> CreateSessionAsync(
            string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null) =>
            throw new NotSupportedException();

        public Task DeleteSessionAsync(string sid, string token, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class FailingAckClient : IRelayClient
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public Task<RelayPollResult> GetMessagesAsync(
            string sid, string token, string? after, int waitSeconds, CancellationToken ct) =>
            Task.FromResult(new RelayPollResult(
                true, after, null, Array.Empty<RelayMessage>(), false, null));

        public Task PostMessageAsync(string sid, string token, RelayEnvelope envelope, CancellationToken ct)
        {
            Interlocked.Increment(ref _posts);
            return Task.FromException(new RelayApiException(
                409, "too_many_messages", "слишком много активных сообщений"));
        }

        public Task<RelayCreatedSession> CreateSessionAsync(
            string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null) =>
            throw new NotSupportedException();

        public Task DeleteSessionAsync(string sid, string token, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class EmptyClient : IRelayClient
    {
        public Task<RelayPollResult> GetMessagesAsync(
            string sid, string token, string? after, int waitSeconds, CancellationToken ct) =>
            Task.FromResult(new RelayPollResult(
                true, after, null, Array.Empty<RelayMessage>(), false, null));

        public Task PostMessageAsync(string sid, string token, RelayEnvelope envelope, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<RelayCreatedSession> CreateSessionAsync(
            string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null) =>
            throw new NotSupportedException();

        public Task DeleteSessionAsync(string sid, string token, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now;

        public ManualTime(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
