namespace ZnakScanBridge.Core;

public sealed class AppConfig
{
    public int Version { get; set; } = 2;
    public string InDir { get; set; } = "";
    public string OutDir { get; set; } = "";
    public string ProcessedDir { get; set; } = "";
    public bool DeleteAfterProcess { get; set; }
    public int Port { get; set; } = 8737;
    public string Token { get; set; } = "";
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
    public List<PairedDevice> PairedDevices { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? LastAddress { get; set; }

    // Internet mode (relay v2). Old configs get these defaults during Normalize().
    public string RelayUrl { get; set; } = RelayDefaults.Url;
    public bool RelayEnabled { get; set; }
    public string RelayBridgeKey { get; set; } = "";
    /// <summary>Local random secret used only to derive the relay pseudonym (never sent).</summary>
    public string RelayDeviceSecret { get; set; } = "";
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
        clone.SecuredExtraDirs = SecuredExtraDirs?.ToList() ?? new List<string>();
        return clone;
    }
}

public static class RelayDefaults
{
    public const string Url = "https://relay.znakscan.vip";
    public const string ProductLabel = "ZnakScan Bridge";
    public const string UserAgent = "ZnakScanBridge/1.2";
}

/// <summary>State of the one relay v2 session created by this Bridge installation.</summary>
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
    };
}

public sealed class PairedDevice
{
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public DateTimeOffset PairedAt { get; set; }
    public string? UserAgent { get; set; }
    public string? Platform { get; set; }

    public PairedDevice Clone() => new()
    {
        Name = Name,
        Ip = Ip,
        PairedAt = PairedAt,
        UserAgent = UserAgent,
        Platform = Platform,
    };
}
