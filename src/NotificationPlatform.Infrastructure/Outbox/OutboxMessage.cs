namespace NotificationPlatform.Infrastructure.Outbox;

/// <summary>A message waiting to be published. Written in the same transaction as the business change.</summary>
public sealed class OutboxMessage
{
    public const int MaxLastErrorLength = 2000;

    /// <summary>UUIDv7. Becomes the AMQP message-id, so it is stable across re-publishes.</summary>
    public Guid Id { get; init; }

    public required string MessageType { get; init; }

    public required string Exchange { get; init; }

    public required string RoutingKey { get; init; }

    /// <summary>JSON (stored as jsonb).</summary>
    public required string Payload { get; init; }

    /// <summary>JSON object of string headers (Phase 2: W3C traceparent).</summary>
    public string? Headers { get; init; }

    public DateTimeOffset OccurredAt { get; init; }

    /// <summary>Not published before this instant; pushed forward (backoff) after a failed publish.</summary>
    public DateTimeOffset AvailableAt { get; set; }

    public DateTimeOffset? ProcessedAt { get; set; }

    public int PublishAttempts { get; set; }

    public string? LastError { get; set; }

    public void MarkPublished(DateTimeOffset now) => ProcessedAt = now;

    public void MarkPublishFailed(string error, DateTimeOffset now, TimeSpan maxBackoff)
    {
        PublishAttempts++;
        LastError = error.Length > MaxLastErrorLength ? error[..MaxLastErrorLength] : error;

        // 1s, 2s, 4s, ... capped: a broker outage must not turn into a hot loop on the same rows.
        var backoff = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(PublishAttempts - 1, 20)));
        AvailableAt = now + (backoff < maxBackoff ? backoff : maxBackoff);
    }
}
