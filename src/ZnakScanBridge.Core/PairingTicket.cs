using System.Security.Cryptography;
using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>Why a presented pairing ticket was not accepted.</summary>
public enum PairingTicketStatus
{
    /// <summary>Accepted; the ticket is now burned.</summary>
    Ok,

    /// <summary>Never issued by this Bridge (typo, other PC, or a stale photo of another QR).</summary>
    Invalid,

    /// <summary>Issued here, but its TTL ran out before it was scanned.</summary>
    Expired,

    /// <summary>Already redeemed by a successful pairing.</summary>
    Used,
}

/// <summary>
/// Short-lived, single-use pairing secret embedded in the QR:
/// <c>http://&lt;ip&gt;:&lt;port&gt;/pair?c=pt1_…</c>.
///
/// The raw value is kept <b>in memory only</b> because the window draws the QR from
/// it; it is never written to the config, the log or <c>/status</c>. Every check
/// hashes the presented value and compares SHA-256 hashes in constant time, so the
/// stored form (see <see cref="CurrentHash"/>) never reveals the ticket.
///
/// The ticket lives <see cref="DefaultLifetime"/> (5 minutes), rotates automatically,
/// burns on the first successful <c>/pair</c>, and burns immediately when the phone
/// pairs by the 6-digit code instead.
/// </summary>
public sealed class PairingTicket : IDisposable
{
    /// <summary>Marks a query value as a ticket (Android detects it too).</summary>
    public const string Prefix = "pt1_";

    /// <summary>Query key of the ticket in the QR link.</summary>
    public const string QueryKey = "c";

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);

    /// <summary>192 random bits — twice the 128-bit minimum; base64url gives 32 characters.</summary>
    public const int EntropyBytes = 24;

    /// <summary>How many burned tickets are remembered to explain «устарел» / «уже использован».</summary>
    private const int MaxRetired = 8;

    private readonly object _gate = new();
    private readonly TimeSpan _lifetime;
    private readonly TimeProvider _time;
    private readonly Timer? _timer;
    private readonly List<RetiredTicket> _retired = new();
    private string _current;
    private string _currentHash;
    private DateTimeOffset _issuedAt;
    private bool _disposed;

    public PairingTicket(TimeSpan? lifetime = null, TimeProvider? time = null, bool autoRotate = true)
    {
        _lifetime = lifetime ?? DefaultLifetime;
        _time = time ?? TimeProvider.System;
        _current = Generate();
        _currentHash = HashOf(_current);
        _issuedAt = _time.GetUtcNow();

        if (autoRotate && _lifetime > TimeSpan.Zero)
            _timer = new Timer(_ => SafeRotate(), null, _lifetime, _lifetime);
    }

    /// <summary>Raised after every rotation (timer, manual or after pairing); the UI redraws the QR.</summary>
    public event Action? Changed;

    /// <summary>Raw ticket for the QR. Never log, persist or return it from the API.</summary>
    public string Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>What the server keeps for matching: <c>sha256:&lt;hex&gt;</c> of the current ticket.</summary>
    public string CurrentHash
    {
        get { lock (_gate) return _currentHash; }
    }

    public DateTimeOffset IssuedAt
    {
        get { lock (_gate) return _issuedAt; }
    }

    public DateTimeOffset ExpiresAt => IssuedAt + _lifetime;

    /// <summary>Time left before the QR rotates; never negative.</summary>
    public TimeSpan Remaining
    {
        get
        {
            var left = ExpiresAt - _time.GetUtcNow();
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>True when the QR must be redrawn: the ticket rotates on the next scan.</summary>
    public bool IsExpired => Remaining == TimeSpan.Zero;

    /// <summary>Stored form of a ticket: only the SHA-256 hash is ever kept or compared.</summary>
    public static string HashOf(string? ticket) => DeviceTokens.Hash((ticket ?? "").Trim());

    /// <summary>Constant-time check without burning the ticket (diagnostics/tests).</summary>
    public bool Matches(string? candidate) => Inspect(candidate) == PairingTicketStatus.Ok;

    /// <summary>
    /// Status of a ticket without burning it — the browser page of the QR link
    /// must not spend the one-time secret before the phone scans it.
    /// </summary>
    public PairingTicketStatus Inspect(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return PairingTicketStatus.Invalid;

        var hash = HashOf(candidate);
        lock (_gate)
            return ClassifyLocked(hash);
    }

    /// <summary>
    /// Single-use redemption. On success the ticket is burned and the next one is
    /// generated straight away, so the QR on screen never shows a used secret.
    /// </summary>
    public bool Redeem(string? candidate, out PairingTicketStatus status)
    {
        status = PairingTicketStatus.Invalid;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        var hash = HashOf(candidate);
        var rotate = false;
        bool accepted;

        lock (_gate)
        {
            status = ClassifyLocked(hash);
            if (status == PairingTicketStatus.Ok)
            {
                // Burn AND rotate in the same critical section: otherwise a racing
                // request still sees the old _currentHash and redeems the same ticket.
                RetireLocked(used: true);
                RotateLocked();
                accepted = true;
                rotate = true;
            }
            else
            {
                accepted = false;
                // The current ticket simply ran out: rotate so the window shows a
                // working QR instead of a dead one.
                if (status == PairingTicketStatus.Expired && SameHash(_currentHash, hash))
                {
                    RetireLocked(used: false);
                    RotateLocked();
                    rotate = true;
                }
            }
        }

        if (rotate)
            RaiseChanged();

        return accepted;
    }

    private PairingTicketStatus ClassifyLocked(string hash)
    {
        if (SameHash(_currentHash, hash))
            return IsExpiredLocked() ? PairingTicketStatus.Expired : PairingTicketStatus.Ok;

        foreach (var retired in _retired)
        {
            if (SameHash(retired.Hash, hash))
                return retired.Used ? PairingTicketStatus.Used : PairingTicketStatus.Expired;
        }

        return PairingTicketStatus.Invalid;
    }

    /// <summary>Burns the current ticket and issues a new one; the QR window redraws.</summary>
    public string Rotate()
    {
        string ticket;
        lock (_gate)
        {
            if (_disposed)
                return _current;
            RetireLocked(used: false);
            ticket = RotateLocked();
        }

        RaiseChanged();
        return ticket;
    }

    /// <summary>Burns everything: a scanned photo of any QR stops working right away.</summary>
    public void Revoke()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _retired.Clear();
            RetireLocked(used: false);
            RotateLocked();
        }

        RaiseChanged();
    }

    private string RotateLocked()
    {
        _current = Generate();
        _currentHash = HashOf(_current);
        _issuedAt = _time.GetUtcNow();
        return _current;
    }

    private void RetireLocked(bool used)
    {
        _retired.Add(new RetiredTicket(_currentHash, used));
        if (_retired.Count > MaxRetired)
            _retired.RemoveRange(0, _retired.Count - MaxRetired);
    }

    private bool IsExpiredLocked() => _time.GetUtcNow() >= _issuedAt + _lifetime;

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

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { /* UI subscriber */ }
    }

    private static string Generate() =>
        Prefix + TokenGenerator.Base64Url(RandomNumberGenerator.GetBytes(EntropyBytes));

    /// <summary>Constant-time comparison of two <c>sha256:&lt;hex&gt;</c> values.</summary>
    private static bool SameHash(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            return false;
        var a = Encoding.ASCII.GetBytes(left);
        var b = Encoding.ASCII.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private sealed record RetiredTicket(string Hash, bool Used);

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
