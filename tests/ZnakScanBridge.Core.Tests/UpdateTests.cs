using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class BridgeVersionTests
{
    [Theory]
    [InlineData("1.2.2", "1.2.1", 1)]
    [InlineData("1.2.1", "1.2.2", -1)]
    [InlineData("1.2.2", "1.2.2", 0)]
    [InlineData("1.3.0", "1.2.9", 1)]
    [InlineData("2.0.0", "1.99.99", 1)]
    [InlineData("1.2", "1.1.9", 1)]
    [InlineData("1.2.0", "1.2", 0)]
    [InlineData("v1.2.10", "1.2.9", 1)]
    [InlineData("1.2.2+build.7", "1.2.2", 0)]
    [InlineData("1.2.2-beta.1", "1.2.2", 0)]
    public void Compares(string left, string right, int expected)
    {
        Assert.True(BridgeVersion.TryParse(left, out var a));
        Assert.True(BridgeVersion.TryParse(right, out var b));
        Assert.Equal(expected, a.CompareTo(b));
        Assert.Equal(expected > 0, a.IsNewerThan(b));
    }

    [Theory]
    [InlineData("1.2.2", 1, 2, 2)]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData(" 1.5.0 ", 1, 5, 0)]
    [InlineData("1.2", 1, 2, 0)]
    [InlineData("7", 7, 0, 0)]
    public void Parses(string text, int major, int minor, int patch)
    {
        Assert.True(BridgeVersion.TryParse(text, out var version));
        Assert.Equal(new BridgeVersion(major, minor, patch), version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("1.2.x")]
    [InlineData("1..2")]
    [InlineData("1.2.3.4")]
    [InlineData("1.2.2.3-beta")]
    [InlineData("-1.2.3")]
    [InlineData("1.2.3.4.5")]
    public void RejectsGarbage(string? text)
    {
        Assert.False(BridgeVersion.TryParse(text, out _));
    }

    [Fact]
    public void ToStringIsNormalized()
    {
        Assert.True(BridgeVersion.TryParse("v1.02.2+build", out var version));
        Assert.Equal("1.2.2", version.ToString());
    }
}

public sealed class UpdateManifestTests
{
    [Fact]
    public void ParsesSignedEndpointBody()
    {
        var sha = new string('a', 64);
        var url = "https://example.test/ZnakScanBridge.exe";
        var json = TestUpdateSigning.Manifest("1.2.2", url, sha);

        var manifest = UpdateManifest.TryParse(json);

        Assert.NotNull(manifest);
        Assert.Equal(new BridgeVersion(1, 2, 2), manifest!.Version);
        Assert.Equal(url, manifest.Url);
        Assert.Equal(sha, manifest.Sha256);
        Assert.Equal(TestUpdateSigning.Sign("1.2.2", url, sha), manifest.Signature);
        Assert.Equal($"1.2.2|{url}|{sha}", manifest.SignedPayload);
        Assert.True(UpdateVerifier.VerifyManifest(manifest, TestUpdateSigning.PublicKeyHex));
    }

    [Fact]
    public void MissingOrEmptySha256IsRejected()
    {
        Assert.Null(UpdateManifest.TryParse(
            """{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","signature":"aa"}"""));
        Assert.Null(UpdateManifest.TryParse(
            """{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":""}"""));
        Assert.Null(UpdateManifest.TryParse(
            """{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"ABC"}"""));
    }

    [Fact]
    public void MissingSignatureParsesButIsNotTrusted()
    {
        var sha = new string('b', 64);
        var manifest = UpdateManifest.TryParse(
            $$"""{"version":"1.2.3","url":"https://example.test/ZnakScanBridge.exe","sha256":"{{sha}}"}""");

        Assert.NotNull(manifest);
        Assert.Equal("", manifest!.Signature);
        Assert.False(UpdateVerifier.VerifyManifest(manifest, TestUpdateSigning.PublicKeyHex));
    }

    [Fact]
    public void LowercasesSha256AndSignature()
    {
        var sha = new string('a', 64);
        var url = "https://example.test/b.exe";
        var signature = TestUpdateSigning.Sign("1.3.0", url, sha).ToUpperInvariant();
        var manifest = UpdateManifest.TryParse(
            $$"""{"version":"1.3.0","url":"{{url}}","sha256":"{{sha.ToUpperInvariant()}}","signature":"{{signature}}"}""");

        Assert.NotNull(manifest);
        Assert.Equal(sha, manifest!.Sha256);
        Assert.Equal(signature.ToLowerInvariant(), manifest.Signature);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"version":"1.2.2"}""")]
    [InlineData("""{"version":"1.2.2","url":"/relative.exe"}""")]
    [InlineData("""{"version":"1.2.2","url":"ftp://example.test/b.exe"}""")]
    [InlineData("""{"version":"1.2.2","url":"http://example.test/b.exe"}""")]
    [InlineData("""{"version":"nope","url":"https://example.test/b.exe"}""")]
    [InlineData("""{"version":"1.2.2","url":"https://example.test/b.exe","sha256":"zz"}""")]
    [InlineData("""{"version":"1.2.2","url":"https://example.test/b.exe","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","signature":"not-hex"}""")]
    [InlineData("not json")]
    public void RejectsBadManifest(string json)
    {
        Assert.Null(UpdateManifest.TryParse(json));
    }

    [Fact]
    public void AcceptsLoopbackHttpForLocalMirror()
    {
        var sha = new string('c', 64);
        var url = "http://127.0.0.1:8080/ZnakScanBridge.exe";
        var manifest = UpdateManifest.TryParse(TestUpdateSigning.Manifest("9.9.9", url, sha));
        Assert.NotNull(manifest);
        Assert.Equal(url, manifest!.Url);
    }

    [Fact]
    public void RejectsManifestWhenSignedFieldIsChanged()
    {
        var sha = new string('a', 64);
        var url = "https://example.test/ZnakScanBridge.exe";
        var version = "1.2.2";
        var signature = TestUpdateSigning.Sign(version, url, sha);

        string Body(string v, string u, string s) =>
            $$"""{"version":"{{v}}","url":"{{u}}","sha256":"{{s}}","signature":"{{signature}}"}""";

        // Baseline is trusted.
        Assert.True(UpdateVerifier.VerifyManifest(
            UpdateManifest.TryParse(Body(version, url, sha)), TestUpdateSigning.PublicKeyHex));

        // Any changed byte of version/url/sha256 breaks the signature.
        Assert.False(UpdateVerifier.VerifyManifest(
            UpdateManifest.TryParse(Body("2.0.0", url, sha)), TestUpdateSigning.PublicKeyHex));
        Assert.False(UpdateVerifier.VerifyManifest(
            UpdateManifest.TryParse(Body(version, "https://evil.test/ZnakScanBridge.exe", sha)),
            TestUpdateSigning.PublicKeyHex));
        Assert.False(UpdateVerifier.VerifyManifest(
            UpdateManifest.TryParse(Body(version, url, new string('b', 64))),
            TestUpdateSigning.PublicKeyHex));
    }
}

public sealed class UpdateVerifierTests
{
    [Fact]
    public void MatchesCorrectHash()
    {
        using var dir = new TempDir("update-verify");
        var path = dir.Combine("payload.exe");
        File.WriteAllText(path, "bridge-binary");

        var expected = TestFiles.Sha256Hex("bridge-binary");
        Assert.True(UpdateVerifier.Matches(path, expected));
        Assert.True(UpdateVerifier.Matches(path, expected.ToUpperInvariant()));
        Assert.True(UpdateVerifier.Matches(path, " " + expected + " "));
    }

    [Fact]
    public void RejectsWrongHash()
    {
        using var dir = new TempDir("update-verify-bad");
        var path = dir.Combine("payload.exe");
        File.WriteAllText(path, "bridge-binary");

        Assert.False(UpdateVerifier.Matches(path, TestFiles.Sha256Hex("other")));
    }

    [Fact]
    public void RejectsEmptyHash()
    {
        using var dir = new TempDir("update-verify-empty");
        var path = dir.Combine("payload.exe");
        File.WriteAllText(path, "bridge-binary");

        // No hash = no trust: an update without a checksum must never be installed.
        Assert.False(UpdateVerifier.Matches(path, ""));
        Assert.False(UpdateVerifier.Matches(path, null));
        Assert.False(UpdateVerifier.Matches(path, "   "));
    }

    [Fact]
    public void VerifiesEd25519Signature()
    {
        const string payload = "1.2.2|https://example.test/ZnakScanBridge.exe|abc";
        var signature = TestUpdateSigning.Sign(
            "1.2.2", "https://example.test/ZnakScanBridge.exe", "abc");

        Assert.True(UpdateVerifier.VerifySignature(payload, signature, TestUpdateSigning.PublicKeyHex));
        Assert.False(UpdateVerifier.VerifySignature(payload + "x", signature, TestUpdateSigning.PublicKeyHex));
        Assert.False(UpdateVerifier.VerifySignature(payload, new string('0', 128), TestUpdateSigning.PublicKeyHex));
        Assert.False(UpdateVerifier.VerifySignature(payload, "zz", TestUpdateSigning.PublicKeyHex));
    }

    [Fact]
    public void RejectsManifestWithEmptyShaOrForeignKey()
    {
        var sha = new string('a', 64);
        var url = "https://example.test/ZnakScanBridge.exe";
        var manifest = UpdateManifest.TryParse(TestUpdateSigning.Manifest("1.2.2", url, sha));

        Assert.NotNull(manifest);
        Assert.True(UpdateVerifier.VerifyManifest(manifest, TestUpdateSigning.PublicKeyHex));

        // The production key does not know the test signature.
        Assert.False(UpdateVerifier.VerifyManifest(manifest));

        var noHash = new UpdateManifest(new BridgeVersion(1, 2, 2), url, "", manifest!.Signature);
        Assert.False(UpdateVerifier.VerifyManifest(noHash, TestUpdateSigning.PublicKeyHex));
    }
}

public sealed class UpdateInstallerTests
{
    [Fact]
    public void SwapsExeAndKeepsBackup()
    {
        using var dir = new TempDir("update-install");
        var exe = dir.Combine("ZnakScanBridge.exe");
        var downloaded = dir.Combine("ZnakScanBridge-1.2.2.exe");
        File.WriteAllText(exe, "old");
        File.WriteAllText(downloaded, "new");

        var result = UpdateInstaller.Apply(exe, downloaded);

        Assert.True(result.Ok, result.Message);
        Assert.False(result.Restored);
        Assert.Equal("new", File.ReadAllText(exe));
        Assert.Equal("old", File.ReadAllText(exe + ".old"));
        Assert.False(File.Exists(downloaded));

        var message = UpdateInstaller.CleanupBackup(exe);
        Assert.NotNull(message);
        Assert.False(File.Exists(exe + ".old"));
        Assert.Equal("new", File.ReadAllText(exe));

        Assert.Null(UpdateInstaller.CleanupBackup(exe));
    }

    [Fact]
    public void ReplacesStaleBackupFromEarlierRun()
    {
        using var dir = new TempDir("update-install-stale");
        var exe = dir.Combine("ZnakScanBridge.exe");
        var downloaded = dir.Combine("new.exe");
        File.WriteAllText(exe, "old");
        File.WriteAllText(exe + ".old", "even-older");
        File.WriteAllText(downloaded, "new");

        var result = UpdateInstaller.Apply(exe, downloaded);

        Assert.True(result.Ok, result.Message);
        Assert.Equal("new", File.ReadAllText(exe));
        Assert.Equal("old", File.ReadAllText(exe + ".old"));
    }

    [Fact]
    public void FailsWhenExeIsLocked()
    {
        using var dir = new TempDir("update-install-locked");
        var exe = dir.Combine("ZnakScanBridge.exe");
        var downloaded = dir.Combine("new.exe");
        File.WriteAllText(exe, "old");
        File.WriteAllText(downloaded, "new");

        // No FileShare.Delete → the running-image rename is refused.
        using (var locked = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = UpdateInstaller.Apply(exe, downloaded);

            Assert.False(result.Ok);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
            Assert.Contains("ZnakScanBridge.exe", result.Message);
            Assert.False(File.Exists(exe + ".old"));
        }

        Assert.Equal("old", File.ReadAllText(exe));
        Assert.True(File.Exists(downloaded));
    }

    [Fact]
    public void FailsWhenDownloadedFileMissing()
    {
        using var dir = new TempDir("update-install-missing");
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "old");

        var result = UpdateInstaller.Apply(exe, dir.Combine("absent.exe"));

        Assert.False(result.Ok);
        Assert.Equal("old", File.ReadAllText(exe));
    }
}

public sealed class UpdateRollbackTests
{
    private const string UpdateUrl = "https://example.test/ZnakScanBridge.exe";

    private sealed class FakeFeed : IUpdateFeed
    {
        public string Manifest { get; set; } = "";
        public byte[] Payload { get; set; } = Array.Empty<byte>();

        public Task<string> GetManifestAsync(CancellationToken ct) => Task.FromResult(Manifest);

        public Task DownloadToAsync(string url, string destinationPath, CancellationToken ct)
        {
            File.WriteAllBytes(destinationPath, Payload);
            return Task.CompletedTask;
        }
    }

    private static UpdateServiceOptions Options(
        TempDir dir,
        FakeFeed feed,
        string current,
        TestClock? clock = null,
        TimeSpan? confirmDelay = null) => new()
        {
            CurrentVersion = current,
            TargetExePath = dir.Combine("ZnakScanBridge.exe"),
            DownloadDirectory = dir.Combine("update"),
            Feed = feed,
            Activity = new TransferActivity(),
            Enabled = false,
            UpdatePublicKeyHex = TestUpdateSigning.PublicKeyHex,
            Time = clock ?? TimeProvider.System,
            ConfirmGoodDelay = confirmDelay ?? TimeSpan.FromSeconds(30),
        };

    private static async Task<(TempDir Dir, byte[] Payload, FakeFeed Feed)> ApplyUpdateAsync(string name)
    {
        var dir = new TempDir(name);
        var payload = System.Text.Encoding.UTF8.GetBytes("new-bridge-binary-1.2.2");
        var sha = TestFiles.Sha256Hex(payload);
        var feed = new FakeFeed
        {
            Manifest = TestUpdateSigning.Manifest("1.2.2", UpdateUrl, sha),
            Payload = payload,
        };
        File.WriteAllText(dir.Combine("ZnakScanBridge.exe"), "old-binary");

        var clock = new TestClock();
        var options = Options(dir, feed, "1.2.1", clock);
        options = new UpdateServiceOptions
        {
            CurrentVersion = options.CurrentVersion,
            TargetExePath = options.TargetExePath,
            DownloadDirectory = options.DownloadDirectory,
            Feed = options.Feed,
            Activity = options.Activity,
            Enabled = true,
            UpdatePublicKeyHex = options.UpdatePublicKeyHex,
            Time = options.Time,
            ConfirmGoodDelay = options.ConfirmGoodDelay,
        };

        using var oldVersion = new UpdateService(options);
        var state = await oldVersion.CheckNowAsync();
        Assert.Equal(UpdateStatus.Ready, state.Status);
        var applied = oldVersion.TryApplyOnExit(TimeSpan.Zero);
        Assert.Equal(UpdateApplyStatus.Ok, applied.Status);
        return (dir, payload, feed);
    }

    [Fact]
    public async Task ApplyKeepsBackupAndMarkerUntilNewVersionConfirms()
    {
        var (dir, payload, feed) = await ApplyUpdateAsync("update-rollback-confirm");
        using var _ = dir;

        var exe = dir.Combine("ZnakScanBridge.exe");
        var backup = exe + ".old";
        var marker = Path.Combine(dir.Combine("update"), UpdateDefaults.SwapMarkerFileName);

        Assert.Equal(payload, File.ReadAllBytes(exe));
        Assert.Equal("old-binary", File.ReadAllText(backup));
        Assert.True(File.Exists(marker));

        var clock = new TestClock();
        var newOptions = Options(dir, feed, "1.2.2", clock);
        using var newVersion = new UpdateService(newOptions);
        newVersion.PrepareStartup();

        Assert.False(newVersion.StartupRollbackApplied);
        Assert.True(File.Exists(backup), "backup must survive until confirmation");
        using (var doc = JsonDocument.Parse(File.ReadAllText(marker)))
        {
            Assert.True(doc.RootElement.TryGetProperty("startAttemptAt", out var started));
            Assert.Equal(clock.UtcNow, started.GetDateTimeOffset());
        }

        Assert.True(newVersion.ConfirmGoodStartup());
        Assert.False(File.Exists(backup));
        Assert.False(File.Exists(marker));
        Assert.Equal(payload, File.ReadAllBytes(exe));
    }

    [Fact]
    public async Task UnconfirmedNewVersionIsRolledBackOnNextStart()
    {
        var (dir, _, feed) = await ApplyUpdateAsync("update-rollback-crash");
        using var _ = dir;

        var exe = dir.Combine("ZnakScanBridge.exe");
        var backup = exe + ".old";
        var marker = Path.Combine(dir.Combine("update"), UpdateDefaults.SwapMarkerFileName);

        // First start of the new version: records the attempt, not yet confirmed.
        var clock = new TestClock();
        using (var firstNew = new UpdateService(Options(dir, feed, "1.2.2", clock)))
        {
            firstNew.PrepareStartup();
            Assert.False(firstNew.StartupRollbackApplied);
            Assert.True(File.Exists(backup));
            Assert.True(File.Exists(marker));
        }

        // Simulated crash before confirmation: the marker still has startAttemptAt.
        clock.Advance(TimeSpan.FromSeconds(10));
        using var secondNew = new UpdateService(Options(dir, feed, "1.2.2", clock));
        secondNew.PrepareStartup();

        Assert.True(secondNew.StartupRollbackApplied);
        Assert.Equal("old-binary", File.ReadAllText(exe));
        Assert.False(File.Exists(backup));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task MarkerWithoutStartAttempt_OlderThanGrace_RollsBack()
    {
        var (dir, _, feed) = await ApplyUpdateAsync("update-rollback-stale-marker");
        using var dirScope = dir;

        var exe = dir.Combine("ZnakScanBridge.exe");
        var backup = exe + ".old";
        var marker = Path.Combine(dir.Combine("update"), UpdateDefaults.SwapMarkerFileName);
        DateTimeOffset swappedAt;
        using (var doc = JsonDocument.Parse(File.ReadAllText(marker)))
        {
            Assert.True(!doc.RootElement.TryGetProperty("startAttemptAt", out var started) ||
                        started.ValueKind == JsonValueKind.Null);
            swappedAt = doc.RootElement.GetProperty("appliedAt").GetDateTimeOffset();
        }

        var clock = new TestClock { UtcNow = swappedAt.AddSeconds(31) };
        using var brokenNew = new UpdateService(Options(dir, feed, "1.2.2", clock));
        brokenNew.PrepareStartup();

        Assert.True(brokenNew.StartupRollbackApplied);
        Assert.Equal("old-binary", File.ReadAllText(exe));
        Assert.False(File.Exists(backup));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task MarkerWithoutStartAttempt_Fresh_IsFirstAttempt()
    {
        var (dir, payload, feed) = await ApplyUpdateAsync("update-rollback-fresh-marker");
        using var dirScope = dir;

        var exe = dir.Combine("ZnakScanBridge.exe");
        var backup = exe + ".old";
        var marker = Path.Combine(dir.Combine("update"), UpdateDefaults.SwapMarkerFileName);
        DateTimeOffset swappedAt;
        using (var doc = JsonDocument.Parse(File.ReadAllText(marker)))
        {
            Assert.True(!doc.RootElement.TryGetProperty("startAttemptAt", out var started) ||
                        started.ValueKind == JsonValueKind.Null);
            swappedAt = doc.RootElement.GetProperty("appliedAt").GetDateTimeOffset();
        }

        var clock = new TestClock { UtcNow = swappedAt.AddSeconds(5) };
        using var newVersion = new UpdateService(Options(dir, feed, "1.2.2", clock));
        newVersion.PrepareStartup();

        Assert.False(newVersion.StartupRollbackApplied);
        Assert.Equal(payload, File.ReadAllBytes(exe));
        Assert.True(File.Exists(backup));
        using (var doc = JsonDocument.Parse(File.ReadAllText(marker)))
        {
            Assert.True(doc.RootElement.TryGetProperty("startAttemptAt", out var started));
            Assert.Equal(clock.UtcNow, started.GetDateTimeOffset());
        }
    }

    [Fact]
    public void RestoreBackupWorksDirectly()
    {
        using var dir = new TempDir("update-restore-backup");
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "new-broken");
        File.WriteAllText(exe + ".old", "old-good");

        var result = UpdateInstaller.RestoreBackup(exe);

        Assert.True(result.Ok, result.Message);
        Assert.True(result.Restored);
        Assert.Equal("old-good", File.ReadAllText(exe));
        Assert.False(File.Exists(exe + ".old"));
    }
}

public sealed class TransferActivityTests
{
    [Fact]
    public void TracksActiveTransfers()
    {
        var activity = new TransferActivity();
        Assert.False(activity.IsActive);
        Assert.True(activity.WaitForIdle(TimeSpan.Zero));

        var first = activity.Track("relay-send");
        var second = activity.Track("result-upload");
        Assert.True(activity.IsActive);
        Assert.Equal(2, activity.ActiveCount);
        Assert.False(activity.WaitForIdle(TimeSpan.Zero));

        first.Dispose();
        first.Dispose(); // idempotent
        Assert.True(activity.IsActive);
        Assert.Equal(1, activity.ActiveCount);

        second.Dispose();
        Assert.False(activity.IsActive);
        Assert.True(activity.WaitForIdle(TimeSpan.FromMilliseconds(100)));
    }
}

public sealed class UpdateServiceTests
{
    private const string UpdateUrl = "https://example.test/ZnakScanBridge.exe";

    private sealed class FakeFeed : IUpdateFeed
    {
        public string Manifest { get; set; } = "";
        public byte[] Payload { get; set; } = Array.Empty<byte>();
        public Exception? ManifestError { get; set; }
        public Exception? DownloadError { get; set; }
        public int DownloadFailuresRemaining { get; set; }
        public int ManifestCalls { get; private set; }
        public int DownloadCalls { get; private set; }
        public TimeSpan ManifestDelay { get; set; } = TimeSpan.Zero;
        public TimeSpan DownloadDelay { get; set; } = TimeSpan.Zero;

        public async Task<string> GetManifestAsync(CancellationToken ct)
        {
            ManifestCalls++;
            if (ManifestDelay > TimeSpan.Zero)
                await Task.Delay(ManifestDelay, ct);
            if (ManifestError is not null)
                throw ManifestError;
            return Manifest;
        }

        public async Task DownloadToAsync(string url, string destinationPath, CancellationToken ct)
        {
            DownloadCalls++;
            if (DownloadDelay > TimeSpan.Zero)
                await Task.Delay(DownloadDelay, ct);
            if (DownloadError is not null)
                throw DownloadError;
            if (DownloadFailuresRemaining > 0)
            {
                DownloadFailuresRemaining--;
                File.WriteAllBytes(destinationPath, new byte[] { 1, 2, 3 });
                throw new IOException("temporary download failure");
            }
            File.WriteAllBytes(destinationPath, Payload);
        }
    }

    private static UpdateServiceOptions Options(
        TempDir dir,
        FakeFeed feed,
        TransferActivity activity,
        string current = "1.2.1",
        Func<string, bool>? verifyRunnable = null) => new()
        {
            CurrentVersion = current,
            TargetExePath = dir.Combine("ZnakScanBridge.exe"),
            DownloadDirectory = dir.Combine("update"),
            Feed = feed,
            Activity = activity,
            Enabled = true,
            UpdatePublicKeyHex = TestUpdateSigning.PublicKeyHex,
            VerifyRunnable = verifyRunnable,
        };

    private static UpdateServiceOptions SecondOptions(
        TempDir dir,
        FakeFeed feed,
        TransferActivity activity,
        string current = "1.2.1") => new()
        {
            CurrentVersion = current,
            TargetExePath = dir.Combine("ZnakScanBridge.exe"),
            DownloadDirectory = dir.Combine("update"),
            Feed = feed,
            Activity = activity,
            Enabled = false,
            UpdatePublicKeyHex = TestUpdateSigning.PublicKeyHex,
        };

    private static (byte[] Payload, string Sha) BuildPayload()
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("new-bridge-binary-1.2.2");
        return (payload, TestFiles.Sha256Hex(payload));
    }

    private static string SignedManifest(string version, byte[] payload) =>
        TestUpdateSigning.Manifest(version, UpdateUrl, TestFiles.Sha256Hex(payload));

    [Fact]
    public async Task DownloadsNewerVersionAndBecomesReady()
    {
        using var dir = new TempDir("update-service");
        var (payload, _) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Ready, state.Status);
        Assert.Equal("1.2.2", state.Version);
        Assert.NotNull(state.FilePath);
        Assert.True(File.Exists(state.FilePath));
        Assert.Equal(payload, File.ReadAllBytes(state.FilePath!));
        Assert.True(service.HasPendingUpdate);
        Assert.Contains("установится автоматически", state.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(dir.Combine("update"), "pending.json")));
        Assert.False(File.Exists(state.FilePath + ".part"));

        var pending = File.ReadAllText(Path.Combine(dir.Combine("update"), "pending.json"));
        Assert.Contains("\"signature\"", pending);
        Assert.Contains("\"url\"", pending);
    }

    [Fact]
    public async Task ConcurrentChecks_AreSerialized_AndOnlyOneDownloadHappens()
    {
        using var dir = new TempDir("update-service-concurrent");
        var (payload, _) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
            ManifestDelay = TimeSpan.FromMilliseconds(50),
            DownloadDelay = TimeSpan.FromMilliseconds(50),
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var tasks = Enumerable.Range(0, 4).Select(_ => service.CheckNowAsync()).ToArray();
        var states = await Task.WhenAll(tasks);

        Assert.All(states, s => Assert.Equal(UpdateStatus.Ready, s.Status));
        Assert.Equal(1, feed.ManifestCalls);
        Assert.Equal(1, feed.DownloadCalls);
        var updateDir = dir.Combine("update");
        Assert.Empty(Directory.GetFiles(updateDir, "*.part"));
        Assert.Single(Directory.GetFiles(updateDir, "ZnakScanBridge-1.2.2.exe"));
    }

    [Fact]
    public async Task ConcurrentCheck_AfterFailedAttempt_RetriesWithFreshTemp()
    {
        using var dir = new TempDir("update-service-concurrent-retry");
        var (payload, _) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
            DownloadFailuresRemaining = 1,
            DownloadDelay = TimeSpan.FromMilliseconds(40),
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var first = service.CheckNowAsync();
        var second = service.CheckNowAsync();
        var states = await Task.WhenAll(first, second);

        Assert.Equal(UpdateStatus.Failed, states[0].Status);
        Assert.Equal(UpdateStatus.Ready, states[1].Status);
        Assert.Equal(2, feed.ManifestCalls);
        Assert.Equal(2, feed.DownloadCalls);
        Assert.Empty(Directory.GetFiles(dir.Combine("update"), "*.part"));
        Assert.Equal(payload, File.ReadAllBytes(states[1].FilePath!));
    }

    [Fact]
    public async Task RejectsAndDeletesOnShaMismatch()
    {
        using var dir = new TempDir("update-service-sha");
        var (payload, _) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = TestUpdateSigning.Manifest("1.2.2", UpdateUrl, new string('0', 64)),
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Failed, state.Status);
        Assert.Contains("сумма", state.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.False(service.HasPendingUpdate);

        var updateDir = dir.Combine("update");
        if (Directory.Exists(updateDir))
        {
            Assert.Empty(Directory.GetFiles(updateDir, "*.exe"));
            Assert.Empty(Directory.GetFiles(updateDir, "*.part"));
        }
        Assert.False(File.Exists(Path.Combine(updateDir, "pending.json")));
    }

    [Fact]
    public async Task RejectsMissingShaWithoutDownloading()
    {
        using var dir = new TempDir("update-service-nosha");
        var feed = new FakeFeed
        {
            Manifest = """{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":""}""",
            Payload = new byte[] { 1, 2, 3 },
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Failed, state.Status);
        Assert.Equal(0, feed.DownloadCalls);
        Assert.False(service.HasPendingUpdate);
    }

    [Fact]
    public async Task RejectsUnsignedManifestWithoutDownloading()
    {
        using var dir = new TempDir("update-service-unsigned");
        var (payload, sha) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"{{UpdateUrl}}","sha256":"{{sha}}"}""",
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Failed, state.Status);
        Assert.Contains("подпис", state.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, feed.DownloadCalls);
        Assert.False(service.HasPendingUpdate);
    }

    [Fact]
    public async Task RejectsBadSignatureWithoutDownloading()
    {
        using var dir = new TempDir("update-service-badsig");
        var (payload, sha) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"{{UpdateUrl}}","sha256":"{{sha}}","signature":"{{new string('0', 128)}}"}""",
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Failed, state.Status);
        Assert.Contains("подпис", state.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, feed.DownloadCalls);
    }

    [Fact]
    public async Task RejectsManifestSignedForAnotherUrl()
    {
        using var dir = new TempDir("update-service-url");
        var (payload, sha) = BuildPayload();
        var signature = TestUpdateSigning.Sign("1.2.2", "https://example.test/original.exe", sha);
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"{{UpdateUrl}}","sha256":"{{sha}}","signature":"{{signature}}"}""",
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Failed, state.Status);
        Assert.Contains("подпис", state.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, feed.DownloadCalls);
    }

    [Theory]
    [InlineData("1.2.1")]
    [InlineData("1.2.0")]
    [InlineData("1.1.9")]
    public async Task DoesNotDownloadWhenCurrentVersionIsNewerOrEqual(string published)
    {
        using var dir = new TempDir("update-service-same");
        var (payload, _) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = SignedManifest(published, payload),
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Idle, state.Status);
        Assert.Equal(0, feed.DownloadCalls);
        Assert.False(service.HasPendingUpdate);
    }

    [Fact]
    public async Task ReportsFailureWhenManifestIsBroken()
    {
        using var dir = new TempDir("update-service-bad");
        var feed = new FakeFeed { Manifest = "<html>oops</html>" };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Failed, state.Status);
        Assert.Equal(0, feed.DownloadCalls);
    }

    [Fact]
    public async Task ReportsFailureWhenDownloadFails()
    {
        using var dir = new TempDir("update-service-dl");
        var (payload, _) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            DownloadError = new IOException("сеть недоступна"),
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Failed, state.Status);
        Assert.False(service.HasPendingUpdate);
    }

    [Fact]
    public async Task AppliesDownloadedUpdateOnExit()
    {
        using var dir = new TempDir("update-service-apply");
        var (payload, _) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "old-binary");
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));
        await service.CheckNowAsync();

        var result = service.TryApplyOnExit(TimeSpan.Zero);

        Assert.Equal(UpdateApplyStatus.Ok, result.Status);
        Assert.Equal("1.2.2", result.Version);
        Assert.Equal(payload, File.ReadAllBytes(exe));
        Assert.Equal("old-binary", File.ReadAllText(exe + ".old"));
        Assert.False(File.Exists(Path.Combine(dir.Combine("update"), "pending.json")));
        Assert.False(File.Exists(Path.Combine(dir.Combine("update"), "ZnakScanBridge-1.2.2.exe")));
    }

    [Fact]
    public async Task DefersApplyWhileTransferIsActive()
    {
        using var dir = new TempDir("update-service-busy");
        var (payload, _) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "old-binary");
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));
        await service.CheckNowAsync();

        UpdateApplyResult deferred;
        using (activity.Track("relay-send"))
        {
            deferred = service.TryApplyOnExit(TimeSpan.FromMilliseconds(50));
        }

        Assert.Equal(UpdateApplyStatus.Deferred, deferred.Status);
        Assert.Equal("old-binary", File.ReadAllText(exe));
        Assert.False(File.Exists(exe + ".old"));
        Assert.True(service.HasPendingUpdate);

        var applied = service.TryApplyOnExit(TimeSpan.Zero);
        Assert.Equal(UpdateApplyStatus.Ok, applied.Status);
        Assert.Equal(payload, File.ReadAllBytes(exe));
    }

    [Fact]
    public void ApplyWithoutPendingUpdateIsNotReady()
    {
        using var dir = new TempDir("update-service-none");
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, new FakeFeed(), activity));

        var result = service.TryApplyOnExit();

        Assert.Equal(UpdateApplyStatus.NotReady, result.Status);
    }

    [Fact]
    public async Task RestoresPendingUpdateAndCleansBackupOnNextStart()
    {
        using var dir = new TempDir("update-service-restore");
        var (payload, _) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "current-binary");
        File.WriteAllText(exe + ".old", "previous-binary");

        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
        };
        var activity = new TransferActivity();

        using (var first = new UpdateService(Options(dir, feed, activity)))
        {
            var downloaded = await first.CheckNowAsync();
            Assert.Equal(UpdateStatus.Ready, downloaded.Status);
        }

        // A second run must find the pending file without re-downloading.
        using var second = new UpdateService(SecondOptions(dir, feed, activity));
        second.Start();

        var state = second.State;
        Assert.Equal(UpdateStatus.Ready, state.Status);
        Assert.Equal("1.2.2", state.Version);
        Assert.NotNull(state.FilePath);
        Assert.False(File.Exists(exe + ".old"), "*.exe.old from the previous run must be removed on start");

        var applied = second.TryApplyOnExit(TimeSpan.Zero);
        Assert.Equal(UpdateApplyStatus.Ok, applied.Status);
        Assert.Equal(payload, File.ReadAllBytes(exe));
    }

    [Fact]
    public async Task DoesNotRestorePendingForOlderVersion()
    {
        using var dir = new TempDir("update-service-old-pending");
        var (payload, _) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "current-binary");

        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
        };
        var activity = new TransferActivity();
        using (var first = new UpdateService(Options(dir, feed, activity)))
            await first.CheckNowAsync();

        // The app was already upgraded manually: the pending 1.2.2 is not newer.
        using var second = new UpdateService(SecondOptions(dir, feed, activity, current: "1.2.3"));
        second.Start();

        Assert.NotEqual(UpdateStatus.Ready, second.State.Status);
    }

    [Fact]
    public async Task FailedApplyKeepsPendingUpdateForNextTime()
    {
        using var dir = new TempDir("update-service-fail-apply");
        var (payload, _) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "current-binary");
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));
        await service.CheckNowAsync();

        UpdateApplyResult result;
        using (new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = service.TryApplyOnExit(TimeSpan.Zero);

        Assert.Equal(UpdateApplyStatus.Failed, result.Status);
        Assert.Equal("current-binary", File.ReadAllText(exe));
        Assert.True(service.HasPendingUpdate);
        var state = service.State;
        Assert.Equal(UpdateStatus.Ready, state.Status);
        Assert.True(File.Exists(state.FilePath));
    }

    [Fact]
    public async Task RestoreRejectsTamperedDownloadedFile()
    {
        using var dir = new TempDir("update-service-restore-tamper");
        var (payload, _) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "current-binary");
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
        };
        var activity = new TransferActivity();

        string downloaded;
        using (var first = new UpdateService(Options(dir, feed, activity)))
        {
            var state = await first.CheckNowAsync();
            downloaded = state.FilePath!;
        }

        File.WriteAllText(downloaded, "tampered-after-download");

        using var second = new UpdateService(SecondOptions(dir, feed, activity));
        second.Start();

        Assert.NotEqual(UpdateStatus.Ready, second.State.Status);
        Assert.False(second.HasPendingUpdate);
        Assert.False(File.Exists(Path.Combine(dir.Combine("update"), "pending.json")));
        Assert.Equal("current-binary", File.ReadAllText(exe));

        // A further restore attempt must not resurrect the rejected update either.
        using var third = new UpdateService(SecondOptions(dir, feed, activity));
        third.Start();
        Assert.NotEqual(UpdateStatus.Ready, third.State.Status);
        Assert.False(third.HasPendingUpdate);
    }

    [Fact]
    public void RestoreRejectsLegacyPendingWithoutSignature()
    {
        using var dir = new TempDir("update-service-restore-legacy");
        var (payload, sha) = BuildPayload();
        var updateDir = dir.Combine("update");
        Directory.CreateDirectory(updateDir);
        var file = Path.Combine(updateDir, "ZnakScanBridge-1.2.2.exe");
        File.WriteAllBytes(file, payload);

        var pending = JsonSerializer.Serialize(new
        {
            Version = "1.2.2",
            File = file,
            Sha256 = sha,
        });
        File.WriteAllText(Path.Combine(updateDir, "pending.json"), pending);

        var activity = new TransferActivity();
        using var service = new UpdateService(SecondOptions(dir, new FakeFeed(), activity));
        service.Start();

        Assert.NotEqual(UpdateStatus.Ready, service.State.Status);
        Assert.False(service.HasPendingUpdate);
        Assert.False(File.Exists(Path.Combine(updateDir, "pending.json")));
        Assert.True(File.Exists(file), "a legacy pending record is dropped, but the file is not deleted blindly");
    }

    [Fact]
    public async Task ApplyRejectsFileTamperedAfterDownload()
    {
        using var dir = new TempDir("update-service-apply-tamper");
        var (payload, _) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "old-binary");
        var feed = new FakeFeed
        {
            Manifest = SignedManifest("1.2.2", payload),
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();
        Assert.Equal(UpdateStatus.Ready, state.Status);
        File.WriteAllText(state.FilePath!, "tampered-right-before-exit");

        var result = service.TryApplyOnExit(TimeSpan.Zero);

        Assert.Equal(UpdateApplyStatus.Failed, result.Status);
        Assert.Contains("сумма", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old-binary", File.ReadAllText(exe));
        Assert.False(File.Exists(exe + ".old"));
        Assert.False(File.Exists(Path.Combine(dir.Combine("update"), "pending.json")));
        Assert.False(File.Exists(state.FilePath));
    }
}

public sealed class UpdateIdleApplyTests
{
    private const string UpdateUrl = "https://example.test/ZnakScanBridge.exe";

    private sealed class FakeFeed : IUpdateFeed
    {
        public string Manifest { get; set; } = "";
        public byte[] Payload { get; set; } = Array.Empty<byte>();

        public Task<string> GetManifestAsync(CancellationToken ct) => Task.FromResult(Manifest);

        public Task DownloadToAsync(string url, string destinationPath, CancellationToken ct)
        {
            File.WriteAllBytes(destinationPath, Payload);
            return Task.CompletedTask;
        }
    }

    private static (TempDir Dir, FakeFeed Feed, UpdateServiceOptions Options) Setup(
        string name, Func<bool> isIdle)
    {
        var dir = new TempDir(name);
        var payload = System.Text.Encoding.UTF8.GetBytes("new-bridge-binary-1.2.2");
        var sha = TestFiles.Sha256Hex(payload);
        var feed = new FakeFeed
        {
            Manifest = TestUpdateSigning.Manifest("1.2.2", UpdateUrl, sha),
            Payload = payload,
        };
        var options = new UpdateServiceOptions
        {
            CurrentVersion = "1.2.1",
            TargetExePath = dir.Combine("ZnakScanBridge.exe"),
            DownloadDirectory = dir.Combine("update"),
            Feed = feed,
            Activity = new TransferActivity(),
            Enabled = true,
            UpdatePublicKeyHex = TestUpdateSigning.PublicKeyHex,
            WaitForIdleBeforeDownload = TimeSpan.Zero,
            IsIdle = isIdle,
            IdleApplyDelay = TimeSpan.FromMilliseconds(50),
            IdleCheckInterval = TimeSpan.FromMilliseconds(20),
        };
        return (dir, feed, options);
    }

    [Fact]
    public async Task RaisesIdleApplyReadyAfterQuietPeriod()
    {
        var (dir, _, options) = Setup("idle-apply-ready", () => true);
        using var _ = dir;
        var ready = new TaskCompletionSource<UpdateState>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new UpdateService(options);
        service.IdleApplyReady += state => ready.TrySetResult(state);

        service.Start();

        var fired = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("1.2.2", fired.Version);
        Assert.Equal(UpdateStatus.Ready, fired.Status);
    }

    [Fact]
    public async Task DoesNotRaiseWhileExchangeIsActive()
    {
        var (dir, _, options) = Setup("idle-apply-busy", () => false);
        using var _ = dir;
        var ready = new TaskCompletionSource<UpdateState>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new UpdateService(options);
        service.IdleApplyReady += state => ready.TrySetResult(state);

        service.Start();

        await Task.Delay(700);
        Assert.False(ready.Task.IsCompleted);
        Assert.Equal(UpdateStatus.Ready, service.State.Status);
    }

    [Fact]
    public async Task ApplyIsPostponedWhenDownloadedExeDoesNotStart()
    {
        using var dir = new TempDir("idle-apply-verify");
        var payload = System.Text.Encoding.UTF8.GetBytes("new-bridge-binary-1.2.2");
        var sha = TestFiles.Sha256Hex(payload);
        var manifest = TestUpdateSigning.Manifest(
            "1.2.2", "https://example.test/ZnakScanBridge.exe", sha);
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "old-binary");

        var feed = new FakeFeed { Manifest = manifest, Payload = payload };
        var options = new UpdateServiceOptions
        {
            CurrentVersion = "1.2.1",
            TargetExePath = exe,
            DownloadDirectory = dir.Combine("update"),
            Feed = feed,
            Activity = new TransferActivity(),
            Enabled = true,
            UpdatePublicKeyHex = TestUpdateSigning.PublicKeyHex,
            VerifyRunnable = _ => false,
        };
        using var service = new UpdateService(options);

        var state = await service.CheckNowAsync();
        Assert.Equal(UpdateStatus.Ready, state.Status);

        var result = service.TryApplyOnExit(TimeSpan.Zero);

        Assert.Equal(UpdateApplyStatus.Deferred, result.Status);
        Assert.Equal("old-binary", File.ReadAllText(exe));
        Assert.Equal(UpdateStatus.Ready, service.State.Status);
        Assert.True(File.Exists(state.FilePath));
    }
}

