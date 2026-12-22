using System.Net.Sockets;
using MailKit.Net.Smtp;
using MailKit.Security;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Infrastructure.Email;

namespace NotificationPlatform.Infrastructure.UnitTests;

public sealed class SmtpErrorClassifierTests
{
    [Theory]
    // About one email: never the provider's health.
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 450, EmailSendStatus.TransientFailure, false)] // greylisting
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 452, EmailSendStatus.TransientFailure, false)] // mailbox full
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, EmailSendStatus.PermanentFailure, false)] // unknown user
    [InlineData(SmtpErrorCode.MessageNotAccepted, 451, EmailSendStatus.TransientFailure, false)]
    [InlineData(SmtpErrorCode.MessageNotAccepted, 554, EmailSendStatus.PermanentFailure, false)] // content rejected
    // Would hit every email.
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 421, EmailSendStatus.TransientFailure, true)]
    [InlineData(SmtpErrorCode.UnexpectedStatusCode, 421, EmailSendStatus.TransientFailure, true)]
    [InlineData(SmtpErrorCode.UnexpectedStatusCode, 530, EmailSendStatus.PermanentFailure, true)] // auth required
    [InlineData(SmtpErrorCode.SenderNotAccepted, 550, EmailSendStatus.PermanentFailure, true)] // our sender is blocked
    public void Smtp_replies_separate_provider_failures_from_rejections_of_one_email(
        SmtpErrorCode refused, int status, EmailSendStatus expectedStatus, bool expectedProviderFailure)
    {
        var result = SmtpErrorClassifier.Classify(new SmtpCommandException(refused, (SmtpStatusCode)status, "nope"));

        result.Status.ShouldBe(expectedStatus);
        result.IsProviderFailure.ShouldBe(expectedProviderFailure);
    }

    public static TheoryData<Exception> ProviderExceptions =>
    [
        new SocketException(),
        new IOException(),
        new TimeoutException(),
        new SmtpProtocolException(),
        new AuthenticationException(),
    ];

    [Theory]
    [MemberData(nameof(ProviderExceptions), DisableDiscoveryEnumeration = true)]
    public void Connection_level_errors_are_transient_provider_failures(Exception exception)
    {
        var result = SmtpErrorClassifier.Classify(exception);

        result.Status.ShouldBe(EmailSendStatus.TransientFailure);
        result.IsProviderFailure.ShouldBeTrue();
    }

    [Fact]
    public void Unknown_errors_are_retried_but_not_blamed_on_the_provider()
    {
        // e.g. MailKit: this address needs SMTPUTF8, which the server doesn't support.
        var result = SmtpErrorClassifier.Classify(new NotSupportedException());

        result.Status.ShouldBe(EmailSendStatus.TransientFailure);
        result.IsProviderFailure.ShouldBeFalse();
    }
}
