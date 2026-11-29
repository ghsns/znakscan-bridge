namespace ZnakScanBridge.Core;

/// <summary>Exponential backoff for relay network errors: 2, 5, 15, 60, 300 s, +0..20 % jitter.</summary>
public static class RelayBackoff
{
    private static readonly int[] Seconds = { 2, 5, 15, 60, 300 };

    public static TimeSpan Delay(int attempt, Random? random = null)
    {
        var index = Math.Clamp(attempt, 0, Seconds.Length - 1);
        var baseSeconds = Seconds[index];
        var jitter = (random ?? Random.Shared).NextDouble() * 0.2;
        return TimeSpan.FromSeconds(baseSeconds * (1.0 + jitter));
    }

    public static TimeSpan ForApiError(RelayApiException ex, int attempt, Random? random = null)
    {
        if (ex.Status == 429)
            return TimeSpan.FromSeconds(Math.Clamp(ex.RetryAfter ?? 30, 1, 3600));
        return Delay(attempt, random);
    }
}
