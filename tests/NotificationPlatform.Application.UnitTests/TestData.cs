using NotificationPlatform.Application.Notifications.Submit;

namespace NotificationPlatform.Application.UnitTests;

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    public static SubmitNotificationCommand Submit(
        string tenant = "acme",
        string key = "key-1",
        string recipient = "jane@example.com",
        string subject = "Welcome",
        string body = "Hello Jane") =>
        new(tenant, key, recipient, subject, body);
}
