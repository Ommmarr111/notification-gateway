using Microsoft.EntityFrameworkCore;
using NotificationPlatform.Application.Abstractions;

namespace NotificationPlatform.Infrastructure.Persistence;

internal sealed class EfInbox(NotificationDbContext db, TimeProvider timeProvider) : IInbox
{
    public Task<bool> HasProcessedAsync(Guid messageId, string consumer, CancellationToken cancellationToken) =>
        db.ProcessedMessages.AnyAsync(m => m.MessageId == messageId && m.Consumer == consumer, cancellationToken);

    /// <remarks>
    /// The PK (message_id, consumer) is the real guard: if two redeliveries race past
    /// <see cref="HasProcessedAsync"/>, the second INSERT fails and its whole transaction rolls back.
    /// </remarks>
    public void MarkProcessed(Guid messageId, string consumer) =>
        db.ProcessedMessages.Add(new ProcessedMessage
        {
            MessageId = messageId,
            Consumer = consumer,
            ProcessedAt = timeProvider.GetUtcNow(),
        });
}
