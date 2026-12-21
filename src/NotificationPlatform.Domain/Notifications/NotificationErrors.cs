namespace NotificationPlatform.Domain.Notifications;

/// <summary>Stable error codes. Treat these as public API: never rename, only add.</summary>
public static class NotificationErrors
{
    public const string InvalidTenantId = "notification.invalid_tenant_id";
    public const string InvalidIdempotencyKey = "notification.invalid_idempotency_key";
    public const string InvalidRecipient = "notification.invalid_recipient";
    public const string InvalidSubject = "notification.invalid_subject";
    public const string InvalidBody = "notification.invalid_body";
    public const string AlreadyTerminal = "notification.already_terminal";
    public const string NotReopenable = "notification.not_reopenable";
}
