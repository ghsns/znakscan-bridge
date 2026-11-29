namespace ZnakScanBridge.Core;

/// <summary>
/// Tracks in-flight data transfers (relay upload/download and local HTTP uploads) so the
/// updater can postpone replacing the exe until the current transfer is finished.
/// Counters only — no file names, no contents.
/// </summary>
public sealed class TransferActivity
{
    private int _active;

    /// <summary>Process-wide default; the app shares one instance between server, relay and updater.</summary>
    public static TransferActivity Shared { get; } = new();

    public bool IsActive => Volatile.Read(ref _active) > 0;
    public int ActiveCount => Volatile.Read(ref _active);

    /// <summary>Marks a transfer as running until the returned handle is disposed.</summary>
    public IDisposable Track(string? reason = null)
    {
        Interlocked.Increment(ref _active);
        return new Lease(this);
    }

    /// <summary>Waits until no transfer is running; false when the timeout expired.</summary>
    public bool WaitForIdle(TimeSpan timeout)
    {
        if (!IsActive)
            return true;

        var deadline = DateTime.UtcNow + (timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
        while (IsActive)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
                return false;
            Thread.Sleep(left < TimeSpan.FromMilliseconds(50) ? left : TimeSpan.FromMilliseconds(50));
        }
        return true;
    }

    private sealed class Lease : IDisposable
    {
        private TransferActivity? _owner;

        public Lease(TransferActivity owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is not null)
                Interlocked.Decrement(ref owner._active);
        }
    }
}
