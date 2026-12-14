namespace ZnakScanBridge.Core;

/// <summary>
/// Restart policy for a silent relay long-poll.
///
/// The field bug: the phone showed «Интернет · подключено» (its own poll to the
/// relay worked) while the Bridge's poll loop had stopped answering and the
/// phone's requests were stored for nobody. The old watchdog waited 7 minutes
/// before recreating the worker, and a wedged socket never recovered at all
/// until the operator deleted and re-paired the phone.
///
/// The phone now shows «ПК не отвечает» after 75 s without a relay-reported
/// Bridge contact, so the Bridge must restart its poller before that. Repeated
/// restarts back off (75 s → 150 s → 300 s) so a relay that is genuinely down
/// is not restarted on every watchdog tick.
/// </summary>
public static class RelayWorkerLiveness
{
    /// <summary>First restart after this much silence.</summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(75);

    /// <summary>Backoff ceiling for a session that keeps failing to recover.</summary>
    public static readonly TimeSpan MaxSilenceLimit = TimeSpan.FromMinutes(5);

    /// <summary>Silence budget before the next restart: 75 s, 150 s, then 5 min.</summary>
    public static TimeSpan Limit(int attempts) => attempts switch
    {
        <= 0 => SilenceLimit,
        1 => TimeSpan.FromSeconds(150),
        _ => MaxSilenceLimit,
    };

    /// <summary>
    /// How long this worker has been without a relay answer. A worker that never
    /// succeeded is measured from its start, so an initial connection failure is
    /// restarted as well.
    /// </summary>
    public static TimeSpan SilentFor(
        DateTimeOffset now,
        DateTimeOffset lastSuccess,
        DateTimeOffset started)
    {
        var since = lastSuccess != default ? lastSuccess : started;
        if (since == default)
            return TimeSpan.Zero;
        var silent = now - since;
        return silent > TimeSpan.Zero ? silent : TimeSpan.Zero;
    }

    /// <summary>
    /// [reason] is the operator line for «Операции»; null when nothing is wrong.
    /// A dead loop is always restarted (it cannot recover by itself), while a
    /// live-but-silent loop waits out its current backoff step.
    /// </summary>
    public static bool ShouldRestart(
        TimeSpan silent,
        bool pollLoopDead,
        int attempts,
        out string? reason)
    {
        if (pollLoopDead)
        {
            reason = "цикл опроса завершился";
            return true;
        }

        var limit = Limit(attempts);
        if (silent >= limit)
        {
            reason = $"нет ответа relay {(int)silent.TotalSeconds} с (порог {(int)limit.TotalSeconds} с)";
            return true;
        }

        reason = null;
        return false;
    }
}
