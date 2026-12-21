using System.Net.Http.Json;
using System.Net.Sockets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Infrastructure.Email;

namespace NotificationPlatform.IntegrationTests;

/// <summary>The real MailKit sender against a real Mailpit SMTP server.</summary>
public sealed class SmtpEmailSenderTests : IAsyncLifetime
{
    private const ushort SmtpPort = 1025;
    private const ushort HttpPort = 8025;

    private readonly IContainer _mailpit = new ContainerBuilder("axllent/mailpit:v1.27")
        .WithPortBinding(SmtpPort, assignRandomHostPort: true)
        .WithPortBinding(HttpPort, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(HttpPort).ForPath("/readyz")))
        .Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _mailpit.StartAsync(Ct);

    public async ValueTask DisposeAsync() => await _mailpit.DisposeAsync();

    private SmtpEmailSender CreateSender(int? port = null) => new(
        Options.Create(new SmtpOptions
        {
            Host = _mailpit.Hostname,
            Port = port ?? _mailpit.GetMappedPublicPort(SmtpPort),
            MessageIdDomain = "tests.local",
            Timeout = TimeSpan.FromSeconds(5),
        }),
        NullLogger<SmtpEmailSender>.Instance);

    [Fact]
    public async Task Sends_to_mailpit_with_a_deterministic_message_id()
    {
        var notificationId = Guid.CreateVersion7();
        var message = new EmailMessage(notificationId, "jane@example.com", "Welcome", "Hello Jane");
        var sender = CreateSender();

        (await sender.SendAsync(message, Ct)).ShouldBe(EmailSendResult.Sent());
        (await sender.SendAsync(message, Ct)).ShouldBe(EmailSendResult.Sent()); // a retry

        using var http = new HttpClient { BaseAddress = new Uri($"http://{_mailpit.Hostname}:{_mailpit.GetMappedPublicPort(HttpPort)}") };
        var inbox = await http.GetFromJsonAsync<MailpitMessages>("/api/v1/messages", Ct);

        inbox!.Messages.Count.ShouldBe(2);
        inbox.Messages.ShouldAllBe(m => m.MessageID == $"{notificationId:N}@tests.local");
        inbox.Messages.ShouldAllBe(m => m.Subject == "Welcome");
    }

    [Fact]
    public async Task Unreachable_server_is_a_transient_failure()
    {
        // Port 1 on the docker host: nothing listens there.
        var result = await CreateSender(port: 1).SendAsync(
            new EmailMessage(Guid.CreateVersion7(), "jane@example.com", "s", "b"), Ct);

        result.Status.ShouldBe(EmailSendStatus.TransientFailure);
    }

    [Theory]
    [InlineData(SmtpStatusCode.MailboxUnavailable, EmailSendStatus.PermanentFailure, "550")]
    [InlineData(SmtpStatusCode.TransactionFailed, EmailSendStatus.PermanentFailure, "554")]
    [InlineData(SmtpStatusCode.MailboxBusy, EmailSendStatus.TransientFailure, "450")]
    [InlineData(SmtpStatusCode.ServiceNotAvailable, EmailSendStatus.TransientFailure, "421")]
    public void Smtp_replies_are_classified_by_status_class(SmtpStatusCode status, EmailSendStatus expected, string code)
    {
        var result = SmtpErrorClassifier.Classify(new SmtpCommandException(SmtpErrorCode.RecipientNotAccepted, status, "nope"));

        result.Status.ShouldBe(expected);
        result.ErrorCode.ShouldBe(code);
    }

    [Fact]
    public void Network_errors_are_transient()
    {
        SmtpErrorClassifier.Classify(new SocketException()).Status.ShouldBe(EmailSendStatus.TransientFailure);
        SmtpErrorClassifier.Classify(new TimeoutException()).Status.ShouldBe(EmailSendStatus.TransientFailure);
    }

    private sealed record MailpitMessages(List<MailpitMessage> Messages);

    private sealed record MailpitMessage(string MessageID, string Subject);
}
