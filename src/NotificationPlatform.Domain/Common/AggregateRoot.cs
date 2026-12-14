namespace NotificationPlatform.Domain.Common;

/// <summary>
/// Consistency boundary. Only aggregate roots are loaded/saved by repositories;
/// children (e.g. <c>DeliveryAttempt</c>) are only ever modified through their root.
/// </summary>
public abstract class AggregateRoot<TId> : Entity<TId>
    where TId : notnull
{
    protected AggregateRoot(TId id) : base(id) { }

    protected AggregateRoot() { }
}
