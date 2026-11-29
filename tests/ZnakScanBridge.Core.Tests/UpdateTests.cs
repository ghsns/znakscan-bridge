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
    public void ParsesEndpointBody()
    {
        var manifest = UpdateManifest.TryParse(
            """{"ok":true,"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"ABC"}""");

        // "ABC" is not a 64-char hex digest → the manifest is not trustworthy.
        Assert.Null(manifest);

        manifest = UpdateManifest.TryParse(
            """{"ok":true,"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":""}""");
        Assert.NotNull(manifest);
        Assert.Equal(new BridgeVersion(1, 2, 2), manifest!.Version);
        Assert.Equal("https://example.test/ZnakScanBridge.exe", manifest.Url);
        Assert.Equal("", manifest.Sha256);
    }

    [Fact]
    public void LowercasesSha256()
    {
        var sha = new string('a', 64).ToUpperInvariant();
        var manifest = UpdateManifest.TryParse(
            $$"""{"version":"1.3.0","url":"https://example.test/b.exe","sha256":"{{sha}}"}""");
        Assert.NotNull(manifest);
        Assert.Equal(sha.ToLowerInvariant(), manifest!.Sha256);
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
    [InlineData("not json")]
    public void RejectsBadManifest(string json)
    {
        Assert.Null(UpdateManifest.TryParse(json));
    }

    [Fact]
    public void AcceptsLoopbackHttpForLocalMirror()
    {
        var manifest = UpdateManifest.TryParse(
            """{"version":"9.9.9","url":"http://127.0.0.1:8080/ZnakScanBridge.exe"}""");
        Assert.NotNull(manifest);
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
    public void SkipsEmptyHash()
    {
        using var dir = new TempDir("update-verify-empty");
        var path = dir.Combine("payload.exe");
        File.WriteAllText(path, "bridge-binary");

        Assert.True(UpdateVerifier.Matches(path, ""));
        Assert.True(UpdateVerifier.Matches(path, null));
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
    private sealed class FakeFeed : IUpdateFeed
    {
        public string Manifest { get; set; } = "";
        public byte[] Payload { get; set; } = Array.Empty<byte>();
        public Exception? ManifestError { get; set; }
        public Exception? DownloadError { get; set; }
        public int DownloadCalls { get; private set; }

        public Task<string> GetManifestAsync(CancellationToken ct) =>
            ManifestError is null ? Task.FromResult(Manifest) : Task.FromException<string>(ManifestError);

        public Task DownloadToAsync(string url, string destinationPath, CancellationToken ct)
        {
            DownloadCalls++;
            if (DownloadError is not null)
                return Task.FromException(DownloadError);
            File.WriteAllBytes(destinationPath, Payload);
            return Task.CompletedTask;
        }
    }

    private static UpdateServiceOptions Options(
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
            Enabled = true,
        };

    private static (byte[] Payload, string Sha) BuildPayload()
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("new-bridge-binary-1.2.2");
        return (payload, TestFiles.Sha256Hex(payload));
    }

    [Fact]
    public async Task DownloadsNewerVersionAndBecomesReady()
    {
        using var dir = new TempDir("update-service");
        var (payload, sha) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"{{sha}}"}""",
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
        Assert.Contains("установится при закрытии", state.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(dir.Combine("update"), "pending.json")));
        Assert.False(File.Exists(state.FilePath + ".part"));
    }

    [Fact]
    public async Task RejectsAndDeletesOnShaMismatch()
    {
        using var dir = new TempDir("update-service-sha");
        var (payload, _) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"{{new string('0', 64)}}"}""",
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
    public async Task AcceptsMissingSha()
    {
        using var dir = new TempDir("update-service-nosha");
        var (payload, _) = BuildPayload();
        var feed = new FakeFeed
        {
            Manifest = """{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":""}""",
            Payload = payload,
        };
        var activity = new TransferActivity();
        using var service = new UpdateService(Options(dir, feed, activity));

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdateStatus.Ready, state.Status);
        Assert.True(File.Exists(state.FilePath));
    }

    [Theory]
    [InlineData("1.2.1")]
    [InlineData("1.2.0")]
    [InlineData("1.1.9")]
    public async Task DoesNotDownloadWhenCurrentVersionIsNewerOrEqual(string published)
    {
        using var dir = new TempDir("update-service-same");
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"{{published}}","url":"https://example.test/ZnakScanBridge.exe","sha256":""}""",
            Payload = new byte[] { 1, 2, 3 },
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
        var feed = new FakeFeed
        {
            Manifest = """{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":""}""",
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
        var (payload, sha) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "old-binary");
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"{{sha}}"}""",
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
        var (payload, sha) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "old-binary");
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"{{sha}}"}""",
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
        var (payload, sha) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "current-binary");
        File.WriteAllText(exe + ".old", "previous-binary");

        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"{{sha}}"}""",
            Payload = payload,
        };
        var activity = new TransferActivity();

        using (var first = new UpdateService(Options(dir, feed, activity)))
        {
            var downloaded = await first.CheckNowAsync();
            Assert.Equal(UpdateStatus.Ready, downloaded.Status);
        }

        // A second run must find the pending file without re-downloading.
        using var second = new UpdateService(new UpdateServiceOptions
        {
            CurrentVersion = "1.2.1",
            TargetExePath = exe,
            DownloadDirectory = dir.Combine("update"),
            Feed = feed,
            Activity = activity,
            Enabled = false,
        });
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
        var (payload, sha) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "current-binary");

        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"{{sha}}"}""",
            Payload = payload,
        };
        var activity = new TransferActivity();
        using (var first = new UpdateService(Options(dir, feed, activity)))
            await first.CheckNowAsync();

        // The app was already upgraded manually: the pending 1.2.2 is not newer.
        using var second = new UpdateService(new UpdateServiceOptions
        {
            CurrentVersion = "1.2.3",
            TargetExePath = exe,
            DownloadDirectory = dir.Combine("update"),
            Feed = feed,
            Activity = activity,
            Enabled = false,
        });
        second.Start();

        Assert.NotEqual(UpdateStatus.Ready, second.State.Status);
    }

    [Fact]
    public async Task FailedApplyKeepsPendingUpdateForNextTime()
    {
        using var dir = new TempDir("update-service-fail-apply");
        var (payload, sha) = BuildPayload();
        var exe = dir.Combine("ZnakScanBridge.exe");
        File.WriteAllText(exe, "current-binary");
        var feed = new FakeFeed
        {
            Manifest = $$"""{"version":"1.2.2","url":"https://example.test/ZnakScanBridge.exe","sha256":"{{sha}}"}""",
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
}
