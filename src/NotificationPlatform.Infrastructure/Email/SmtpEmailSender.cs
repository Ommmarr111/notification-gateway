using System.Diagnostics;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Text;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Infrastructure.Observability;

namespace NotificationPlatform.Infrastructure.Email;

/// <summary>
/// Sends plain-text email over SMTP with MailKit. One connection per message for Phase 1
/// (simple and failure-isolated); pooling is a later optimisation.
/// </summary>
internal sealed class SmtpEmailSender(IOptions<SmtpOptions> options, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public string ProviderName => "Smtp";

    /// <summary>
    /// Deterministic per notification: every retry carries the same Message-ID, so receiving
    /// systems can drop the duplicate if we ever send twice (at-least-once delivery).
    /// </summary>
    public static string MessageIdFor(Guid notificationId, string domain) => $"{notificationId:N}@{domain}";

    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var o = options.Value;

        using var activity = PlatformTelemetry.ActivitySource.StartActivity("smtp send", ActivityKind.Client);
        activity?.SetTag("server.address", o.Host);
        activity?.SetTag("server.port", o.Port);
        activity?.SetTag("notification.id", message.NotificationId);

        using var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(o.FromName, o.FromAddress));
        mime.Subject = message.Subject;
        mime.MessageId = MessageIdFor(message.NotificationId, o.MessageIdDomain);
        mime.Body = new TextPart(TextFormat.Plain) { Text = message.Body };

        if (!MailboxAddress.TryParse(message.To, out var to))
        {
            return EmailSendResult.Permanent("InvalidRecipient", $"'{message.To}' is not a valid mailbox.");
        }

        mime.To.Add(to);

        using var client = new SmtpClient { Timeout = (int)o.Timeout.TotalMilliseconds };
        try
        {
            await client.ConnectAsync(o.Host, o.Port, o.SecureSocketOptions, cancellationToken);
            if (!string.IsNullOrEmpty(o.Username))
            {
                await client.AuthenticateAsync(o.Username, o.Password ?? string.Empty, cancellationToken);
            }

            await client.SendAsync(mime, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var result = SmtpErrorClassifier.Classify(ex);
            activity?.SetStatus(ActivityStatusCode.Error, result.ErrorCode);
            activity?.SetTag("email.error.code", result.ErrorCode);
            logger.LogWarning(ex, "SMTP send failed: {Status} {Code}", result.Status, result.ErrorCode);
            return result;
        }

        // The server accepted the message (250). A failing QUIT must NOT turn that into a failure,
        // or we would retry and send the email twice.
        try
        {
            await client.DisconnectAsync(quit: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "SMTP disconnect failed after a successful send");
        }

        return EmailSendResult.Sent();
    }
}

internal static class SmtpErrorClassifier
{
    /// <summary>
    /// 5xx replies are permanent (the server will keep refusing); 4xx and every network /
    /// protocol / auth problem are transient (they can heal, or be fixed by an operator).
    /// </summary>
    public static EmailSendResult Classify(Exception exception) => exception switch
    {
        SmtpCommandException { StatusCode: var status } command when (int)status >= 500 =>
            EmailSendResult.Permanent(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), command.Message),
        SmtpCommandException { StatusCode: var status } command =>
            EmailSendResult.Transient(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), command.Message),
        AuthenticationException => EmailSendResult.Transient("AuthenticationFailed", exception.Message),
        SslHandshakeException => EmailSendResult.Transient("TlsHandshakeFailed", exception.Message),
        SmtpProtocolException or ProtocolException => EmailSendResult.Transient("ProtocolError", exception.Message),
        TimeoutException or OperationCanceledException => EmailSendResult.Transient("Timeout", exception.Message),
        SocketException or IOException => EmailSendResult.Transient("ConnectionFailed", exception.Message),
        _ => EmailSendResult.Transient("Unexpected", $"{exception.GetType().Name}: {exception.Message}"),
    };
}
