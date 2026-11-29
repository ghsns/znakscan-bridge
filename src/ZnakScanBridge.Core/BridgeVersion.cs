using System.Globalization;

namespace ZnakScanBridge.Core;

/// <summary>
/// SemVer-lite ("major.minor.patch") used to compare the running Bridge build with
/// the version published by the update endpoint. Only the numeric triple matters:
/// a leading "v", build metadata ("+sha") and pre-release tags ("-beta.1") are
/// ignored, so "1.2.2", "v1.2.2" and "1.2.2+build.7" are the same version.
/// </summary>
public readonly struct BridgeVersion : IComparable<BridgeVersion>, IEquatable<BridgeVersion>
{
    public BridgeVersion(int major, int minor, int patch)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
    }

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }

    public static BridgeVersion Parse(string text) =>
        TryParse(text, out var version)
            ? version
            : throw new FormatException($"Некорректная версия: «{text}».");

    public static bool TryParse(string? text, out BridgeVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var value = text.Trim();
        if (value.Length > 1 && (value[0] == 'v' || value[0] == 'V'))
            value = value[1..];

        var cut = value.IndexOfAny(new[] { '+', '-', ' ' });
        if (cut >= 0)
            value = value[..cut];

        var parts = value.Split('.');
        if (parts.Length is < 1 or > 3)
            return false;

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            // NumberStyles.None: digits only (no sign, no separators, no spaces).
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number < 0)
                return false;
            numbers[i] = number;
        }

        version = new BridgeVersion(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    public int CompareTo(BridgeVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0)
            return major;
        var minor = Minor.CompareTo(other.Minor);
        return minor != 0 ? minor : Patch.CompareTo(other.Patch);
    }

    public bool IsNewerThan(BridgeVersion other) => CompareTo(other) > 0;

    public bool Equals(BridgeVersion other) => CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is BridgeVersion other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch);
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    public static bool operator ==(BridgeVersion left, BridgeVersion right) => left.Equals(right);
    public static bool operator !=(BridgeVersion left, BridgeVersion right) => !left.Equals(right);
    public static bool operator >(BridgeVersion left, BridgeVersion right) => left.CompareTo(right) > 0;
    public static bool operator <(BridgeVersion left, BridgeVersion right) => left.CompareTo(right) < 0;
    public static bool operator >=(BridgeVersion left, BridgeVersion right) => left.CompareTo(right) >= 0;
    public static bool operator <=(BridgeVersion left, BridgeVersion right) => left.CompareTo(right) <= 0;
}
