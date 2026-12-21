using System.Collections.Concurrent;
using NotificationPlatform.Application.Abstractions;

namespace NotificationPlatform.IntegrationTests.Infrastructure;

/// <summary>Decorates the real (EF) inbox and records every dedup decision, so tests can observe skips.</summary>
internal sealed class RecordingInbox(IInbox inner, InboxLog log) : IInbox
{
    public async Task<bool> HasProcessedAsync(Guid messageId, string consumer, CancellationToken cancellationToken)
    {
        var processed = await inner.HasProcessedAsync(messageId, consumer, cancellationToken);
        if (processed)
        {
            log.DuplicatesSkipped.Add(messageId);
        }

        return processed;
    }

    public void MarkProcessed(Guid messageId, string consumer) => inner.MarkProcessed(messageId, consumer);
}

internal sealed class InboxLog
{
    public ConcurrentBag<Guid> DuplicatesSkipped { get; } = [];
}
