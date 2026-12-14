using System.Security.Cryptography;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// Сторож опроса: раньше он ждал <c>7 минут</c> молчания relay, а телефон в это
/// время показывал «Интернет · подключено», хотя Мост уже не опрашивал сессию и
/// запросы «Информации о товаре» уходили в пустоту. Порог снижен до 75 с с
/// backoff, чтобы опрос возвращался раньше, чем оператор пойдёт переподписывать
/// телефон.
/// </summary>
public sealed class RelayWorkerRestartTests
{
    [Fact]
    public void TheRestartHappensBeforeThePhoneReportsALostPc()
    {
        // The phone shows «ПК не отвечает» after 75 s without a relay-reported
        // Bridge contact; the Bridge must recreate its poller at least that fast.
        Assert.Equal(TimeSpan.FromSeconds(75), RelayWorkerLiveness.SilenceLimit);
        Assert.InRange(RelayWorkerLiveness.SilenceLimit.TotalSeconds, 60.0, 90.0);
        Assert.True(RelayWorkerLiveness.MaxSilenceLimit >= TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void RepeatedRestartsBackOff()
    {
        Assert.Equal(TimeSpan.FromSeconds(75), RelayWorkerLiveness.Limit(0));
        Assert.Equal(TimeSpan.FromSeconds(150), RelayWorkerLiveness.Limit(1));
        Assert.Equal(TimeSpan.FromMinutes(5), RelayWorkerLiveness.Limit(2));
        Assert.Equal(TimeSpan.FromMinutes(5), RelayWorkerLiveness.Limit(9));
    }

    [Fact]
    public void SilenceIsMeasuredFromTheStartUntilTheFirstSuccess()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(
            TimeSpan.FromSeconds(76),
            RelayWorkerLiveness.SilentFor(now, lastSuccess: default(DateTimeOffset), started: now.AddSeconds(-76)));
        Assert.Equal(
            TimeSpan.FromSeconds(10),
            RelayWorkerLiveness.SilentFor(now, lastSuccess: now.AddSeconds(-10), started: now.AddHours(-1)));
        // A clock that moved backwards never produces a negative silence.
        Assert.Equal(
            TimeSpan.Zero,
            RelayWorkerLiveness.SilentFor(now, lastSuccess: now.AddMinutes(5), started: default(DateTimeOffset)));
        // Nothing known yet: no restart.
        Assert.Equal(TimeSpan.Zero, RelayWorkerLiveness.SilentFor(now, default(DateTimeOffset), default(DateTimeOffset)));
    }

    [Fact]
    public void TheReasonNamesTheSilenceAndTheDeadLoop()
    {
        Assert.True(RelayWorkerLiveness.ShouldRestart(
            TimeSpan.FromSeconds(80), pollLoopDead: false, attempts: 0, out var silent));
        Assert.Contains("нет ответа relay", silent);
        Assert.Contains("порог 75 с", silent);

        Assert.False(RelayWorkerLiveness.ShouldRestart(
            TimeSpan.FromSeconds(60), pollLoopDead: false, attempts: 0, out var quiet));
        Assert.Null(quiet);

        // A dead loop cannot recover by itself, whatever the silence is.
        Assert.True(RelayWorkerLiveness.ShouldRestart(
            TimeSpan.FromSeconds(1), pollLoopDead: true, attempts: 0, out var dead));
        Assert.Contains("цикл опроса завершился", dead);

        // The second attempt waits the longer step.
        Assert.False(RelayWorkerLiveness.ShouldRestart(
            TimeSpan.FromSeconds(140), pollLoopDead: false, attempts: 1, out _));
        Assert.True(RelayWorkerLiveness.ShouldRestart(
            TimeSpan.FromSeconds(160), pollLoopDead: false, attempts: 1, out var slower));
        Assert.Contains("порог 150 с", slower);
    }

    [Fact]
    public async Task RemoteSilenceRestartsThePollerAtSeventyFiveSeconds_ThenBacksOff()
    {
        using var f = new Fixture();
        await f.Relay.EnsureSessionAsync(force: false);
        Assert.Equal(0, f.Restarts);

        f.Clock.Advance(TimeSpan.FromSeconds(74));
        f.Relay.CheckWorkers();
        Assert.Equal(0, f.Restarts);

        // 76 s: the phone already shows «ПК не отвечает»; the Bridge wakes up.
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        f.Relay.CheckWorkers();
        Assert.Equal(1, f.Restarts);
        Assert.Contains("нет ответа relay", f.LastRestartReason);
        Assert.Contains("порог 75 с", f.LastRestartReason);

        // Backoff: a relay that is really down is not restarted every tick.
        f.Clock.Advance(TimeSpan.FromSeconds(120));
        f.Relay.CheckWorkers();
        Assert.Equal(1, f.Restarts);

        f.Clock.Advance(TimeSpan.FromSeconds(35));
        f.Relay.CheckWorkers();
        Assert.Equal(2, f.Restarts);
        Assert.Contains("порог 150 с", f.LastRestartReason);
    }

    [Fact]
    public async Task ASuccessfulPollResetsTheBackoffLadder()
    {
        using var f = new Fixture();
        await f.Relay.EnsureSessionAsync(force: false);

        f.Clock.Advance(TimeSpan.FromSeconds(80));
        f.Relay.CheckWorkers();
        Assert.Equal(1, f.Restarts);

        // The relay answers again: the recovery worked, so the next loss gets
        // the shortest threshold instead of the 150 s step.
        f.Client.Fail = false;
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.Relay.PollOnceAsync(CancellationToken.None);

        f.Clock.Advance(TimeSpan.FromSeconds(80));
        f.Relay.CheckWorkers();
        Assert.Equal(2, f.Restarts);
        Assert.Contains("порог 75 с", f.LastRestartReason);
    }

    [Fact]
    public void TheClientFactorySurvivesAReset()
    {
        using var factory = new RelayClientFactory();
        var config = new AppConfig { RelayUrl = "https://relay.test" };
        Assert.NotNull(factory.Create(config));

        // A wedged pool must be replaceable at runtime, not only at startup.
        factory.Reset();
        Assert.NotNull(factory.Create(config));

        factory.Dispose();
        Assert.Throws<ObjectDisposedException>(() => factory.Create(config));
    }

    /// <summary>Relay service with a manual clock and a client that can fail on demand.</summary>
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
            Tasks = new TaskStore(
                cfg.InDir, cfg.OutDir, cfg.ProcessedDir, Temp.Combine("state.json"),
                new TaskStoreOptions { StableAge = TimeSpan.Zero });
            Log = new BridgeLog(Temp.Combine("logs"));
            Relay = new RelayService(
                Config, Tasks, Log, Ops, Temp.Combine("relay-state.json"), _ => Client, time: Clock);
        }

        public TempDir Temp { get; } = new();
        public TestClock Clock { get; } = new();
        public ConfigStore Config { get; }
        public TaskStore Tasks { get; }
        public BridgeLog Log { get; }
        public OperationLog Ops { get; } = new();
        public SwitchableClient Client { get; } = new();
        public RelayService Relay { get; }

        public int Restarts => Ops.Snapshot(100).Count(e => e.Kind == "relay.restart");

        public string? LastRestartReason =>
            Ops.Snapshot(100).FirstOrDefault(e => e.Kind == "relay.restart")?.Detail;

        public void Dispose()
        {
            Relay.Dispose();
            Log.Dispose();
            Temp.Dispose();
        }
    }

    private sealed class SwitchableClient : IRelayClient
    {
        /// <summary>True = every poll times out (like a wedged HttpClient).</summary>
        public bool Fail { get; set; } = true;

        public Task<RelayPollResult> GetMessagesAsync(
            string sid, string token, string? after, int waitSeconds, CancellationToken ct) =>
            Fail
                ? Task.FromException<RelayPollResult>(new TaskCanceledException("timeout"))
                : Task.FromResult(new RelayPollResult(
                    true, after, null, Array.Empty<RelayMessage>(), false, null));

        public Task PostMessageAsync(
            string sid, string token, RelayEnvelope envelope, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<RelayCreatedSession> CreateSessionAsync(
            string bridgePublicKey, string label, CancellationToken ct, string? deviceId = null)
        {
            var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var token = $"v2.{sid}.{new string('C', 43)}";
            return Task.FromResult(new RelayCreatedSession(
                sid,
                token,
                "K7M2Q9XA",
                RelayCrypto.CodeSas(bridgePublicKey),
                RelayCrypto.Fingerprint(bridgePublicKey),
                DateTimeOffset.UtcNow.AddDays(30),
                label));
        }

        public Task DeleteSessionAsync(string sid, string token, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
