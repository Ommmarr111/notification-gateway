using System.Collections.Concurrent;
using NotificationPlatform.Application.Abstractions;

namespace NotificationPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// Stand-in for SMTP whose behaviour is chosen by the recipient's domain, so tests running in
/// parallel against one shared host can each script their own scenario.
/// </summary>
internal sealed class ScriptedEmailSender : IEmailSender
{
    public const string PermanentFailureDomain = "permanent.test";
    public const string FailsOnceDomain = "flaky.test";
    public const string AlwaysTransientDomain = "down.test";

    private readonly ConcurrentDictionary<Guid, int> _calls = new();

    public string ProviderName => "Scripted";

    public int CallsFor(Guid notificationId) => _calls.GetValueOrDefault(notificationId);

    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var call = _calls.AddOrUpdate(message.NotificationId, 1, (_, n) => n + 1);
        var domain = message.To[(message.To.IndexOf('@') + 1)..];

        var result = domain switch
        {
            PermanentFailureDomain => EmailSendResult.Permanent("550", "Mailbox unavailable"),
            AlwaysTransientDomain => EmailSendResult.Transient("421", "Service not available"),
            FailsOnceDomain when call == 1 => EmailSendResult.Transient("451", "Try again later"),
            _ => EmailSendResult.Sent(),
        };

        return Task.FromResult(result);
    }
}
