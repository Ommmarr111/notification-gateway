namespace NotificationPlatform.Domain.Notifications.ValueObjects;

/// <summary>
/// The facts about one execution of a delivery: which broker message triggered it,
/// which provider handled it, and when it ran. Independent of the outcome.
/// </summary>
public sealed record AttemptExecution
{
    public const int MaxProviderLength = 50;

    private AttemptExecution(Guid messageId, string provider, DateTimeOffset startedAt, DateTimeOffset completedAt)
    {
        MessageId = messageId;
        Provider = provider;
        StartedAt = startedAt;
        CompletedAt = completedAt;
    }

    /// <summary>AMQP message-id. Deliberately identical across retries of the same outbox message.</summary>
    public Guid MessageId { get; }

    public string Provider { get; }

    public DateTimeOffset StartedAt { get; }

    public DateTimeOffset CompletedAt { get; }

    public TimeSpan Duration => CompletedAt - StartedAt;

    public static AttemptExecution Create(Guid messageId, string provider, DateTimeOffset startedAt, DateTimeOffset completedAt)
    {
        // All programming errors: these values come from our own consumer, never from users.
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("Message id must not be empty.", nameof(messageId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(provider.Length, MaxProviderLength, nameof(provider));

        if (completedAt < startedAt)
        {
            throw new ArgumentException("An attempt cannot complete before it starts.", nameof(completedAt));
        }

        // Npgsql only accepts offset-zero DateTimeOffset for timestamptz: normalize at the boundary.
        return new AttemptExecution(messageId, provider, startedAt.ToUniversalTime(), completedAt.ToUniversalTime());
    }
}
