using System.Globalization;
using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// Parses the phone's license status carried in a relay <c>type="progress"</c>
/// message. Purely informational: unknown kinds/tiers are ignored, never an error.
/// </summary>
public static class RelayLicense
{
    public const string ProgressType = "progress";
    public const string Kind = "license";

    private static readonly string[] KnownTiers = { "active", "grace", "read_only", "none" };

    /// <summary>
    /// Returns the report for <c>{"kind":"license",...}</c> and <c>null</c> for any
    /// other progress kind or malformed payload. Callers ignore <c>null</c> silently.
    /// </summary>
    public static RelayLicenseReport? Parse(byte[] plain, DateTimeOffset receivedAt)
    {
        if (plain.Length == 0 || plain.Length > 8 * 1024)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(plain);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (!string.Equals(GetString(root, "kind"), Kind, StringComparison.OrdinalIgnoreCase))
                return null;

            var tier = (GetString(root, "tier") ?? "").Trim().ToLowerInvariant();
            if (Array.IndexOf(KnownTiers, tier) < 0)
                return null;

            var source = (GetString(root, "source") ?? "").Trim().ToLowerInvariant();
            if (source is not ("rustore" or "key"))
                source = null;

            var plan = GetString(root, "plan");
            if (string.IsNullOrWhiteSpace(plan))
                plan = null;
            else if (plan.Length > 64)
                plan = plan[..64];

            return new RelayLicenseReport(
                tier,
                source,
                plan,
                GetDate(root, "expires_at"),
                GetDate(root, "grace_until"),
                receivedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            _ => null,
        };
    }

    private static DateTimeOffset? GetDate(JsonElement obj, string name)
    {
        var s = GetString(obj, name);
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }
}

/// <summary>
/// Progress message from the phone: its kind, the task id for release and the
/// optional operator-visible phone name (decrypted from the E2E payload).
/// </summary>
public sealed record RelayProgressMessage(string Kind, string? TaskId, string? DeviceName = null);

/// <summary>
/// Generic parser for <c>type="progress"</c> payloads. The relay only allows the
/// phone→bridge types result|progress, so control messages travel here.
/// </summary>
public static class RelayProgress
{
    public const string ReleaseKind = "release";

    /// <summary>Phone switched to the local channel: stop handing internet tasks to it.</summary>
    public const string PauseKind = "pause";

    /// <summary>Phone is back on the internet channel: dispatch tasks to it again.</summary>
    public const string ResumeKind = "resume";

    /// <summary>Phone reports its operator-visible name inside the encrypted payload.</summary>
    public const string PresenceKind = "presence";

    public static RelayProgressMessage? Parse(byte[] plain)
    {
        if (plain.Length == 0 || plain.Length > 8 * 1024)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(plain);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var kind = GetString(root, "kind");
            if (string.IsNullOrWhiteSpace(kind))
                return null;

            return new RelayProgressMessage(
                kind.Trim().ToLowerInvariant(),
                GetString(root, "task_id")?.Trim(),
                GetString(root, "device_name"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            _ => null,
        };
    }
}

/// <summary>
/// One-line text for the main window. Dates are local, <c>dd.MM.yyyy</c>.
/// </summary>
public static class RelayLicenseText
{
    public static string Describe(RelayLicenseReport? report)
    {
        if (report is null)
            return "Лицензия телефона: нет данных";

        var until = report.ExpiresAt ?? report.GraceUntil;
        var grace = report.GraceUntil ?? report.ExpiresAt;
        return report.Tier switch
        {
            "active" => until is { } d
                ? $"Лицензия телефона: активна до {Date(d)}"
                : "Лицензия телефона: активна",
            "grace" => grace is { } g
                ? $"Лицензия телефона: истекает {Date(g)} (grace)"
                : "Лицензия телефона: истекает (grace)",
            "read_only" => "Лицензия телефона: только чтение",
            "none" => "Лицензия телефона: нет подписки",
            _ => "Лицензия телефона: нет данных",
        };
    }

    /// <summary>
    /// Healthy states are drawn muted; expired/absent ones use the normal text colour.
    /// Never an alarm colour: this is information, not a permission check.
    /// </summary>
    public static bool IsMuted(RelayLicenseReport? report) =>
        report?.Tier is "active" or "grace";

    private static string Date(DateTimeOffset value) =>
        value.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
}
