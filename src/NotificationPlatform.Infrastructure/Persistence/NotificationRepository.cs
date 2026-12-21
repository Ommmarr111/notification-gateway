using Microsoft.EntityFrameworkCore;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Infrastructure.Persistence;

internal sealed class NotificationRepository(NotificationDbContext db) : INotificationRepository
{
    public Task<Notification?> GetByIdAsync(Guid id, CancellationToken cancellationToken) =>
        db.Notifications
            .Include(n => n.Attempts)
            .SingleOrDefaultAsync(n => n.Id == id, cancellationToken);

    public Task<Notification?> FindByIdempotencyKeyAsync(
        TenantId tenantId,
        IdempotencyKey idempotencyKey,
        CancellationToken cancellationToken) =>
        db.Notifications
            .AsNoTracking()
            .SingleOrDefaultAsync(n => n.TenantId == tenantId && n.IdempotencyKey == idempotencyKey, cancellationToken);

    public void Add(Notification notification) => db.Notifications.Add(notification);
}
