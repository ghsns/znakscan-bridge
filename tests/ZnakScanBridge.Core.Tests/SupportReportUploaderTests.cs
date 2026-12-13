using System.Net;
using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class SupportReportUploaderTests : IDisposable
{
    private readonly TempDir _temp = new();

    [Fact]
    public void Settings_UseDefaults_AndEnvironmentOverrides()
    {
        var config = new AppConfig();

        var fallback = SupportReportSettings.FromConfig(config, _ => null);
        Assert.Equal(SupportReportDefaults.Endpoint, fallback.Endpoint);
        Assert.False(fallback.CanUpload);

        var env = new Dictionary<string, string?>
        {
            [SupportReportDefaults.UrlEnv] = "https://local.example/support",
            [SupportReportDefaults.KeyEnv] = "env-key",
        };
        var overridden = SupportReportSettings.FromConfig(config, name => env.GetValueOrDefault(name));

        Assert.Equal("https://local.example/support", overridden.Endpoint);
        Assert.Equal("env-key", overridden.Key);
        Assert.True(overridden.CanUpload);
        Assert.DoesNotContain("env-key", overridden.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("support-key", new SupportReportSettings(
            SupportReportDefaults.Endpoint, "support-key").ToString(), StringComparison.Ordinal);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Upload_SendsRawZipAndHeaders_AndReturnsId()
    {
        var handler = new StubHandler(HttpStatusCode.OK,
            """{"ok":true,"id":"rep-123","expires_at":"2026-12-14T10:00:00Z"}""");
        using var uploader = new SupportReportUploader(handler);
        var body = Encoding.UTF8.GetBytes("zip-bytes");
        var path = _temp.Combine("report.zip");
        await File.WriteAllBytesAsync(path, body);
        var settings = new SupportReportSettings("https://relay.example/v1/support/reports", "secret-key");

        var result = await uploader.UploadAsync(
            path, settings, "Привет & мир", "1.3.39", "Windows 11");

        Assert.True(result.Ok);
        Assert.Equal("rep-123", result.Id);
        Assert.NotNull(result.ExpiresAt);
        Assert.Equal(200, result.StatusCode);

        Assert.Equal("POST", handler.Method);
        Assert.Equal("https://relay.example/v1/support/reports", handler.Url);
        Assert.Equal("secret-key", handler.SupportKey);
        Assert.Equal(Uri.EscapeDataString("Привет & мир"), handler.Comment);
        Assert.Equal("1.3.39", handler.Version);
        Assert.Equal("Windows 11", handler.Os);
        Assert.Equal(body, handler.Body);
    }

    [Fact]
    public async Task Upload_401_ReturnsServerErrorWithoutTheKey()
    {
        var handler = new StubHandler(HttpStatusCode.Unauthorized,
            """{"error":"bad_support_key"}""");
        using var uploader = new SupportReportUploader(handler);
        var path = _temp.Combine("report.zip");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });

        var result = await uploader.UploadAsync(
            path, new SupportReportSettings("https://relay.example/v1/support/reports", "secret-key"),
            "", "1.3.39", "Windows 11");

        Assert.False(result.Ok);
        Assert.Equal(401, result.StatusCode);
        Assert.Contains("bad_support_key", result.Error!);
        Assert.DoesNotContain("secret-key", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_413_ReportsSizeError()
    {
        var handler = new StubHandler(HttpStatusCode.RequestEntityTooLarge,
            """{"error":"too_large"}""");
        using var uploader = new SupportReportUploader(handler);
        var path = _temp.Combine("report.zip");
        await File.WriteAllBytesAsync(path, new byte[] { 1 });

        var result = await uploader.UploadAsync(
            path, new SupportReportSettings("https://relay.example/v1/support/reports", "k"),
            "", "1.3.39", "Windows 11");

        Assert.False(result.Ok);
        Assert.Equal(413, result.StatusCode);
        Assert.Contains("too_large", result.Error!);
    }

    [Fact]
    public async Task Upload_NetworkFailure_IsReturnedAsError()
    {
        using var uploader = new SupportReportUploader(new ThrowingHandler());
        var path = _temp.Combine("report.zip");
        await File.WriteAllBytesAsync(path, new byte[] { 1 });

        var result = await uploader.UploadAsync(
            path, new SupportReportSettings("https://relay.example/v1/support/reports", "support-secret"),
            "", "1.3.39", "Windows 11");

        Assert.False(result.Ok);
        Assert.StartsWith("сеть:", result.Error!);
        Assert.DoesNotContain("support-secret", result.Error!, StringComparison.Ordinal);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _response;

        public StubHandler(HttpStatusCode status, string response)
        {
            _status = status;
            _response = response;
        }

        public string? Method { get; private set; }
        public string? Url { get; private set; }
        public string? SupportKey { get; private set; }
        public string? Comment { get; private set; }
        public string? Version { get; private set; }
        public string? Os { get; private set; }
        public byte[]? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Method = request.Method.Method;
            Url = request.RequestUri?.ToString();
            SupportKey = Header(request, "X-Support-Key");
            Comment = Header(request, "X-Support-Comment");
            Version = Header(request, "X-Support-Version");
            Os = Header(request, "X-Support-Os");
            Body = request.Content is null
                ? null
                : await request.Content.ReadAsByteArrayAsync(ct);
            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(_response, Encoding.UTF8, "application/json"),
            };
        }

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.SingleOrDefault() : null;
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("offline");
    }
}
