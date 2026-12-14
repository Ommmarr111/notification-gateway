using NotificationPlatform.Domain.Common;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Domain.Notifications;

/// <summary>
/// Immutable record of one delivery attempt. Part of the <see cref="Notification"/> aggregate:
/// only the aggregate can create one (internal constructor), so attempt numbering and
/// state transitions can never drift apart.
/// </summary>
public sealed class DeliveryAttempt : Entity<Guid>
{
    internal DeliveryAttempt(
        Guid notificationId,
        int attemptNumber,
        AttemptExecution execution,
        DeliveryOutcome outcome,
        DeliveryError? error)
        : base(Guid.CreateVersion7(execution.StartedAt))
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptNumber, 1);

        // Mirrors CHECK ck_delivery_attempts_error: success <=> no error.
        if ((outcome == DeliveryOutcome.Succeeded) != (error is null))
        {
            throw new ArgumentException(
                "A successful attempt must not carry an error, and a failed attempt must.", nameof(error));
        }

        NotificationId = notificationId;
        AttemptNumber = attemptNumber;
        MessageId = execution.MessageId;
        Provider = execution.Provider;
        StartedAt = execution.StartedAt;
        CompletedAt = execution.CompletedAt;
        Outcome = outcome;
        ErrorCode = error?.Code;
        ErrorMessage = error?.Message;
    }

    /// <summary>Persistence-only constructor.</summary>
    private DeliveryAttempt()
    {
        Provider = null!;
    }

    public Guid NotificationId { get; private set; }

    public int AttemptNumber { get; private set; }

    public Guid MessageId { get; private set; }

    public string Provider { get; private set; }

    public DeliveryOutcome Outcome { get; private set; }

    public string? ErrorCode { get; private set; }

    public string? ErrorMessage { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset CompletedAt { get; private set; }
}
