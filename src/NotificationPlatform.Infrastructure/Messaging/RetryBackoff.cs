namespace NotificationPlatform.Infrastructure.Messaging;

internal static class RetryBackoff
{
    /// <summary>
    /// Exponential backoff with symmetric jitter: base × 2^(tier-1), capped, then ±jitter.
    /// </summary>
    /// <param name="tier">1-based retry tier (= the attempt that just failed, capped at the tier count).</param>
    public static TimeSpan Compute(int tier, RetryOptions options, Random random)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(tier, 1);

        var exponential = options.BaseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(tier - 1, 30));
        var capped = Math.Min(exponential, options.MaxDelay.TotalMilliseconds);
        var jitter = 1 + (((random.NextDouble() * 2) - 1) * options.JitterFactor);

        return TimeSpan.FromMilliseconds(Math.Max(1, Math.Round(capped * jitter)));
    }
}
