using System.Security.Cryptography;
using System.Text;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Domain.UnitTests;

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    public static readonly Guid MessageId = Guid.CreateVersion7(Now);

    public static RequestFingerprint Fingerprint(string request = "request-body") =>
        RequestFingerprint.FromBytes(SHA256.HashData(Encoding.UTF8.GetBytes(request)));

    public static Notification NewNotification(DateTimeOffset? now = null) =>
        Notification.Create(
            TenantId.Create("acme"),
            IdempotencyKey.Create("key-123"),
            Fingerprint(),
            EmailAddress.Create("jane@example.com"),
            EmailContent.Create("Welcome", "Hello Jane"),
            now ?? Now);

    public static AttemptExecution Execution(int secondsAfterNow = 1) =>
        AttemptExecution.Create(
            MessageId,
            "Smtp",
            Now.AddSeconds(secondsAfterNow),
            Now.AddSeconds(secondsAfterNow).AddMilliseconds(250));

    public static DeliveryError Transient() => DeliveryError.Create("451", "Temporary local problem");

    public static DeliveryError Permanent() => DeliveryError.Create("550", "Mailbox unavailable");
}
