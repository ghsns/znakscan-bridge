using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class RelayCryptoTests
{
    [Fact]
    public void P256_Ecdh_Hkdf_AesGcm_RoundTrip()
    {
        var bridge = RelayCrypto.CreateKeyPair();
        var phone = RelayCrypto.CreateKeyPair();
        var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var sharedBridge = RelayCrypto.SharedSecret(bridge.PrivateKey, bridge.PublicKey, phone.PublicKey);
        var sharedPhone = RelayCrypto.SharedSecret(phone.PrivateKey, phone.PublicKey, bridge.PublicKey);
        Assert.Equal(sharedBridge, sharedPhone);

        var bridgeKeys = RelayCrypto.DeriveSessionKeys(sharedBridge, sid);
        var phoneKeys = RelayCrypto.DeriveSessionKeys(sharedPhone, sid);
        Assert.Equal(bridgeKeys.BridgeToPhone, phoneKeys.BridgeToPhone);
        Assert.Equal(bridgeKeys.PhoneToBridge, phoneKeys.PhoneToBridge);
        Assert.NotEqual(bridgeKeys.BridgeToPhone, bridgeKeys.PhoneToBridge);

        var aad = RelayCrypto.BuildAad(2, sid, "01JBQ8Z3K4M5N6P7Q8R9S0T1V2", "task", "bridge",
            "2026-11-29T10:12:03.000Z", 42, null);
        var plain = Encoding.UTF8.GetBytes("{\"name\":\"task.json\"}");
        var (nonce, ct) = RelayCrypto.Encrypt(bridgeKeys.BridgeToPhone, plain, aad);
        var opened = RelayCrypto.Decrypt(phoneKeys.BridgeToPhone, nonce, ct, aad);
        Assert.Equal(plain, opened);
    }

    [Fact]
    public void AesGcm_Rejects_Tampered_Aad_And_Ciphertext()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var aad = RelayCrypto.BuildAad(2, new string('a', 32), "id", "result", "phone", "ts", 1, null);
        var (nonce, ct) = RelayCrypto.Encrypt(key, new byte[] { 1 }, aad);
        var otherAad = RelayCrypto.BuildAad(2, new string('a', 32), "id", "task", "phone", "ts", 1, null);

        Assert.ThrowsAny<CryptographicException>(() => RelayCrypto.Decrypt(key, nonce, ct, otherAad));

        var broken = RelayCrypto.Base64UrlDecode(ct);
        broken[0] ^= 0x80;
        Assert.ThrowsAny<CryptographicException>(() =>
            RelayCrypto.Decrypt(key, nonce, RelayCrypto.Base64UrlEncode(broken), aad));
    }

    [Fact]
    public void PublicKey_Is_65_Bytes_And_Fingerprint_Is_26_Crockford_Chars()
    {
        var pair = RelayCrypto.CreateKeyPair();
        Assert.True(RelayCrypto.TryDecodePublicKey(pair.PublicKey, out var pub));
        Assert.Equal(65, pub.Length);
        Assert.Equal(0x04, pub[0]);

        var fp = RelayCrypto.Fingerprint(pair.PublicKey);
        Assert.Equal(26, fp.Length);
        Assert.All(fp, c => Assert.Contains(c, "0123456789ABCDEFGHJKMNPQRSTVWXYZ"));
        Assert.Equal(3, RelayCrypto.CodeSas(pair.PublicKey).Length);
    }

    [Fact]
    public void PairSas_Matches_The_Android_Vector()
    {
        const string sid = "9f1c0d6e2a7b4c3d8e5f60718293a4b5";
        const string bridge =
            "BCjsa9wSXxr9zEHbm3MJt2UcyBTGYrJeCSBB_NzT4palIud4H3d190HEJuSM4boz8EsoYbSZUMgI0qbKCkmx_3o";
        const string phone =
            "BC1eTVuyf8iF97F0g_XwLfjoL1r8BbRo_dBQ--lXrHv_KxiVTmlzp132j8mLKlr-S2gvZCSf_XdC-48vLT0JOtI";
        Assert.Equal("6C8", RelayCrypto.PairSas(sid, bridge, phone));
        Assert.NotEqual(RelayCrypto.CodeSas(bridge), RelayCrypto.PairSas(sid, bridge, phone));
    }

    [Fact]
    public void DeviceId_Is_Hmac_Pseudonym_And_Stable()
    {
        var secret = RelayCrypto.CreateDeviceSecret();
        var a = RelayCrypto.DeviceId(secret);
        var b = RelayCrypto.DeviceId(secret);
        var other = RelayCrypto.DeviceId(RelayCrypto.CreateDeviceSecret());

        Assert.Matches("^hmac:[0-9a-f]{64}$", a);
        Assert.Equal(a, b);
        Assert.NotEqual(a, other);
        Assert.DoesNotContain("Sensor", a, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ulid_Is_26_Crockford_Chars_And_Sortable_By_Time()
    {
        var a = RelayCrypto.NewUlid(DateTimeOffset.Parse("2026-11-29T10:00:00Z"));
        var b = RelayCrypto.NewUlid(DateTimeOffset.Parse("2026-11-29T10:00:01Z"));
        Assert.Equal(26, a.Length);
        Assert.Equal(26, b.Length);
        Assert.All(a, c => Assert.Contains(c, "0123456789ABCDEFGHJKMNPQRSTVWXYZ"));
        Assert.True(string.CompareOrdinal(a, b) < 0);
    }
}
