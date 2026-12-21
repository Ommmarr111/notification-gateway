using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.Notifications.Get;

public sealed record GetNotificationQuery(string? TenantId, Guid NotificationId);

public sealed class GetNotificationHandler(INotificationRepository notifications)
{
    /// <returns>
    /// <see langword="null"/> when the notification doesn't exist OR belongs to another tenant:
    /// both are a 404, so ids can't be probed across tenants.
    /// </returns>
    public async Task<NotificationDetails?> HandleAsync(GetNotificationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var tenantId = TenantId.Create(query.TenantId);
        var notification = await notifications.GetByIdAsync(query.NotificationId, cancellationToken);
        if (notification is null || notification.TenantId != tenantId)
        {
            return null;
        }

        return new NotificationDetails(
            notification.Id,
            notification.TenantId.Value,
            notification.Channel.ToString(),
            notification.Recipient.Value,
            notification.Content.Subject,
            notification.Status.ToString(),
            notification.AttemptCount,
            notification.LastError,
            notification.CreatedAt,
            notification.UpdatedAt,
            notification.DeliveredAt,
            notification.FailedAt,
            [
                .. notification.Attempts
                    .OrderBy(a => a.AttemptNumber)
                    .Select(a => new DeliveryAttemptDetails(
                        a.AttemptNumber,
                        a.MessageId,
                        a.Provider,
                        a.Outcome.ToString(),
                        a.ErrorCode,
                        a.ErrorMessage,
                        a.StartedAt,
                        a.CompletedAt)),
            ]);
    }
}
