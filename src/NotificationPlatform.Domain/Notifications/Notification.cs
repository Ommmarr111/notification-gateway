using NotificationPlatform.Domain.Common;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Domain.Notifications;

/// <summary>
/// Aggregate root for a single notification request and its delivery lifecycle.
///
/// Invariants owned here (and mirrored by DB constraints as defense in depth):
///  - Terminal states (Delivered, Failed) are final: no further attempts may be recorded.
///  - Attempt numbers are contiguous from 1 and equal <see cref="AttemptCount"/>.
///  - DeliveredAt is set iff Status == Delivered; FailedAt is set iff Status == Failed.
///  - The retry budget decision (Retrying vs Failed) is made here, not in the consumer,
///    so there is exactly one place that decides whether a notification is "dead".
/// </summary>
public sealed class Notification : AggregateRoot<Guid>
{
    /// <summary>Width of the last_error column. "code: message" can exceed it, so it is truncated.</summary>
    public const int MaxLastErrorLength = 2000;

    private readonly List<DeliveryAttempt> _attempts = [];

    private Notification(
        Guid id,
        TenantId tenantId,
        IdempotencyKey idempotencyKey,
        RequestFingerprint requestFingerprint,
        EmailAddress recipient,
        EmailContent content,
        DateTimeOffset createdAt)
        : base(id)
    {
        TenantId = tenantId;
        IdempotencyKey = idempotencyKey;
        RequestFingerprint = requestFingerprint;
        Channel = Channel.Email;
        Recipient = recipient;
        Content = content;
        Status = NotificationStatus.Pending;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    /// <summary>Persistence-only constructor.</summary>
    private Notification()
    {
        TenantId = null!;
        IdempotencyKey = null!;
        RequestFingerprint = null!;
        Recipient = null!;
        Content = null!;
    }

    public TenantId TenantId { get; private set; }

    public IdempotencyKey IdempotencyKey { get; private set; }

    public RequestFingerprint RequestFingerprint { get; private set; }

    public Channel Channel { get; private set; }

    public EmailAddress Recipient { get; private set; }

    public EmailContent Content { get; private set; }

    public NotificationStatus Status { get; private set; }

    public int AttemptCount { get; private set; }

    public string? LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset? DeliveredAt { get; private set; }

    public DateTimeOffset? FailedAt { get; private set; }

    public IReadOnlyList<DeliveryAttempt> Attempts => _attempts.AsReadOnly();

    public bool IsTerminal => Status is NotificationStatus.Delivered or NotificationStatus.Failed;

    public static Notification Create(
        TenantId tenantId,
        IdempotencyKey idempotencyKey,
        RequestFingerprint requestFingerprint,
        EmailAddress recipient,
        EmailContent content,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(idempotencyKey);
        ArgumentNullException.ThrowIfNull(requestFingerprint);
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(content);

        var utcNow = now.ToUniversalTime();

        // UUIDv7: time-ordered, so inserts append to the right edge of the PK B-tree
        // instead of splitting random pages (the classic UUIDv4 write-amplification problem).
        return new Notification(
            Guid.CreateVersion7(utcNow),
            tenantId,
            idempotencyKey,
            requestFingerprint,
            recipient,
            content,
            utcNow);
    }

    /// <summary>
    /// True when a request arriving with the same idempotency key is a genuine replay.
    /// False means the client reused a key for a different payload (→ 422).
    /// </summary>
    public bool IsSameRequestAs(RequestFingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        return RequestFingerprint.Equals(fingerprint);
    }

    public void RecordDelivered(AttemptExecution execution)
    {
        AppendAttempt(execution, DeliveryOutcome.Succeeded, error: null);

        Status = NotificationStatus.Delivered;
        DeliveredAt = execution.CompletedAt;
        LastError = null;
    }

    /// <param name="maxAttempts">
    /// Total attempt budget (first try included). When this failure consumes the last
    /// attempt the notification becomes <see cref="NotificationStatus.Failed"/>;
    /// otherwise <see cref="NotificationStatus.Retrying"/>.
    /// </param>
    public void RecordTransientFailure(AttemptExecution execution, DeliveryError error, int maxAttempts)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        AppendAttempt(execution, DeliveryOutcome.TransientFailure, error);
        LastError = Summarize(error);

        if (AttemptCount >= maxAttempts)
        {
            Status = NotificationStatus.Failed;
            FailedAt = execution.CompletedAt;
        }
        else
        {
            Status = NotificationStatus.Retrying;
        }
    }

    public void RecordPermanentFailure(AttemptExecution execution, DeliveryError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        AppendAttempt(execution, DeliveryOutcome.PermanentFailure, error);

        Status = NotificationStatus.Failed;
        FailedAt = execution.CompletedAt;
        LastError = Summarize(error);
    }

    /// <summary>
    /// True when an operator may give this notification another chance: it failed because the
    /// retry budget ran out on TRANSIENT errors (e.g. the provider was down). A permanent failure
    /// (bad mailbox) would just fail again, so it is not reopenable.
    /// </summary>
    public bool CanReopen =>
        Status == NotificationStatus.Failed
        && _attempts.MaxBy(a => a.AttemptNumber)?.Outcome == DeliveryOutcome.TransientFailure;

    /// <summary>True when the notification is Failed and <paramref name="messageId"/> made the final attempt.</summary>
    public bool WasFailedBy(Guid messageId) =>
        Status == NotificationStatus.Failed
        && _attempts.MaxBy(a => a.AttemptNumber)?.MessageId == messageId;

    /// <summary>
    /// Operator action (DLQ replay): Failed → Retrying, keeping the full attempt history.
    /// The retry budget is NOT reset, so each replay grants exactly one more attempt; if that
    /// fails transiently the notification fails again and goes back to the dead-letter queue.
    /// </summary>
    public void Reopen(DateTimeOffset now)
    {
        if (!CanReopen)
        {
            throw new DomainException(
                NotificationErrors.NotReopenable,
                $"Notification {Id} is {Status} and cannot be reopened; only transient-exhausted failures can.");
        }

        Status = NotificationStatus.Retrying;
        FailedAt = null;
        UpdatedAt = now.ToUniversalTime();
    }

    private void AppendAttempt(AttemptExecution execution, DeliveryOutcome outcome, DeliveryError? error)
    {
        ArgumentNullException.ThrowIfNull(execution);

        if (IsTerminal)
        {
            // Reaching this means the consumer's idempotency guard was bypassed
            // (e.g. a redelivery racing a commit). Refuse loudly rather than corrupt history.
            throw new DomainException(
                NotificationErrors.AlreadyTerminal,
                $"Notification {Id} is already {Status}; no further delivery attempts can be recorded.");
        }

        var attempt = new DeliveryAttempt(Id, AttemptCount + 1, execution, outcome, error);
        _attempts.Add(attempt);
        AttemptCount = attempt.AttemptNumber;
        UpdatedAt = execution.CompletedAt;
    }

    private static string Summarize(DeliveryError error)
    {
        var text = error.ToString();
        return text.Length > MaxLastErrorLength ? text[..MaxLastErrorLength] : text;
    }
}
