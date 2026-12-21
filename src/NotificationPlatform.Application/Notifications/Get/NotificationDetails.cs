namespace NotificationPlatform.Application.Notifications.Get;

public sealed record NotificationDetails(
    Guid Id,
    string TenantId,
    string Channel,
    string Recipient,
    string Subject,
    string Status,
    int AttemptCount,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? FailedAt,
    IReadOnlyList<DeliveryAttemptDetails> Attempts);

public sealed record DeliveryAttemptDetails(
    int AttemptNumber,
    Guid MessageId,
    string Provider,
    string Outcome,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt);
