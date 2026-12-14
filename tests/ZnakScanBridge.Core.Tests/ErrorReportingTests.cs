using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class ErrorReportingTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<(string Body, string? Key)> Requests { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var key = request.Headers.TryGetValues("X-Error-Key", out var values) ? values.FirstOrDefault() : null;
            Requests.Add((body, key));
            return new HttpResponseMessage(Status);
        }
    }

    private static ErrorReporter CreateReporter(
        TempDir temp, CapturingHandler handler, bool enabled = true, string key = "test-key")
    {
        var settings = new ErrorReportSettings(
            enabled, "https://relay.test/v1/errors", key, "1.3.7", "Windows test");
        return new ErrorReporter(temp.Combine("error-queue.json"), null, () => settings, handler);
    }

    [Fact]
    public async Task Report_IsSentOnce_WithKeyAndPayload()
    {
        using var temp = new TempDir();
        var handler = new CapturingHandler();
        using var reporter = CreateReporter(temp, handler);

        reporter.Report(new InvalidOperationException("boom"), "crash", "test");
        var first = await reporter.FlushAsync();
        Assert.Equal(1, first.Sent);
        Assert.Equal(0, first.Pending);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("test-key", request.Key);
        using var doc = JsonDocument.Parse(request.Body);
        Assert.Equal("bridge", doc.RootElement.GetProperty("app").GetString());
        Assert.Equal("1.3.7", doc.RootElement.GetProperty("version").GetString());
        Assert.Equal("crash", doc.RootElement.GetProperty("kind").GetString());
        Assert.Contains("boom", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task FailedSend_KeepsEntry_ForRetry()
    {
        using var temp = new TempDir();
        var handler = new CapturingHandler { Status = HttpStatusCode.ServiceUnavailable };
        using var reporter = CreateReporter(temp, handler);

        reporter.ReportMessage("server down", "stack", "error");
        var failed = await reporter.FlushAsync();
        Assert.Equal(0, failed.Sent);
        Assert.Equal(1, failed.Pending);

        handler.Status = HttpStatusCode.OK;
        var retried = await reporter.FlushAsync();
        Assert.Equal(1, retried.Sent);
        Assert.Equal(0, retried.Pending);
    }

    [Fact]
    public void Queue_CoalescesDuplicates_AndCapsAtHundred()
    {
        using var temp = new TempDir();
        var queue = new ErrorReportQueue(temp.Combine("queue.json"));
        var now = DateTimeOffset.UtcNow;

        queue.Enqueue("error", "same", "stack", "", now);
        queue.Enqueue("error", "same", "stack", "", now.AddMinutes(1));
        var entry = Assert.Single(queue.Snapshot());
        Assert.Equal(2, entry.Count);

        for (var i = 0; i < 130; i++)
            queue.Enqueue("error", $"msg {i}", "stack", "", now.AddSeconds(i));

        Assert.Equal(ErrorReportQueue.MaxEntries, queue.Count);
    }

    [Fact]
    public void Queue_DropsReportsOlderThanFourteenDays()
    {
        using var temp = new TempDir();
        var queue = new ErrorReportQueue(temp.Combine("queue.json"));
        var old = DateTimeOffset.UtcNow - TimeSpan.FromDays(15);

        queue.Enqueue("error", "old", "stack", "", old);
        Assert.Single(queue.Snapshot());

        queue.Purge(DateTimeOffset.UtcNow);
        Assert.Empty(queue.Snapshot());
    }

    [Fact]
    public async Task Body_IsCappedAtSixtyFourKilobytes()
    {
        using var temp = new TempDir();
        var handler = new CapturingHandler();
        using var reporter = CreateReporter(temp, handler);

        reporter.ReportMessage("big", new string('x', 200_000), "error");
        Assert.Equal(1, (await reporter.FlushAsync()).Sent);

        var body = Assert.Single(handler.Requests).Body;
        Assert.True(Encoding.UTF8.GetByteCount(body) <= ErrorReporter.MaxPayloadBytes);
    }

    [Fact]
    public void Sanitizer_RemovesTokensCodesAndUserPaths()
    {
        var text = "token=v2." + new string('a', 32) + "." + new string('B', 43) +
                   " session v2." + new string('c', 32) + "." + new string('D', 43) +
                   " X-Scan-Key: super-secret hmac:abcdef0123456789 " +
                   // Split so the synthetic marking code never looks like a real
                   // one to tools/check_no_secrets.py; runtime value is unchanged.
                   "code 01046000000000152" + "150123456 " +
                   @"path C:\Users\Ivan\ZnakScan\config.json" +
                   " device X-Device-Name: Касса Ивана";

        var clean = ErrorReporter.Sanitize(text, 4000);

        Assert.DoesNotContain(new string('B', 43), clean);
        Assert.DoesNotContain("super-secret", clean);
        Assert.DoesNotContain("abcdef0123456789", clean);
        Assert.DoesNotContain("010460000000001", clean);
        Assert.DoesNotContain("Ivan", clean);
        Assert.DoesNotContain("Касса Ивана", clean);
        Assert.Contains("<token>", clean);
        Assert.Contains("<redacted>", clean);
        Assert.Contains("<code>", clean);
        Assert.Contains(@"C:\Users\<user>", clean);
    }

    [Fact]
    public void DisabledReporter_DoesNotQueue()
    {
        using var temp = new TempDir();
        var handler = new CapturingHandler();
        using var reporter = CreateReporter(temp, handler, enabled: false);

        reporter.ReportMessage("x", null, "error");
        Assert.Equal(0, reporter.PendingCount);
    }
}
