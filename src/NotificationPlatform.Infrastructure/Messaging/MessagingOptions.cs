using System.ComponentModel.DataAnnotations;

namespace NotificationPlatform.Infrastructure.Messaging;

public sealed class RabbitMqOptions
{
    public const string SectionName = "Messaging:RabbitMq";

    /// <summary>AMQP URI, e.g. amqp://user:pass@localhost:5672/vhost</summary>
    [Required]
    public string ConnectionString { get; set; } = string.Empty;

    public string ClientName { get; set; } = "notification-platform";

    /// <summary>Redeliveries (crash/requeue) before the broker dead-letters a message.</summary>
    [Range(1, 1000)]
    public int DeliveryLimit { get; set; } = 10;
}

public sealed class EmailConsumerOptions
{
    public const string SectionName = "Messaging:EmailConsumer";

    /// <summary>Max unacked messages the broker pushes to this consumer.</summary>
    [Range(1, 1000)]
    public ushort PrefetchCount { get; set; } = 16;

    /// <summary>Messages processed in parallel by this instance (must be ≤ prefetch to be useful).</summary>
    [Range(1, 100)]
    public ushort Concurrency { get; set; } = 4;

    /// <summary>Delay before requeueing after an unexpected error (avoids a hot redelivery loop).</summary>
    public TimeSpan ErrorRequeueDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>On shutdown, how long in-flight messages may finish before being abandoned (redelivered).</summary>
    public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

public sealed class RetryOptions
{
    public const string SectionName = "Messaging:Retry";

    /// <summary>Delay before the first retry; doubles per attempt.</summary>
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>±fraction of random jitter, so retries of a burst don't land in lock-step.</summary>
    [Range(0.0, 1.0)]
    public double JitterFactor { get; set; } = 0.2;
}
