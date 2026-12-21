using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Contracts;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.Notifications.Submit;

/// <summary>
/// Accepts a notification request idempotently and queues it for delivery via the outbox.
/// </summary>
/// <remarks>
/// Idempotency is enforced in two layers:
///  1. A lookup by (tenant, key) handles the common sequential retry.
///  2. The UNIQUE (tenant_id, idempotency_key) constraint handles the race where two
///     identical requests pass step 1 concurrently; the loser re-reads the winner's row.
///  Rate limiting runs AFTER the replay check (replays are free) and BEFORE anything is written.
/// </remarks>
/// <exception cref="Domain.Common.DomainException">The input is invalid.</exception>
public sealed class SubmitNotificationHandler(
    INotificationRepository notifications,
    IOutbox outbox,
    IUnitOfWork unitOfWork,
    IRateLimiter rateLimiter,
    TimeProvider timeProvider)
{
    public async Task<SubmitNotificationResult> HandleAsync(
        SubmitNotificationCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var tenantId = TenantId.Create(command.TenantId);
        var idempotencyKey = IdempotencyKey.Create(command.IdempotencyKey);
        var recipient = EmailAddress.Create(command.Recipient);
        var content = EmailContent.Create(command.Subject, command.Body);
        var fingerprint = RequestFingerprinter.Compute(Channel.Email, recipient, content);

        var existing = await notifications.FindByIdempotencyKeyAsync(tenantId, idempotencyKey, cancellationToken);
        if (existing is not null)
        {
            return CompareWith(existing, fingerprint);
        }

        // Only NEW work is metered: replays above are free, so a client retrying after a timeout
        // never burns quota or gets a 429 for a request that was already accepted.
        var decision = await rateLimiter.TryAcquireAsync(tenantId, Channel.Email, cancellationToken);
        if (!decision.IsAllowed)
        {
            return SubmitNotificationResult.Limited(decision);
        }

        var notification = Notification.Create(
            tenantId, idempotencyKey, fingerprint, recipient, content, timeProvider.GetUtcNow());

        notifications.Add(notification);
        outbox.Enqueue(new EmailNotificationRequestedV1(notification.Id, tenantId.Value));

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            // Lost the race against a concurrent request with the same key.
            var winner = await notifications.FindByIdempotencyKeyAsync(tenantId, idempotencyKey, cancellationToken);
            if (winner is null)
            {
                throw; // Some other unique constraint: not an idempotency race.
            }

            return CompareWith(winner, fingerprint);
        }

        return SubmitNotificationResult.Accepted(notification.Id);
    }

    private static SubmitNotificationResult CompareWith(Notification existing, RequestFingerprint fingerprint) =>
        existing.IsSameRequestAs(fingerprint)
            ? SubmitNotificationResult.Replayed(existing.Id)
            : SubmitNotificationResult.Mismatch(existing.Id);
}
