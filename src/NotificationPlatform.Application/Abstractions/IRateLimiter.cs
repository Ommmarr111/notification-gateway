using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.Abstractions;

/// <summary>
/// Per-tenant, per-channel admission control: a short-term RATE limit (burst + sustained rate)
/// and a long-term QUOTA (per UTC day). Acquiring consumes one unit of both, atomically.
/// </summary>
public interface IRateLimiter
{
    Task<RateLimitDecision> TryAcquireAsync(TenantId tenantId, Channel channel, CancellationToken cancellationToken);
}

public enum RateLimitRejection
{
    None,

    /// <summary>Too many requests right now; retry in seconds.</summary>
    RateLimit,

    /// <summary>The tenant's quota for the period is used up; retry after the period resets.</summary>
    Quota,
}

public sealed record RateLimitDecision(bool IsAllowed, RateLimitRejection Rejection, TimeSpan RetryAfter)
{
    public static RateLimitDecision Allowed { get; } = new(true, RateLimitRejection.None, TimeSpan.Zero);

    public static RateLimitDecision RateLimited(TimeSpan retryAfter) => new(false, RateLimitRejection.RateLimit, retryAfter);

    public static RateLimitDecision QuotaExceeded(TimeSpan retryAfter) => new(false, RateLimitRejection.Quota, retryAfter);
}
