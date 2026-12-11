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

    private RelaySessionWorker CreateWorker(IRelayClient client, TimeProvider? time = null) =>
        new(
            _session,
            new RelayStateFile(_temp.Combine("relay-state.json")).ForSession(_session.Sid),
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
