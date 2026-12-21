using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Contracts;
using NotificationPlatform.Application.Notifications.Deliver;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace NotificationPlatform.Infrastructure.Messaging;

/// <summary>
/// Consumes <see cref="EmailNotificationRequestedV1"/> and maps <see cref="DeliverEmailHandler"/>
/// outcomes to broker actions. Manual ACK only: a message is settled after its outcome is committed.
/// </summary>
/// <remarks>
/// <list type="table">
///   <item><term>Delivered / Duplicate</term><description>ACK</description></item>
///   <item><term>RetryScheduled</term><description>publish a copy to the retry tier (confirmed), then ACK</description></item>
///   <item><term>Failed / NotFound / malformed</term><description>NACK requeue:false → DLX → DLQ</description></item>
///   <item><term>Unexpected exception</term><description>NACK requeue:true after a delay; x-delivery-limit dead-letters poison messages</description></item>
/// </list>
/// </remarks>
internal sealed class EmailNotificationConsumer(
    IServiceScopeFactory scopeFactory,
    RabbitMqConnection rabbit,
    IOptions<EmailConsumerOptions> consumerOptions,
    IOptions<RetryOptions> retryOptions,
    TimeProvider timeProvider,
    ILogger<EmailNotificationConsumer> logger) : BackgroundService
{
    private const string AttemptHeader = "x-notification-attempt";

    private readonly EmailConsumerOptions _options = consumerOptions.Value;
    private readonly RetryOptions _retry = retryOptions.Value;

    // Cancelled only after the drain timeout, so in-flight messages can finish on a graceful stop.
    private readonly CancellationTokenSource _abandon = new();
    private int _inFlight;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeUntilStoppedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Email consumer failed; restarting in 5s");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), timeProvider, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task ConsumeUntilStoppedAsync(CancellationToken stoppingToken)
    {
        var connection = await rabbit.GetConnectionAsync(stoppingToken);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: false,
                publisherConfirmationTrackingEnabled: false,
                consumerDispatchConcurrency: _options.Concurrency),
            stoppingToken);

        // Separate channel for retry publishes, so awaiting confirms never interferes with deliveries.
        await using var retryChannel = await rabbit.CreateConfirmingChannelAsync(stoppingToken);

        await channel.BasicQosAsync(prefetchSize: 0, _options.PrefetchCount, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => OnMessageAsync(channel, retryChannel, delivery);

        var consumerTag = await channel.BasicConsumeAsync(
            RabbitMqTopology.EmailQueue, autoAck: false, consumer, stoppingToken);
        logger.LogInformation(
            "Consuming {Queue} (prefetch {Prefetch}, concurrency {Concurrency})",
            RabbitMqTopology.EmailQueue, _options.PrefetchCount, _options.Concurrency);

        try
        {
            // Connection-level failures are healed by automatic recovery; a channel closed by the
            // broker while the connection is fine (channel-level error) is not, so rebuild it.
            while (!(channel.IsClosed && connection.IsOpen))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, stoppingToken);
            }

            logger.LogWarning("Consumer channel closed: {Reason}; recreating", channel.CloseReason);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await DrainAsync(channel, consumerTag);
            throw;
        }
    }

    /// <summary>Stop receiving, let in-flight messages finish (bounded), then abandon the rest.</summary>
    private async Task DrainAsync(IChannel channel, string consumerTag)
    {
        try
        {
            if (channel.IsOpen)
            {
                await channel.BasicCancelAsync(consumerTag);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Cancelling consumer failed");
        }

        var deadline = timeProvider.GetUtcNow() + _options.DrainTimeout;
        while (Volatile.Read(ref _inFlight) > 0 && timeProvider.GetUtcNow() < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider);
        }

        // Unacked messages are redelivered by the broker once the channel closes.
        await _abandon.CancelAsync();
    }

    private async Task OnMessageAsync(IChannel channel, IChannel retryChannel, BasicDeliverEventArgs delivery)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            await ProcessAsync(channel, retryChannel, delivery, _abandon.Token);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private async Task ProcessAsync(
        IChannel channel, IChannel retryChannel, BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        // The body buffer is only valid during this callback.
        var body = delivery.Body.ToArray();

        if (!TryParse(delivery.BasicProperties, body, out var messageId, out var message))
        {
            logger.LogError(
                "Malformed message {MessageId} (type {Type}); dead-lettering",
                delivery.BasicProperties.MessageId, delivery.BasicProperties.Type);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, CancellationToken.None);
            return;
        }

        using var _ = logger.BeginScope(new Dictionary<string, object>
        {
            ["MessageId"] = messageId,
            ["NotificationId"] = message.NotificationId,
        });

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<DeliverEmailHandler>();
            var result = await handler.HandleAsync(new DeliverEmailCommand(messageId, message.NotificationId), ct);

            switch (result.Outcome)
            {
                case DeliverEmailOutcome.Delivered:
                case DeliverEmailOutcome.Duplicate:
                    logger.LogInformation("Email {Outcome} (attempt {Attempt})", result.Outcome, result.AttemptNumber);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
                    break;

                case DeliverEmailOutcome.RetryScheduled:
                    var delay = await PublishRetryAsync(retryChannel, delivery.BasicProperties, body, result.AttemptNumber, ct);
                    logger.LogWarning(
                        "Attempt {Attempt} failed transiently ({Error}); retrying in {Delay}",
                        result.AttemptNumber, result.Error, delay);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
                    break;

                case DeliverEmailOutcome.Failed:
                case DeliverEmailOutcome.NotFound:
                    logger.LogError(
                        "Email {Outcome} after attempt {Attempt} ({Error}); dead-lettering",
                        result.Outcome, result.AttemptNumber, result.Error);
                    await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, CancellationToken.None);
                    break;

                default:
                    throw new InvalidOperationException($"Unhandled outcome {result.Outcome}.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Abandoned during shutdown: leave unacked, the broker redelivers it.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error processing message; requeueing");
            try
            {
                await Task.Delay(_options.ErrorRequeueDelay, timeProvider, ct);
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, CancellationToken.None);
            }
            catch (Exception nackError)
            {
                logger.LogDebug(nackError, "Requeue failed; the broker will redeliver when the channel closes");
            }
        }
    }

    private async Task<TimeSpan> PublishRetryAsync(
        IChannel retryChannel, IReadOnlyBasicProperties original, byte[] body, int attemptNumber, CancellationToken ct)
    {
        var tier = Math.Min(attemptNumber, rabbit.RetryTiers);
        var delay = RetryBackoff.Compute(tier, _retry, Random.Shared);

        var properties = new BasicProperties
        {
            MessageId = original.MessageId, // same id: the inbox must see the retry as the SAME message
            Type = original.Type,
            ContentType = original.ContentType,
            DeliveryMode = DeliveryModes.Persistent,
            Timestamp = original.Timestamp,
            Expiration = ((long)delay.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
            // Copy application headers only: broker-owned x-death history must not be replayed.
            Headers = original.Headers?
                .Where(h => !h.Key.StartsWith("x-", StringComparison.Ordinal))
                .ToDictionary(h => h.Key, h => h.Value) ?? [],
        };
        properties.Headers[AttemptHeader] = attemptNumber;

        var queue = RabbitMqTopology.EmailRetryQueue(tier);
        await retryChannel.BasicPublishAsync(
            RabbitMqTopology.RetryExchange, queue, mandatory: true, properties, body, ct);

        return delay;
    }

    private static bool TryParse(
        IReadOnlyBasicProperties properties,
        byte[] body,
        out Guid messageId,
        out EmailNotificationRequestedV1 message)
    {
        message = null!;
        if (!Guid.TryParse(properties.MessageId, out messageId)
            || (properties.Type is { } type && type != EmailNotificationRequestedV1.MessageType))
        {
            return false;
        }

        try
        {
            var parsed = MessageSerializer.Deserialize<EmailNotificationRequestedV1>(body);
            if (parsed is null || parsed.NotificationId == Guid.Empty)
            {
                return false;
            }

            message = parsed;
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    public override void Dispose()
    {
        _abandon.Dispose();
        base.Dispose();
    }
}
