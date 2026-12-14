namespace NotificationPlatform.Domain.Notifications;

// Persisted as strings (varchar + CHECK constraint), never as ints:
// reordering members must not silently corrupt data.

public enum Channel
{
    Email,
}

/// <summary>
/// Lifecycle:  Pending ──▶ Retrying ──▶ Delivered | Failed
///                │            ▲  │
///                │            └──┘ (further transient failures)
///                └──────────────────▶ Delivered | Failed
/// Delivered and Failed are terminal.
/// </summary>
public enum NotificationStatus
{
    Pending,
    Retrying,
    Delivered,
    Failed,
}

public enum DeliveryOutcome
{
    Succeeded,
    TransientFailure,
    PermanentFailure,
}
