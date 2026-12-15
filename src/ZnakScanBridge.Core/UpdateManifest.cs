using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace ZnakScanBridge.Core;

public static class UpdateDefaults
{
    /// <summary>
    /// GET {ManifestUrl} → {"version":"1.2.2","url":"https://…/ZnakScanBridge.exe",
    /// "sha256":"…","signature":"…"}. <c>sha256</c> and <c>signature</c> are required:
    /// the Bridge never installs an exe that is not covered by both.
    /// </summary>
    public const string ManifestUrl = RelayDefaults.Url + "/bridge-version";

    /// <summary>
    /// Offline Ed25519 public key (raw 32 bytes, lowercase hex). The private key is
    /// kept outside the repository/VPS and is used only to sign the manifest.
    /// Payload signed by the release tool: <c>version|url|sha256</c>.
    /// </summary>
    public const string SigningPublicKeyHex =
        "4d7a394d02710282f42059aaba07580b7ee3bc9b61edd6f35dbfb35c3e51e0bd";

    public const string UserAgent = "ZnakScanBridge-Updater/1";
    public const string BackupSuffix = ".old";
    public const string PendingFileName = "pending.json";
    /// <summary>Records an unconfirmed exe swap until the new build proves it starts.</summary>
    public const string SwapMarkerFileName = "swap.json";

    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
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

/// <summary>
/// Published build: version, direct exe URL, SHA-256 of that exe and the Ed25519
/// signature over <c>version|url|sha256</c>. An empty signature or hash means the
/// manifest is unsigned and must not be trusted.
/// </summary>
public sealed record UpdateManifest(BridgeVersion Version, string Url, string Sha256, string Signature)
{
    /// <summary>Exact bytes covered by the Ed25519 signature.</summary>
    public string SignedPayload => $"{Version}|{Url}|{Sha256}";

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

            // No hash = no trust. Older servers answered with an empty sha256;
            // such a manifest is rejected before anything is downloaded.
            var sha = (ReadString(root, "sha256") ?? "").Trim().ToLowerInvariant();
            if (!UpdateVerifier.IsHex64(sha))
                return null;

            var signature = (ReadString(root, "signature") ?? ReadString(root, "sig") ?? "")
                .Trim()
                .ToLowerInvariant();
            if (signature.Length > 0 && !UpdateVerifier.IsHex(signature, 128))
                return null;

            return new UpdateManifest(version, url.ToString(), sha, signature);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds a manifest from already split fields (used when restoring pending.json).
    /// Requires URL, a 64-hex SHA-256 and a 128-hex signature; returns null otherwise.
    /// </summary>
    public static UpdateManifest? TryCreate(
        BridgeVersion version,
        string? urlText,
        string? shaText,
        string? signatureText)
    {
        if (!TryParseUrl(urlText, out var url))
            return null;

        var sha = (shaText ?? "").Trim().ToLowerInvariant();
        if (!UpdateVerifier.IsHex64(sha))
            return null;

        var signature = (signatureText ?? "").Trim().ToLowerInvariant();
        if (!UpdateVerifier.IsHex(signature, 128))
            return null;

        return new UpdateManifest(version, url.ToString(), sha, signature);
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
    /// True only when the file matches a published 64-hex SHA-256. A missing or empty
    /// hash is never trusted: an update without a checksum must not be installed.
    /// </summary>
    public static bool Matches(string path, string? expectedHex)
    {
        var expected = (expectedHex ?? "").Trim();
        if (!IsHex64(expected))
            return false;

        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            return string.Equals(Sha256Hex(path), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Trust check for a manifest: non-empty SHA-256, present signature and a valid
    /// Ed25519 signature over <see cref="UpdateManifest.SignedPayload"/> with the
    /// embedded public key. Unsigned/legacy manifests fail closed.
    /// </summary>
    public static bool VerifyManifest(UpdateManifest? manifest, string? publicKeyHex = null)
    {
        if (manifest is null)
            return false;
        if (!IsHex64(manifest.Sha256))
            return false;
        if (!IsHex(manifest.Signature, 128))
            return false;

        return VerifySignature(
            manifest.SignedPayload,
            manifest.Signature,
            publicKeyHex ?? UpdateDefaults.SigningPublicKeyHex);
    }

    /// <summary>Ed25519 verification (hex signature and raw public key). Never throws.</summary>
    public static bool VerifySignature(string payload, string signatureHex, string publicKeyHex)
    {
        try
        {
            if (!IsHex(signatureHex, 128) || !IsHex(publicKeyHex, 64))
                return false;

            var signature = Convert.FromHexString(signatureHex);
            var publicKey = Convert.FromHexString(publicKeyHex);
            if (signature.Length != 64 || publicKey.Length != 32)
                return false;

            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
            var message = Encoding.UTF8.GetBytes(payload);
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch
        {
            // Malformed key/signature must be a failed verification, not a crash.
            return false;
        }
    }

    public static bool IsHex64(string? value) => IsHex(value, 64);

    public static bool IsHex(string? value, int length)
    {
        if (value is null || value.Length != length)
            return false;
        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }
}
