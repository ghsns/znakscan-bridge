using System.Text;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class RelayLicenseTests
{
    private const string ActiveJson =
        "{\"kind\":\"license\",\"tier\":\"active\",\"source\":\"rustore\",\"plan\":\"pro\"," +
        "\"expires_at\":\"2027-03-12T00:00:00Z\",\"grace_until\":null," +
        "\"checked_at\":\"2026-12-02T05:00:00Z\"}";

    [Fact]
    public void Parse_ReadsLicenseFields()
    {
        var received = DateTimeOffset.UtcNow;
        var report = RelayLicense.Parse(Encoding.UTF8.GetBytes(ActiveJson), received);

        Assert.NotNull(report);
        Assert.Equal("active", report!.Tier);
        Assert.Equal("rustore", report.Source);
        Assert.Equal("pro", report.Plan);
        Assert.Equal(DateTimeOffset.Parse("2027-03-12T00:00:00Z"), report.ExpiresAt);
        Assert.Null(report.GraceUntil);
        Assert.Equal(received, report.ReceivedAt);
    }

    [Fact]
    public void Parse_GraceWithoutPlan_Works()
    {
        var json =
            "{\"kind\":\"license\",\"tier\":\" grace \",\"source\":null,\"plan\":null," +
            "\"expires_at\":\"2026-11-30T00:00:00Z\",\"grace_until\":\"2026-12-14T00:00:00Z\"}";

        var report = RelayLicense.Parse(Encoding.UTF8.GetBytes(json), DateTimeOffset.UtcNow);

        Assert.NotNull(report);
        Assert.Equal("grace", report!.Tier);
        Assert.Null(report.Source);
        Assert.Null(report.Plan);
        Assert.Equal(DateTimeOffset.Parse("2026-12-14T00:00:00Z"), report.GraceUntil);
    }

    [Theory]
    [InlineData("{\"kind\":\"sync\",\"tier\":\"active\"}")]           // unknown kind
    [InlineData("{\"kind\":\"license\",\"tier\":\"platinum\"}")]       // unknown tier
    [InlineData("{\"tier\":\"active\"}")]                              // no kind
    [InlineData("{\"kind\":\"license\"}")]                             // no tier
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("")]
    public void Parse_UnknownOrBroken_IsIgnored(string payload)
    {
        Assert.Null(RelayLicense.Parse(Encoding.UTF8.GetBytes(payload), DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("{\"kind\":\"pause\"}", "pause")]
    [InlineData("{\"kind\":\"resume\"}", "resume")]
    [InlineData("{\"kind\":\"RESUME\"}", "resume")]
    public void Progress_ParsesChannelKinds(string payload, string expected)
    {
        var parsed = RelayProgress.Parse(Encoding.UTF8.GetBytes(payload));

        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed!.Kind);
    }

    [Fact]
    public void Progress_ParsesOptionalDeviceName_InsidePayload()
    {
        var parsed = RelayProgress.Parse(Encoding.UTF8.GetBytes(
            "{\"kind\":\"presence\",\"device_name\":\"Приёмка Иван\"}"));

        Assert.NotNull(parsed);
        Assert.Equal(RelayProgress.PresenceKind, parsed!.Kind);
        Assert.Equal("Приёмка Иван", parsed.DeviceName);

        var old = RelayProgress.Parse(Encoding.UTF8.GetBytes("{\"kind\":\"pause\"}"));
        Assert.NotNull(old);
        Assert.Null(old!.DeviceName);
    }

    [Fact]
    public void Parse_DropsUnexpectedSourceAndLongPlan()
    {
        var json =
            "{\"kind\":\"license\",\"tier\":\"none\",\"source\":\"play\"," +
            "\"plan\":\"" + new string('x', 200) + "\"}";

        var report = RelayLicense.Parse(Encoding.UTF8.GetBytes(json), DateTimeOffset.UtcNow);

        Assert.NotNull(report);
        Assert.Null(report!.Source);
        Assert.Equal(64, report.Plan!.Length);
    }

    [Fact]
    public void Describe_Active_UsesLocalDate()
    {
        var expires = DateTimeOffset.Parse("2027-03-12T00:00:00Z");
        var report = new RelayLicenseReport("active", "key", null, expires, null, DateTimeOffset.UtcNow);

        var expected = expires.ToLocalTime().ToString("dd.MM.yyyy");
        Assert.Equal($"Лицензия телефона: активна до {expected}", RelayLicenseText.Describe(report));
        Assert.True(RelayLicenseText.IsMuted(report));
    }

    [Fact]
    public void Describe_Grace_UsesGraceDate()
    {
        var expires = DateTimeOffset.Parse("2026-11-30T00:00:00Z");
        var grace = DateTimeOffset.Parse("2026-12-14T00:00:00Z");
        var report = new RelayLicenseReport("grace", "rustore", null, expires, grace, DateTimeOffset.UtcNow);

        var expected = grace.ToLocalTime().ToString("dd.MM.yyyy");
        Assert.Equal($"Лицензия телефона: истекает {expected} (grace)", RelayLicenseText.Describe(report));
        Assert.True(RelayLicenseText.IsMuted(report));
    }

    [Fact]
    public void Describe_NoSubscription_ReadOnly_And_NoData()
    {
        var none = new RelayLicenseReport("none", null, null, null, null, DateTimeOffset.UtcNow);
        var readOnly = new RelayLicenseReport("read_only", null, null, null, null, DateTimeOffset.UtcNow);

        Assert.Equal("Лицензия телефона: нет подписки", RelayLicenseText.Describe(none));
        Assert.Equal("Лицензия телефона: только чтение", RelayLicenseText.Describe(readOnly));
        Assert.Equal("Лицензия телефона: нет данных", RelayLicenseText.Describe(null));

        // Expired/absent states are drawn with the normal colour, never muted.
        Assert.False(RelayLicenseText.IsMuted(none));
        Assert.False(RelayLicenseText.IsMuted(readOnly));
        Assert.False(RelayLicenseText.IsMuted(null));
    }

    [Fact]
    public void LastReport_SurvivesRestart()
    {
        using var temp = new TempDir();
        var path = temp.Combine("relay-state.json");
        var received = DateTimeOffset.Parse("2026-12-02T05:30:00Z");
        var expires = DateTimeOffset.Parse("2027-03-12T00:00:00Z");

        var store = new RelayStateFile(path).ForSession(new string('a', 32));
        store.Update(st =>
        {
            st.Sid = new string('a', 32);
            st.License = new RelayLicenseReport("active", "rustore", "pro", expires, null, received);
        });

        var restored = new RelayStateFile(path).ForSession(new string('a', 32));

        Assert.Equal(new string('a', 32), restored.Current.Sid);
        var license = restored.Current.License;
        Assert.NotNull(license);
        Assert.Equal("active", license!.Tier);
        Assert.Equal("rustore", license.Source);
        Assert.Equal("pro", license.Plan);
        Assert.Equal(expires, license.ExpiresAt);
        Assert.Equal(received, license.ReceivedAt);
    }
}
