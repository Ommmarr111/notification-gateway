using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Domain.Notifications;

namespace NotificationPlatform.Application.Notifications.Replay;

public enum ReplayDecision
{
    /// <summary>Re-publish a delivery message (the notification is open, reopened if needed).</summary>
    Replay,

    /// <summary>Already delivered: the dead letter is obsolete and can be discarded.</summary>
    AlreadyDelivered,

    /// <summary>Permanent failure: replaying would only fail again. Keep the dead letter.</summary>
    NotReplayable,

    /// <summary>The notification doesn't exist (poison message). Keep the dead letter.</summary>
    NotFound,
}

/// <param name="AttemptCount">Attempt count at the moment of the decision (used to derive a deterministic replay id).</param>
public sealed record PrepareReplayResult(ReplayDecision Decision, int AttemptCount = 0);

/// <summary>
/// Decides what to do with one dead-lettered delivery message and, if needed, reopens the
/// notification BEFORE the message is re-published (so the consumer will accept the retry).
/// Transport-agnostic: the admin endpoint / broker adapter does the actual moving.
/// </summary>
public sealed class PrepareReplayHandler(
    INotificationRepository notifications,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    public async Task<PrepareReplayResult> HandleAsync(Guid notificationId, CancellationToken cancellationToken)
    {
        var notification = await notifications.GetByIdAsync(notificationId, cancellationToken);

        switch (notification)
        {
            case null:
                return new PrepareReplayResult(ReplayDecision.NotFound);

            case { Status: NotificationStatus.Delivered }:
                return new PrepareReplayResult(ReplayDecision.AlreadyDelivered, notification.AttemptCount);

            case { Status: NotificationStatus.Failed, CanReopen: false }:
                return new PrepareReplayResult(ReplayDecision.NotReplayable, notification.AttemptCount);

            case { Status: NotificationStatus.Failed }:
                notification.Reopen(timeProvider.GetUtcNow());
                await unitOfWork.SaveChangesAsync(cancellationToken);
                return new PrepareReplayResult(ReplayDecision.Replay, notification.AttemptCount);

            default:
                // Pending / Retrying: dead-lettered without a final outcome (e.g. a crash loop hit the
                // broker's delivery limit). Nothing to reopen, just give it another delivery.
                return new PrepareReplayResult(ReplayDecision.Replay, notification.AttemptCount);
        }
    }
}
