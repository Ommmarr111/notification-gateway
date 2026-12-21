namespace NotificationPlatform.Infrastructure.Persistence;

/// <summary>Inbox row: "consumer X has finished processing message Y".</summary>
public sealed class ProcessedMessage
{
    public const int MaxConsumerLength = 100;

    public Guid MessageId { get; init; }

    public required string Consumer { get; init; }

    public DateTimeOffset ProcessedAt { get; init; }
}
