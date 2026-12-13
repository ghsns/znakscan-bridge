using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ZnakScanBridge.Core;

public static class SupportReportDefaults
{
    public const string Endpoint = "https://relay.znakscan.vip/v1/support/reports";
    public const string UrlEnv = "ZNAKSCAN_SUPPORT_URL";
    public const string KeyEnv = "ZNAKSCAN_SUPPORT_KEY";
    /// <summary>Server limit is 10 MB; keep a safety margin for HTTP overhead.</summary>
    public const long MaxUploadBytes = 10 * 1024 * 1024;
    /// <summary>Local zip target; leaves room under the server limit.</summary>
    public const long MaxZipBytes = 9 * 1024 * 1024;
    public const int MaxCommentLength = 1000;
}

/// <summary>Effective support endpoint/key: config values with environment overrides.</summary>
public sealed record SupportReportSettings(string Endpoint, string Key)
{
    public bool CanUpload => !string.IsNullOrWhiteSpace(Key);

    /// <summary>Never print the key, even if a settings snapshot reaches a log line.</summary>
    public override string ToString() =>
        $"SupportReportSettings {{ Endpoint = {Endpoint}, CanUpload = {CanUpload} }}";

    public static SupportReportSettings FromConfig(
        AppConfig config, Func<string, string?>? environment = null)
    {
        var get = environment ?? Environment.GetEnvironmentVariable;
        var url = FirstNonEmpty(get(SupportReportDefaults.UrlEnv), config.SupportReportUrl,
            SupportReportDefaults.Endpoint);
        var key = FirstNonEmpty(get(SupportReportDefaults.KeyEnv), config.SupportReportKey) ?? "";
        return new SupportReportSettings(url!, key);
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.Select(v => string.IsNullOrWhiteSpace(v) ? null : v.Trim())
            .FirstOrDefault(v => v is not null);
}

public sealed record SupportUploadResult(
    bool Ok,
    string? Id,
    DateTimeOffset? ExpiresAt,
    string? Error,
    int StatusCode)
{
    public static SupportUploadResult Success(string id, DateTimeOffset? expiresAt, int status) =>
        new(true, id, expiresAt, null, status);

    public static SupportUploadResult Failure(string error, int status = 0) =>
        new(false, null, null, error, status);
}

/// <summary>
/// Uploads one already-built support zip as a raw request body. The support key is
/// only placed into the <c>X-Support-Key</c> header; it is never logged and never
/// included in errors or the result.
/// </summary>
public sealed class SupportReportUploader : IDisposable
{
    private readonly HttpClient _http;

    public SupportReportUploader(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    public async Task<SupportUploadResult> UploadAsync(
        string reportPath,
        SupportReportSettings settings,
        string? comment,
        string version,
        string os,
        CancellationToken ct = default)
    {
        byte[] bytes;
        try
        {
            var info = new FileInfo(reportPath);
            if (!info.Exists)
                return SupportUploadResult.Failure("файл отчёта не найден");
            if (info.Length > SupportReportDefaults.MaxUploadBytes)
                return SupportUploadResult.Failure(
                    $"отчёт больше {SupportReportDefaults.MaxUploadBytes / (1024 * 1024)} МБ");
            bytes = await File.ReadAllBytesAsync(reportPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SupportUploadResult.Failure("не удалось прочитать отчёт: " + ex.Message);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint)
            {
                Content = new ByteArrayContent(bytes),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            request.Headers.TryAddWithoutValidation("User-Agent", "ZnakScanBridge/" + version);
            if (!string.IsNullOrWhiteSpace(settings.Key))
                request.Headers.TryAddWithoutValidation("X-Support-Key", settings.Key.Trim());
            request.Headers.TryAddWithoutValidation("X-Support-Version", HeaderSafe(version));
            request.Headers.TryAddWithoutValidation("X-Support-Os", HeaderSafe(os));

            var text = (comment ?? "").Trim();
            if (text.Length > SupportReportDefaults.MaxCommentLength)
                text = text[..SupportReportDefaults.MaxCommentLength];
            if (text.Length > 0)
                request.Headers.TryAddWithoutValidation("X-Support-Comment", Uri.EscapeDataString(text));

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return SupportUploadResult.Failure(BodyError(body) ?? $"HTTP {status}", status);

            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                var ok = !root.TryGetProperty("ok", out var okValue) ||
                         okValue.ValueKind != JsonValueKind.False;
                if (!ok)
                    return SupportUploadResult.Failure(BodyError(body) ?? "сервер отклонил отчёт", status);

                var id = root.TryGetProperty("id", out var idValue) ? idValue.ToString() : "";
                if (string.IsNullOrWhiteSpace(id))
                    return SupportUploadResult.Failure("сервер не вернул id отчёта", status);

                DateTimeOffset? expires = null;
                if (root.TryGetProperty("expires_at", out var expiresValue) &&
                    DateTimeOffset.TryParse(expiresValue.ToString(), out var parsed))
                    expires = parsed;

                return SupportUploadResult.Success(id, expires, status);
            }
            catch (JsonException)
            {
                return SupportUploadResult.Failure("некорректный ответ сервера", status);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SupportUploadResult.Failure("сервер не ответил за 30 секунд");
        }
        catch (OperationCanceledException)
        {
            return SupportUploadResult.Failure("отправка отменена");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or
                                       UriFormatException or InvalidOperationException or ArgumentException)
        {
            return SupportUploadResult.Failure("сеть: " + ex.Message);
        }
    }

    private static string? BodyError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            foreach (var name in new[] { "error", "message" })
            {
                if (root.TryGetProperty(name, out var value) &&
                    value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString() ?? "";
                    if (text.Length > 0)
                        return text.Length > 300 ? text[..300] : text;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: the caller falls back to the HTTP status.
        }

        return null;
    }

    private static string HeaderSafe(string? value)
    {
        var text = (value ?? "").Trim();
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
            builder.Append(ch is >= ' ' and <= '~' ? ch : ' ');
        var safe = builder.ToString().Trim();
        return safe.Length > 200 ? safe[..200] : safe;
    }

    public void Dispose() => _http.Dispose();
}
