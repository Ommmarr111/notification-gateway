namespace NotificationPlatform.Application.Contracts;

/// <summary>
/// "Please deliver this email notification." A claim-check: it carries identifiers only,
/// the consumer loads the authoritative state (and current status) from the database.
/// That keeps message bodies small and PII (recipient, body) out of the broker.
/// </summary>
public sealed record EmailNotificationRequestedV1(Guid NotificationId, string TenantId) : IIntegrationMessage
{
    /// <summary>Stable wire name, sent as the AMQP <c>type</c> property.</summary>
    public const string MessageType = "notification.email.requested.v1";
}
