namespace ZnakScanBridge.Core;

using System.Text.Json.Serialization;

public sealed class AppConfig
{
    public int Version { get; set; } = 2;
    public string InDir { get; set; } = "";
    public string OutDir { get; set; } = "";
    public string ProcessedDir { get; set; } = "";
    public bool DeleteAfterProcess { get; set; }
    public int Port { get; set; } = 8737;
    public string Token { get; set; } = "";
    /// <summary>
    /// Отдельный ключ для локального API очереди сканов (<c>X-Scan-Key</c>).
    /// Генерируется при первом запуске/миграции и хранится как DPAPI-секрет.
    /// Не совпадает с <see cref="Token"/> и не даёт доступа к заданиям.
    /// </summary>
    public string ScanApiKey { get; set; } = "";
    public bool Autostart { get; set; }
    public bool ShowWindowOnStart { get; set; } = true;
    /// <summary>Closing the window hides it to the tray instead of exiting.</summary>
    public bool MinimizeToTrayOnClose { get; set; } = true;
    /// <summary>Delete files from Processed after N days; 0 keeps them forever.</summary>
    public int ProcessedRetentionDays { get; set; } = 30;
    /// <summary>Delete files from Out after N days; 0 keeps them forever (not recommended: Out holds real codes).</summary>
    public int OutRetentionDays { get; set; } = 30;
    /// <summary>
    /// 1С compatibility mode: after ack the last result is copied to <c>Out\result.csv</c>,
    /// because the processing reads exactly that name. On by default for the pilot.
    /// </summary>
    public bool CopyResultCsvFor1C { get; set; } = true;
    /// <summary>Restrict Out/Processed (and <see cref="SecuredExtraDirs"/>) to the current user and SYSTEM.</summary>
    public bool SecureFolders { get; set; } = true;
    /// <summary>Optional 1С service group granted modify on the secured folders («DOMAIN\Group»).</summary>
    public string OneCGroup { get; set; } = "";
    /// <summary>Extra folders to secure, e.g. the exchange root that holds report.txt.</summary>
    public List<string> SecuredExtraDirs { get; set; } = new();
    /// <summary>Show «Отправить → ZnakScan» in the Explorer SendTo menu.</summary>
    public bool ExplorerSendTo { get; set; } = true;
    public bool AllowCgnat { get; set; } = true;
    /// <summary>
    /// Accept <c>/pair?token=&lt;shared token&gt;</c> (the QR of Bridge ≤ 1.2.8) and a
    /// <c>POST /pair</c> with the shared token. Off by default: the master token in a
    /// QR is a permanent password that survives a device revoke. Phones that already
    /// have their own device token are not affected by this switch.
    /// </summary>
    public bool AllowLegacyPairToken { get; set; }
    /// <summary>Tray balloon types. Missing in old configs: everything stays on.</summary>
    public NotificationSettings Notifications { get; set; } = new();
    public List<PairedDevice> PairedDevices { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? LastAddress { get; set; }

    // Internet mode (relay v2). Old configs get these defaults during Normalize().
    public string RelayUrl { get; set; } = RelayDefaults.Url;
    public bool RelayEnabled { get; set; }
    public string RelayBridgeKey { get; set; } = "";
    /// <summary>Local random secret used only to derive the relay pseudonym (never sent).</summary>
    public string RelayDeviceSecret { get; set; } = "";
    /// <summary>
    /// Minutes after a QR/code is shown during which the poll window stays short (4 s)
    /// so the join is noticed quickly. 0 disables the short window entirely.
    /// </summary>
    public int RelayQrFastMinutes { get; set; } = 3;
    /// <summary>UDP broadcast auto-discovery on the local network (port 8738).</summary>
    public bool LanDiscoveryEnabled { get; set; } = true;
    /// <summary>Send sanitized crash/error reports to the relay error endpoint.</summary>
    public bool ErrorReportEnabled { get; set; } = true;
    /// <summary>Shared key for <c>X-Error-Key</c>; env <c>ZNAKSCAN_ERROR_KEY</c> overrides it.</summary>
    public string ErrorReportKey { get; set; } = "";
    /// <summary>
    /// Internet-mode phones. Each entry is an independent relay v2 session with its
    /// own code/QR and SAS, so several phones can work at once.
    /// </summary>
    public List<RelaySession> RelaySessions { get; set; } = new();
    /// <summary>Legacy single session (Bridge ≤ 1.3.0). Read once, migrated into <see cref="RelaySessions"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RelaySession? RelaySession { get; set; }

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } docs
            ? docs
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents"),
            "ZnakScan");

    public static AppConfig CreateDefault(string? root = null)
    {
        var baseRoot = root ?? DefaultRoot;
        return new AppConfig
        {
            InDir = Path.Combine(baseRoot, "In"),
            OutDir = Path.Combine(baseRoot, "Out"),
            ProcessedDir = Path.Combine(baseRoot, "Processed"),
            Port = 8737,
            Token = TokenGenerator.Create(),
            AllowCgnat = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    public AppConfig Clone()
    {
        var clone = (AppConfig)MemberwiseClone();
        clone.PairedDevices = PairedDevices?
            .Where(d => d is not null)
            .Select(d => d.Clone())
            .ToList() ?? new List<PairedDevice>();
        clone.RelaySession = RelaySession?.Clone();
        clone.RelaySessions = RelaySessions?
            .Where(s => s is not null)
            .Select(s => s.Clone())
            .ToList() ?? new List<RelaySession>();
        clone.SecuredExtraDirs = SecuredExtraDirs?.ToList() ?? new List<string>();
        clone.Notifications = Notifications?.Clone() ?? new NotificationSettings();
        return clone;
    }
}

public static class RelayDefaults
{
    public const string Url = "https://relay.znakscan.vip";
    public const string ProductLabel = "ZnakScan Bridge";
    public const string UserAgent = "ZnakScanBridge/1.2";
    /// <summary>Upper bound of simultaneously connected phones (one relay session each).</summary>
    public const int MaxPhones = 8;
}

/// <summary>One relay v2 session of this Bridge: one phone in internet mode.</summary>
public sealed class RelaySession
{
    public string Sid { get; set; } = "";
    public string Token { get; set; } = "";
    public string ShortCode { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string Sas { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string PrivateKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string Label { get; set; } = RelayDefaults.ProductLabel;
    /// <summary>Operator-visible phone name, e.g. «Касса 1». Never sent to the relay.</summary>
    public string Name { get; set; } = "";

    public RelaySession Clone() => new()
    {
        Sid = Sid,
        Token = Token,
        ShortCode = ShortCode,
        Fingerprint = Fingerprint,
        Sas = Sas,
        PublicKey = PublicKey,
        PrivateKey = PrivateKey,
        CreatedAt = CreatedAt,
        ExpiresAt = ExpiresAt,
        Label = Label,
        Name = Name,
    };
}

public sealed class PairedDevice
{
    /// <summary>Stable device id from <c>X-Device-Id</c>; empty for very old pairings.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public DateTimeOffset PairedAt { get; set; }
    public string? UserAgent { get; set; }
    public string? Platform { get; set; }
    /// <summary>SHA-256 (hex) of this device's own bearer token. The token itself is never stored.</summary>
    public string TokenHash { get; set; } = "";
    /// <summary>Previous token hash, honoured for a day after a re-pair (race-safe rotation).</summary>
    public string? PreviousTokenHash { get; set; }
    public DateTimeOffset? PreviousTokenUntil { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    /// <summary>Record created before per-device tokens: only the shared token works.</summary>
    public bool Legacy { get; set; }

    public string ShortId => Id.Length <= 12 ? Id : Id[..12];

    public PairedDevice Clone() => new()
    {
        Id = Id,
        Name = Name,
        Ip = Ip,
        PairedAt = PairedAt,
        UserAgent = UserAgent,
        Platform = Platform,
        TokenHash = TokenHash,
        PreviousTokenHash = PreviousTokenHash,
        PreviousTokenUntil = PreviousTokenUntil,
        LastSeenAt = LastSeenAt,
        Legacy = Legacy,
    };
}
