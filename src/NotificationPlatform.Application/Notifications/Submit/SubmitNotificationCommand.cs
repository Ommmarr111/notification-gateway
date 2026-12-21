using NotificationPlatform.Application.Abstractions;

namespace NotificationPlatform.Application.Notifications.Submit;

/// <summary>Raw (unvalidated) input. Validation happens in the Domain value objects.</summary>
public sealed record SubmitNotificationCommand(
    string? TenantId,
    string? IdempotencyKey,
    string? Recipient,
    string? Subject,
    string? Body);

public enum SubmitNotificationStatus
{
    /// <summary>New notification accepted and queued for delivery.</summary>
    Accepted,

    /// <summary>Same key, same request: the original notification is returned, nothing is re-queued.</summary>
    Replayed,

    /// <summary>Same key, DIFFERENT request: client error (HTTP 422).</summary>
    IdempotencyKeyMismatch,

    /// <summary>The tenant's rate limit or quota is exhausted (HTTP 429). Nothing was stored.</summary>
    RateLimited,
}

public sealed record SubmitNotificationResult(
    SubmitNotificationStatus Status,
    Guid NotificationId,
    RateLimitDecision? RateLimit = null)
{
    public static SubmitNotificationResult Accepted(Guid id) => new(SubmitNotificationStatus.Accepted, id);

    public static SubmitNotificationResult Replayed(Guid id) => new(SubmitNotificationStatus.Replayed, id);

    public static SubmitNotificationResult Mismatch(Guid existingId) =>
        new(SubmitNotificationStatus.IdempotencyKeyMismatch, existingId);

    public static SubmitNotificationResult Limited(RateLimitDecision decision) =>
        new(SubmitNotificationStatus.RateLimited, Guid.Empty, decision);
}
