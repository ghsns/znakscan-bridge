namespace ZnakScanBridge.Core;

/// <summary>
/// Async auto-reset event used by long-polling (/tasks?wait=25).
/// A pulse wakes all current waiters; waiters that arrive later wait for the next pulse.
/// </summary>
public sealed class ChangeSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource _tcs = NewTcs();

    private static TaskCompletionSource NewTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Pulse()
    {
        TaskCompletionSource tcs;
        lock (_gate)
        {
            tcs = _tcs;
            _tcs = NewTcs();
        }
        tcs.TrySetResult();
    }

    /// <summary>Returns true if pulsed, false on timeout/cancellation.</summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        TaskCompletionSource tcs;
        lock (_gate) tcs = _tcs;

        if (timeout <= TimeSpan.Zero)
            return tcs.Task.IsCompleted;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var delay = Task.Delay(Timeout.Infinite, timeoutCts.Token);

        var completed = await Task.WhenAny(tcs.Task, delay).ConfigureAwait(false);
        return completed == tcs.Task && tcs.Task.IsCompletedSuccessfully;
    }
}
