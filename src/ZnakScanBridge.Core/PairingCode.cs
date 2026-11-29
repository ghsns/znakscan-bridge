using System.Globalization;
using System.Security.Cryptography;

namespace ZnakScanBridge.Core;

/// <summary>
/// Short-lived six-digit pairing code shown in the Bridge window. It is generated
/// at startup, rotates hourly (or on demand) and lives only in memory.
/// </summary>
public sealed class PairingCode : IDisposable
{
    private readonly object _gate = new();
    private readonly TimeSpan _lifetime;
    private readonly TimeProvider _time;
    private readonly Timer? _timer;
    private string _code;
    private DateTimeOffset _rotatedAt;
    private bool _disposed;

    public PairingCode(TimeSpan? lifetime = null, TimeProvider? time = null, bool autoRotate = true)
    {
        _lifetime = lifetime ?? TimeSpan.FromHours(1);
        _time = time ?? TimeProvider.System;
        _code = Generate();
        _rotatedAt = _time.GetUtcNow();

        if (autoRotate && _lifetime > TimeSpan.Zero)
        {
            _timer = new Timer(_ => SafeRotate(), null, _lifetime, _lifetime);
        }
    }

    public event Action? Changed;

    public string Current
    {
        get { lock (_gate) return _code; }
    }

    public DateTimeOffset RotatedAt
    {
        get { lock (_gate) return _rotatedAt; }
    }

    public DateTimeOffset ExpiresAt => RotatedAt + _lifetime;

    /// <summary>Constant-time comparison; spaces and dashes in user input are ignored.</summary>
    public bool Matches(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        var digits = new string(candidate.Where(c => c is >= '0' and <= '9').ToArray());
        if (digits.Length != 6)
            return false;

        string current;
        lock (_gate)
            current = _code;

        return TokenGenerator.FixedTimeEquals(current, digits);
    }

    public string Rotate()
    {
        string code;
        lock (_gate)
        {
            _code = Generate();
            _rotatedAt = _time.GetUtcNow();
            code = _code;
        }

        try { Changed?.Invoke(); } catch { /* UI subscriber */ }
        return code;
    }

    private void SafeRotate()
    {
        try
        {
            if (!_disposed)
                Rotate();
        }
        catch
        {
            // Pairing must not take down the timer callback.
        }
    }

    private static string Generate() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    public static string Display(string code) =>
        code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _timer?.Dispose();
    }
}
