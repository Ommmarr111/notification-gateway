namespace NotificationPlatform.Application.Abstractions;

public interface IUnitOfWork
{
    /// <summary>Atomically commits every pending change (aggregates, outbox, inbox).</summary>
    /// <exception cref="UniqueConstraintViolationException">A unique constraint rejected the write.</exception>
    /// <exception cref="ConcurrencyConflictException">An optimistic concurrency check failed.</exception>
    Task SaveChangesAsync(CancellationToken cancellationToken);
}
