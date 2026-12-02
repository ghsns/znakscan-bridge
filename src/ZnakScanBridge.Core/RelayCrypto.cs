using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>
/// Relay v2 crypto: ECDH P-256 (secp256r1) → HKDF-SHA256 → AES-256-GCM.
/// Public keys use the uncompressed SEC1 form: 0x04 || X(32) || Y(32), 65 bytes.
/// No secret or plaintext is ever written to the log by this class.
/// </summary>
public static class RelayCrypto
{
    public const int PublicKeyBytes = 65;
    public const int PrivateKeyBytes = 32;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int MaxPlainBytes = 20 * 1024 * 1024;

    public const string InfoBridgeToPhone = "znakscan-relay-v2/k/bf";
    public const string InfoPhoneToBridge = "znakscan-relay-v2/k/fb";
    public const string SaltPrefix = "znakscan-relay-v2/salt";
    public const string KeyPrefix = "znakscan-relay-v2/key";
    public const string CodePrefix = "znakscan-relay-v2/code";
    public const string SasPrefix = "znakscan-relay-v2/sas";
    public const string DevicePrefix = "znakscan-relay-device|bridge";

    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly byte[] SaltLabel = Encoding.UTF8.GetBytes(SaltPrefix);

    public sealed record KeyPair(string PublicKey, string PrivateKey);

    public static KeyPair CreateKeyPair()
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdh.ExportParameters(includePrivateParameters: true);
        var pub = ExportPublic(p.Q);
        var priv = Pad32(p.D ?? throw new CryptographicException("P-256 private key is missing."));
        return new KeyPair(Base64UrlEncode(pub), Base64UrlEncode(priv));
    }

    public static byte[] SharedSecret(string ownPrivateKey, string ownPublicKey, string peerPublicKey)
    {
        if (!TryDecodePrivateKey(ownPrivateKey, out var d))
            throw new CryptographicException("Invalid P-256 private key.");
        if (!TryDecodePublicKey(ownPublicKey, out var ownPub))
            throw new CryptographicException("Invalid P-256 own public key.");
        if (!TryDecodePublicKey(peerPublicKey, out var pub))
            throw new CryptographicException("Invalid P-256 peer public key.");

        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = d,
            Q = new ECPoint
            {
                X = ownPub.AsSpan(1, 32).ToArray(),
                Y = ownPub.AsSpan(33, 32).ToArray(),
            },
        };

        using var mine = ECDiffieHellman.Create(parameters);
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = pub.AsSpan(1, 32).ToArray(),
                Y = pub.AsSpan(33, 32).ToArray(),
            },
        });

        var shared = mine.DeriveRawSecretAgreement(peer.PublicKey);
        if (shared.Length != 32)
            throw new CryptographicException("Unexpected P-256 shared secret length.");
        return shared;
    }

    /// <summary>K_bf for Bridge→phone, K_fb for phone→Bridge.</summary>
    public static (byte[] BridgeToPhone, byte[] PhoneToBridge) DeriveSessionKeys(byte[] shared, string sid)
    {
        if (shared.Length != 32)
            throw new CryptographicException("P-256 shared secret must be 32 bytes.");
        var sidBytes = ParseSid(sid);
        var saltInput = new byte[SaltLabel.Length + sidBytes.Length];
        SaltLabel.CopyTo(saltInput, 0);
        sidBytes.CopyTo(saltInput, SaltLabel.Length);
        var salt = SHA256.HashData(saltInput);

        var kbf = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, shared, 32, salt, Encoding.UTF8.GetBytes(InfoBridgeToPhone));
        var kfb = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, shared, 32, salt, Encoding.UTF8.GetBytes(InfoPhoneToBridge));
        return (kbf, kfb);
    }

    public static (string Nonce, string Ciphertext) Encrypt(byte[] key, byte[] plaintext, byte[] aad)
    {
        if (key.Length != 32)
            throw new CryptographicException("AES-256-GCM key must be 32 bytes.");
        if (plaintext.Length > MaxPlainBytes)
            throw new CryptographicException("Relay plaintext exceeds the limit.");

        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[TagBytes];
        using (var aes = new AesGcm(key, TagBytes))
            aes.Encrypt(nonce, plaintext, cipher, tag, aad);

        var ct = new byte[cipher.Length + tag.Length];
        cipher.CopyTo(ct, 0);
        tag.CopyTo(ct, cipher.Length);
        return (Base64UrlEncode(nonce), Base64UrlEncode(ct));
    }

    public static byte[] Decrypt(byte[] key, string nonce, string ciphertext, byte[] aad)
    {
        if (key.Length != 32)
            throw new CryptographicException("AES-256-GCM key must be 32 bytes.");
        var nonceBytes = Base64UrlDecode(nonce);
        var ct = Base64UrlDecode(ciphertext);
        if (nonceBytes.Length != NonceBytes || ct.Length < TagBytes)
            throw new CryptographicException("Invalid relay nonce/ciphertext.");

        var cipher = ct.AsSpan(0, ct.Length - TagBytes);
        var tag = ct.AsSpan(ct.Length - TagBytes);
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(key, TagBytes))
            aes.Decrypt(nonceBytes, cipher, tag, plain, aad);
        return plain;
    }

    public static byte[] BuildAad(
        int version,
        string sid,
        string id,
        string type,
        string from,
        string ts,
        int size,
        string? ackOf)
    {
        var text = string.Join('|',
            version.ToString(CultureInfo.InvariantCulture),
            sid,
            id,
            type,
            from,
            ts,
            size.ToString(CultureInfo.InvariantCulture),
            ackOf ?? "");
        return Encoding.UTF8.GetBytes(text);
    }

    public static string Fingerprint(string publicKeyBase64)
    {
        if (!TryDecodePublicKey(publicKeyBase64, out var pub))
            throw new CryptographicException("Invalid P-256 public key.");
        var prefix = Encoding.UTF8.GetBytes(KeyPrefix);
        var input = new byte[prefix.Length + pub.Length];
        prefix.CopyTo(input, 0);
        pub.CopyTo(input, prefix.Length);
        var digest = SHA256.HashData(input);
        return Base32Encode(digest.AsSpan(0, 16));
    }

    public static string CodeSas(string publicKeyBase64)
    {
        if (!TryDecodePublicKey(publicKeyBase64, out var pub))
            throw new CryptographicException("Invalid P-256 public key.");
        var prefix = Encoding.UTF8.GetBytes(CodePrefix);
        var input = new byte[prefix.Length + pub.Length];
        prefix.CopyTo(input, 0);
        pub.CopyTo(input, prefix.Length);
        var digest = SHA256.HashData(input);
        var value = (int)((((uint)digest[0] << 8) | digest[1]) >> 1) & 0x7fff;
        return new string(new[]
        {
            Crockford[(value >> 10) & 31],
            Crockford[(value >> 5) & 31],
            Crockford[value & 31],
        });
    }

    /// <summary>
    /// SAS of a joined session: SHA-256(prefix || sid || bridge_pub || phone_pub),
    /// first 15 bits as three Crockford chars. Both screens show it after the
    /// phone joins; a relay that swaps keys produces different values.
    /// </summary>
    public static string PairSas(string sid, string bridgePublicKeyBase64, string phonePublicKeyBase64)
    {
        if (sid.Length != 32)
            throw new CryptographicException("Relay session id must be 32 hex characters.");
        var prefix = Encoding.UTF8.GetBytes(SasPrefix);
        var sidBytes = Encoding.UTF8.GetBytes(sid);
        var bridge = Encoding.UTF8.GetBytes(bridgePublicKeyBase64);
        var phone = Encoding.UTF8.GetBytes(phonePublicKeyBase64);
        var input = new byte[prefix.Length + sidBytes.Length + bridge.Length + phone.Length];
        var offset = 0;
        foreach (var part in new[] { prefix, sidBytes, bridge, phone })
        {
            part.CopyTo(input, offset);
            offset += part.Length;
        }
        var digest = SHA256.HashData(input);
        var value = (int)((((uint)digest[0] << 8) | digest[1]) >> 1) & 0x7fff;
        return new string(new[]
        {
            Crockford[(value >> 10) & 31],
            Crockford[(value >> 5) & 31],
            Crockford[value & 31],
        });
    }

    public static string CreateDeviceSecret() =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// Relay only accepts a pseudonymous `hmac:&lt;16..128 hex&gt;` device id.
    /// Returns HMAC-SHA256(installation secret, fixed label), never SSAID/name.
    /// </summary>
    public static string DeviceId(string secretBase64)
    {
        if (!TryDecodeSecret(secretBase64, out var key))
            throw new CryptographicException("Invalid relay device secret.");
        using var hmac = new HMACSHA256(key);
        var digest = hmac.ComputeHash(Encoding.UTF8.GetBytes(DevicePrefix));
        return "hmac:" + Convert.ToHexString(digest).ToLowerInvariant();
    }

    public static bool TryDecodeSecret(string? value, out byte[] secret)
    {
        secret = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            var raw = Base64UrlDecode(value.Trim());
            if (raw.Length != 32)
                return false;
            secret = raw;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string NewUlid(DateTimeOffset? now = null)
    {
        var ms = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        var chars = new char[26];
        for (var i = 9; i >= 0; i--)
        {
            chars[i] = Crockford[(int)(ms & 31)];
            ms >>= 5;
        }

        var random = RandomNumberGenerator.GetBytes(10);
        var buffer = 0;
        var bits = 0;
        var pos = 10;
        foreach (var b in random)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                chars[pos++] = Crockford[(buffer >> (bits - 5)) & 31];
                bits -= 5;
            }
        }

        return new string(chars);
    }

    public static string Timestamp(DateTimeOffset at) =>
        at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Base64UrlDecode(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length % 4 == 1)
            throw new FormatException("Invalid base64url.");
        var s = value.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }

    public static bool TryDecodePublicKey(string? value, out byte[] publicKey)
    {
        publicKey = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            var raw = Base64UrlDecode(value.Trim());
            if (raw.Length == 64)
            {
                publicKey = new byte[PublicKeyBytes];
                publicKey[0] = 0x04;
                raw.CopyTo(publicKey, 1);
                return true;
            }

            if (raw.Length == PublicKeyBytes && raw[0] == 0x04)
            {
                publicKey = raw;
                return true;
            }

            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool TryDecodePrivateKey(string? value, out byte[] privateKey)
    {
        privateKey = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            var raw = Base64UrlDecode(value.Trim());
            if (raw.Length != PrivateKeyBytes)
                return false;
            privateKey = raw;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string Base32Encode(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
            return "";
        var output = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Crockford[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
            output.Append(Crockford[(buffer << (5 - bits)) & 31]);
        return output.ToString();
    }

    private static byte[] ExportPublic(ECPoint q)
    {
        if (q.X is not { Length: 32 } || q.Y is not { Length: 32 })
            throw new CryptographicException("Unexpected P-256 public key size.");
        var pub = new byte[PublicKeyBytes];
        pub[0] = 0x04;
        q.X.CopyTo(pub, 1);
        q.Y.CopyTo(pub, 33);
        return pub;
    }

    private static byte[] Pad32(byte[] value)
    {
        if (value.Length == 32)
            return value;
        var padded = new byte[32];
        if (value.Length > 32)
            value.AsSpan(value.Length - 32).CopyTo(padded);
        else
            value.CopyTo(padded, 32 - value.Length);
        return padded;
    }

    private static byte[] ParseSid(string sid)
    {
        if (sid.Length != 32)
            throw new CryptographicException("Relay session id must be 32 hex characters.");
        try
        {
            return Convert.FromHexString(sid);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Relay session id must be hex.", ex);
        }
    }
}
