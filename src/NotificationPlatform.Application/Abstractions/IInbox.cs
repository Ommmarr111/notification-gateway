namespace NotificationPlatform.Application.Abstractions;

/// <summary>
/// Consumer-side idempotency (the "inbox"). A message is marked processed in the same
/// <see cref="IUnitOfWork.SaveChangesAsync"/> as the state change it caused, so a redelivery
/// after a lost ACK is recognised and skipped.
/// </summary>
public interface IInbox
{
    Task<bool> HasProcessedAsync(Guid messageId, string consumer, CancellationToken cancellationToken);

    void MarkProcessed(Guid messageId, string consumer);
}
