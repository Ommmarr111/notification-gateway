using RabbitMQ.Client;

namespace NotificationPlatform.Infrastructure.Messaging;

/// <summary>
/// Broker topology. Everything is durable; queues are quorum queues (replicated, poison-message
/// protection via x-delivery-limit, at-least-once dead-lettering).
/// <code>
///  [notifications] (topic) ──email.requested──▶ notifications.email ──(consumer)
///        ▲                                           │  reject / delivery-limit
///        │ dead-letter on TTL expiry                 ▼
///  notifications.email.retry.N ◀──[notifications.retry]   [notifications.dlx] ──▶ notifications.email.dlq
///   (per-message TTL = backoff)   (consumer publishes retries here)
///  notifications.email.deferred  (circuit open: parked for the break duration, no attempt consumed)
/// </code>
/// </summary>
/// <remarks>
/// One retry queue per attempt tier (delay doubles per tier). Delays within a tier only differ by
/// jitter, so per-message TTL head-of-line blocking is bounded by the jitter spread.
/// Expired retries are dead-lettered via the default exchange straight to the work queue, so they
/// never fan out to other subscribers of <see cref="NotificationsExchange"/>.
/// </remarks>
public static class RabbitMqTopology
{
    public const string NotificationsExchange = "notifications";
    public const string RetryExchange = "notifications.retry";
    public const string DeadLetterExchange = "notifications.dlx";

    public const string EmailRequestedRoutingKey = "email.requested";

    public const string EmailQueue = "notifications.email";
    public const string EmailDeadLetterQueue = "notifications.email.dlq";

    /// <summary>Parking queue for messages deferred while the provider circuit is open (no attempt consumed).</summary>
    public const string EmailDeferredQueue = "notifications.email.deferred";

    public static string EmailRetryQueue(int tier) => $"{EmailQueue}.retry.{tier}";

    /// <summary>Every queue this platform owns, for monitoring.</summary>
    public static IEnumerable<string> AllQueues(int retryTiers) =>
        [EmailQueue, .. Enumerable.Range(1, retryTiers).Select(EmailRetryQueue), EmailDeferredQueue, EmailDeadLetterQueue];

    public static async Task DeclareAsync(IChannel channel, int retryTiers, int deliveryLimit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retryTiers, 1);

        await channel.ExchangeDeclareAsync(NotificationsExchange, ExchangeType.Topic, durable: true, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(RetryExchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Direct, durable: true, cancellationToken: ct);

        // RabbitMQ 4 gives quorum queues a default delivery-limit of 20 and DROPS messages past it when
        // there is no DLX. Inspecting / partially replaying the DLQ requeues messages, so disable it here.
        var deadLetters = Quorum();
        deadLetters["x-delivery-limit"] = -1;
        await DeclareQueueAsync(channel, EmailDeadLetterQueue, deadLetters, ct);
        await channel.QueueBindAsync(EmailDeadLetterQueue, DeadLetterExchange, EmailDeadLetterQueue, cancellationToken: ct);

        var work = Quorum(DeadLetterExchange, EmailDeadLetterQueue);
        work["x-delivery-limit"] = deliveryLimit; // crash-looping (poison) messages end up in the DLQ
        await DeclareQueueAsync(channel, EmailQueue, work, ct);
        await channel.QueueBindAsync(EmailQueue, NotificationsExchange, EmailRequestedRoutingKey, cancellationToken: ct);

        for (var tier = 1; tier <= retryTiers; tier++)
        {
            var queue = EmailRetryQueue(tier);
            await DeclareQueueAsync(channel, queue, Quorum(deadLetterExchange: string.Empty, EmailQueue), ct);
            await channel.QueueBindAsync(queue, RetryExchange, queue, cancellationToken: ct);
        }

        await DeclareQueueAsync(channel, EmailDeferredQueue, Quorum(deadLetterExchange: string.Empty, EmailQueue), ct);
        await channel.QueueBindAsync(EmailDeferredQueue, RetryExchange, EmailDeferredQueue, cancellationToken: ct);
    }

    private static Dictionary<string, object?> Quorum(string? deadLetterExchange = null, string? deadLetterRoutingKey = null)
    {
        var args = new Dictionary<string, object?> { ["x-queue-type"] = "quorum" };
        if (deadLetterExchange is not null)
        {
            args["x-dead-letter-exchange"] = deadLetterExchange;
            args["x-dead-letter-routing-key"] = deadLetterRoutingKey;

            // Default quorum dead-lettering is at-most-once; this makes the hop to the DLQ/work queue safe.
            args["x-dead-letter-strategy"] = "at-least-once";
            args["x-overflow"] = "reject-publish";
        }

        return args;
    }

    private static Task DeclareQueueAsync(IChannel channel, string name, Dictionary<string, object?> args, CancellationToken ct) =>
        channel.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: false, arguments: args, cancellationToken: ct);
}
