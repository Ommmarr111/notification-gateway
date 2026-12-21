using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.Abstractions;

public interface INotificationRepository
{
    /// <summary>Loads the aggregate (with its attempts) for modification.</summary>
    Task<Notification?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Idempotency lookup. Read-only: the result is not tracked for changes.</summary>
    Task<Notification?> FindByIdempotencyKeyAsync(
        TenantId tenantId,
        IdempotencyKey idempotencyKey,
        CancellationToken cancellationToken);

    void Add(Notification notification);
}
