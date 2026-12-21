using NotificationPlatform.Application.Contracts;

namespace NotificationPlatform.Application.Abstractions;

/// <summary>
/// Transactional outbox. Enqueued messages are persisted by the SAME
/// <see cref="IUnitOfWork.SaveChangesAsync"/> call as the aggregate change that caused them,
/// so "state changed" and "message will be published" can never disagree.
/// Where the message is routed (exchange, routing key) is an infrastructure concern.
/// </summary>
public interface IOutbox
{
    /// <returns>The message id (becomes the broker message-id; stable across redeliveries).</returns>
    Guid Enqueue<TMessage>(TMessage message)
        where TMessage : class, IIntegrationMessage;
}
