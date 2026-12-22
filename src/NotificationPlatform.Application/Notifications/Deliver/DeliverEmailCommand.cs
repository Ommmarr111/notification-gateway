namespace NotificationPlatform.Application.Notifications.Deliver;

/// <param name="MessageId">Broker message-id (= outbox message id). Same across retries.</param>
public sealed record DeliverEmailCommand(Guid MessageId, Guid NotificationId);

/// <summary>
/// What happened, phrased so a transport can map it to ACK / retry / dead-letter
/// without knowing anything about email or the domain.
/// </summary>
public enum DeliverEmailOutcome
{
    /// <summary>Email sent and recorded. → ACK.</summary>
    Delivered,

    /// <summary>Transient failure, retry budget left. → schedule a delayed retry, then ACK.</summary>
    RetryScheduled,

    /// <summary>
    /// Permanent failure or retry budget exhausted. → dead-letter. Also returned when the message that
    /// caused the failure is redelivered, because it then never reached the dead-letter queue.
    /// </summary>
    Failed,

    /// <summary>
    /// Nothing was attempted (provider circuit open). No attempt recorded, budget untouched.
    /// → re-publish to the deferral queue for <see cref="DeliverEmailResult.RetryAfter"/>, then ACK.
    /// </summary>
    Deferred,

    /// <summary>Already processed (inbox hit, notification settled by another message, or lost a concurrent race). → ACK.</summary>
    Duplicate,

    /// <summary>The notification does not exist. Poison message. → dead-letter.</summary>
    NotFound,
}

/// <param name="AttemptNumber">The attempt just recorded (0 when no attempt was made).</param>
public sealed record DeliverEmailResult(
    DeliverEmailOutcome Outcome,
    int AttemptNumber = 0,
    string? Error = null,
    TimeSpan RetryAfter = default);
