using System.Security.Cryptography;
using System.Text.Json;

namespace ZnakScanBridge.Core;

public static class UpdateDefaults
{
    /// <summary>GET {ManifestUrl} → {"version":"1.2.2","url":"https://…/ZnakScanBridge.exe","sha256":"…"}.</summary>
    public const string ManifestUrl = RelayDefaults.Url + "/bridge-version";

    public const string UserAgent = "ZnakScanBridge-Updater/1";
    public const string BackupSuffix = ".old";
    public const string PendingFileName = "pending.json";

    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan WaitForIdleBeforeDownload = TimeSpan.FromMinutes(2);

    public static string DefaultDownloadDirectory
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Path.GetTempPath();
            return Path.Combine(local, "ZnakScanBridge", "update");
        }
    }
}

/// <summary>Published build: version, direct exe URL and optional SHA-256 of that exe.</summary>
public sealed record UpdateManifest(BridgeVersion Version, string Url, string Sha256)
{
    /// <summary>Parses the endpoint body. Returns null for anything that is not a usable manifest.</summary>
    public static UpdateManifest? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var versionText = ReadString(root, "version");
            var urlText = ReadString(root, "url");
            if (!BridgeVersion.TryParse(versionText, out var version))
                return null;
            if (!TryParseUrl(urlText, out var url))
                return null;

            var sha = (ReadString(root, "sha256") ?? "").Trim().ToLowerInvariant();
            if (sha.Length > 0 && !IsHex64(sha))
                return null;

            return new UpdateManifest(version, url.ToString(), sha);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static bool TryParseUrl(string? text, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed))
            return false;
        if (parsed.Scheme == Uri.UriSchemeHttps)
        {
            uri = parsed;
            return true;
        }
        // Plain http is only accepted for loopback (tests, local mirror).
        if (parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback)
        {
            uri = parsed;
            return true;
        }
        return false;
    }

    private static bool IsHex64(string value)
    {
        if (value.Length != 64)
            return false;
        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }
}

/// <summary>Network side of the updater; replaceable in tests.</summary>
public interface IUpdateFeed
{
    Task<string> GetManifestAsync(CancellationToken ct);
    Task DownloadToAsync(string url, string destinationPath, CancellationToken ct);
}

/// <summary>HTTPS implementation: small manifest GET + streamed exe download with a hard timeout.</summary>
public sealed class HttpUpdateFeed : IUpdateFeed, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _manifestUrl;
    private readonly TimeSpan _downloadTimeout;
    private readonly string _userAgent;

    public HttpUpdateFeed(
        string manifestUrl = UpdateDefaults.ManifestUrl,
        HttpClient? http = null,
        TimeSpan? downloadTimeout = null,
        string userAgent = UpdateDefaults.UserAgent)
    {
        _manifestUrl = manifestUrl;
        _downloadTimeout = downloadTimeout ?? UpdateDefaults.DownloadTimeout;
        _userAgent = userAgent;
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<string> GetManifestAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _manifestUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public async Task DownloadToAsync(string url, string destinationPath, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_downloadTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        await using var file = new FileStream(
            destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}

public static class UpdateVerifier
{
    /// <summary>Lowercase hex SHA-256 of a file, computed in one streaming pass.</summary>
    public static string Sha256Hex(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// True when the file matches the expected hash, or when the server sent no hash
    /// (empty/absent means "no checksum published", the update is then accepted as-is).
    /// </summary>
    public static bool Matches(string path, string? expectedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex))
            return true;
        try
        {
            return string.Equals(
                Sha256Hex(path).Trim(),
                expectedHex.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
