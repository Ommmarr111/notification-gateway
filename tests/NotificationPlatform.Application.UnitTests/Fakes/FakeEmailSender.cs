using NotificationPlatform.Application.Abstractions;

namespace NotificationPlatform.Application.UnitTests.Fakes;

internal sealed class FakeEmailSender : IEmailSender
{
    private readonly Queue<EmailSendResult> _results = new();

    public string ProviderName => "Fake";

    public List<EmailMessage> Sent { get; } = [];

    public FakeEmailSender Returns(params EmailSendResult[] results)
    {
        foreach (var result in results)
        {
            _results.Enqueue(result);
        }

        return this;
    }

    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        Sent.Add(message);
        return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : EmailSendResult.Sent());
    }
}
