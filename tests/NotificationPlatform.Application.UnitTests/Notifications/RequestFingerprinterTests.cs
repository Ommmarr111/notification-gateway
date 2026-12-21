using NotificationPlatform.Application.Notifications.Submit;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.UnitTests.Notifications;

public sealed class RequestFingerprinterTests
{
    private static RequestFingerprint Compute(string recipient, string subject, string body) =>
        RequestFingerprinter.Compute(Channel.Email, EmailAddress.Create(recipient), EmailContent.Create(subject, body));

    [Fact]
    public void Is_deterministic()
    {
        Compute("a@x.io", "s", "b").ShouldBe(Compute("a@x.io", "s", "b"));
    }

    [Theory]
    [InlineData("b@x.io", "s", "b")]
    [InlineData("a@x.io", "S", "b")]
    [InlineData("a@x.io", "s", "b ")]
    public void Changes_when_any_field_changes(string recipient, string subject, string body)
    {
        Compute(recipient, subject, body).ShouldNotBe(Compute("a@x.io", "s", "b"));
    }

    [Fact]
    public void Field_boundaries_are_unambiguous()
    {
        Compute("a@x.io", "ab", "c").ShouldNotBe(Compute("a@x.io", "a", "bc"));
    }
}
