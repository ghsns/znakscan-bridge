namespace ZnakScanBridge.Core;

public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public string InDir { get; set; } = "";
    public string OutDir { get; set; } = "";
    public string ProcessedDir { get; set; } = "";
    public bool DeleteAfterProcess { get; set; }
    public int Port { get; set; } = 8737;
    public string Token { get; set; } = "";
    public bool Autostart { get; set; }
    public bool ShowWindowOnStart { get; set; } = true;
    public bool AllowCgnat { get; set; } = true;
    public List<PairedDevice> PairedDevices { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? LastAddress { get; set; }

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
        return clone;
    }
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
