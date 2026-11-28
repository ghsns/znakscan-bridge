using System.Security.Cryptography;
using System.Text;

namespace ZnakScanBridge.Core;

public static class TokenGenerator
{
    public const int EntropyBytes = 32;
    public const int MinLength = 20;
    public const int MaxLength = 128;

    public static string Create() => Base64Url(RandomNumberGenerator.GetBytes(EntropyBytes));

    public static string Base64Url(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool IsWellFormed(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length < MinLength || token.Length > MaxLength)
            return false;

        foreach (var c in token)
        {
            var ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!ok) return false;
        }

        return true;
    }

    /// <summary>
    /// Compares two tokens without leaking length or prefix information through timing.
    /// </summary>
    public static bool FixedTimeEquals(string? expected, string? actual)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual))
            return false;

        var a = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(actual));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
