using System.Security.Cryptography;
using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>
/// Per-device bearer tokens: a random 32-byte token is shown to the phone once at
/// pairing, and only its SHA-256 is stored. A token is bound to the device id the
/// phone presents, so copying it to another phone does not work.
/// </summary>
public static class DeviceTokens
{
    public const string HashPrefix = "sha256:";

    /// <summary>How long the previous token stays valid after a re-pair.</summary>
    public static readonly TimeSpan PreviousTokenGrace = TimeSpan.FromDays(1);

    /// <summary>New device token: 32 random bytes, base64url (43 characters).</summary>
    public static string Create() => TokenGenerator.Create();

    /// <summary>Stored form: <c>sha256:&lt;hex&gt;</c>.</summary>
    public static string Hash(string token) =>
        HashPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>True when the stored hash matches the token (constant-time).</summary>
    public static bool Verify(string? storedHash, string? token)
    {
        if (string.IsNullOrWhiteSpace(storedHash) || string.IsNullOrEmpty(token))
            return false;
        return FixedTimeHashEquals(storedHash, token);
    }

    /// <summary>The token a device had before the last re-pair stays valid for a day.</summary>
    public static bool VerifyPrevious(PairedDevice device, string? token, DateTimeOffset now)
    {
        if (device.PreviousTokenUntil is not { } until || now > until)
            return false;
        return Verify(device.PreviousTokenHash, token);
    }

    /// <summary>Constant-time comparison of the presented token with a stored hash.</summary>
    public static bool FixedTimeHashEquals(string storedHash, string token)
    {
        var expected = Hex(storedHash);
        if (expected.Length == 0)
            return false;

        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        // Both sides are hex of the same length for real hashes; FixedTimeEquals
        // needs equal buffers, so a malformed stored value is simply "no match".
        if (expected.Length != actual.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(actual));
    }

    /// <summary>First 12 characters of a device id — the only id form written to logs.</summary>
    public static string ShortId(string? deviceId)
    {
        var value = (deviceId ?? "").Trim();
        return value.Length <= 12 ? value : value[..12];
    }

    /// <summary>Cleans an <c>X-Device-Id</c> value: no controls, max 64 chars.</summary>
    public static string CleanId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (char.IsControl(ch))
                continue;
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' ? ch : '_');
            if (sb.Length >= 64)
                break;
        }

        return sb.ToString().Trim();
    }

    private static string Hex(string? hash)
    {
        var text = (hash ?? "").Trim();
        if (text.StartsWith(HashPrefix, StringComparison.OrdinalIgnoreCase))
            text = text[HashPrefix.Length..];
        return text.ToLowerInvariant();
    }
}
