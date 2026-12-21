using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Notifications.Deliver;
using NotificationPlatform.Infrastructure.Observability;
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
///   <item><term>Deferred</term><description>publish a copy to the deferral queue (circuit open), then ACK</description></item>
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
        var properties = delivery.BasicProperties;

        // Continue the trace that started at POST /api/notifications (parent = the outbox publish span).
        using var activity = PlatformTelemetry.ActivitySource.StartActivity(
            $"{RabbitMqTopology.EmailQueue} process", ActivityKind.Consumer, TraceContext.Extract(properties.Headers));
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.operation.type", "process");
        activity?.SetTag("messaging.destination.name", RabbitMqTopology.EmailQueue);
        activity?.SetTag("messaging.message.id", properties.MessageId);
        activity?.SetTag("messaging.rabbitmq.redelivered", delivery.Redelivered);

        if (!EmailRequestedEnvelope.TryParse(properties, body, out var messageId, out var message))
        {
            logger.LogError(
                "Malformed message {MessageId} (type {Type}); dead-lettering", properties.MessageId, properties.Type);
            Record(activity, "malformed");
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, CancellationToken.None);
            return;
        }

        activity?.SetTag("notification.id", message.NotificationId);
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
            activity?.SetTag("notification.attempt", result.AttemptNumber);

            switch (result.Outcome)
            {
                case DeliverEmailOutcome.Delivered:
                case DeliverEmailOutcome.Duplicate:
                    logger.LogInformation("Email {Outcome} (attempt {Attempt})", result.Outcome, result.AttemptNumber);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
                    break;

                case DeliverEmailOutcome.RetryScheduled:
                    var tier = Math.Min(result.AttemptNumber, rabbit.RetryTiers);
                    var delay = RetryBackoff.Compute(tier, _retry, Random.Shared);
                    await RepublishDelayedAsync(
                        retryChannel, RabbitMqTopology.EmailRetryQueue(tier), properties, body, delay, result.AttemptNumber, ct);
                    logger.LogWarning(
                        "Attempt {Attempt} failed transiently ({Error}); retrying in {Delay}",
                        result.AttemptNumber, result.Error, delay);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
                    break;

                case DeliverEmailOutcome.Deferred:
                    // Provider circuit open: park the message, no attempt consumed. Small jitter so a
                    // backlog doesn't hit the provider in one wave when the circuit half-opens.
                    var deferral = result.RetryAfter * (1 + (Random.Shared.NextDouble() * _retry.JitterFactor));
                    await RepublishDelayedAsync(
                        retryChannel, RabbitMqTopology.EmailDeferredQueue, properties, body, deferral, result.AttemptNumber, ct);
                    logger.LogWarning("Delivery deferred for {Delay}: {Reason}", deferral, result.Error);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
                    break;

                case DeliverEmailOutcome.Failed:
                case DeliverEmailOutcome.NotFound:
                    logger.LogError(
                        "Email {Outcome} after attempt {Attempt} ({Error}); dead-lettering",
                        result.Outcome, result.AttemptNumber, result.Error);
                    activity?.SetStatus(ActivityStatusCode.Error, result.Error);
                    await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, CancellationToken.None);
                    break;

                default:
                    throw new InvalidOperationException($"Unhandled outcome {result.Outcome}.");
            }

            Record(activity, OutcomeTag(result.Outcome));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Abandoned during shutdown: leave unacked, the broker redelivers it.
            Record(activity, "abandoned");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error processing message; requeueing");
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            Record(activity, "error");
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

    private static void Record(Activity? activity, string outcome)
    {
        activity?.SetTag("notification.delivery.outcome", outcome);
        PlatformTelemetry.Deliveries.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    }

    private static string OutcomeTag(DeliverEmailOutcome outcome) => outcome switch
    {
        DeliverEmailOutcome.Delivered => "delivered",
        DeliverEmailOutcome.RetryScheduled => "retry_scheduled",
        DeliverEmailOutcome.Deferred => "deferred",
        DeliverEmailOutcome.Failed => "failed",
        DeliverEmailOutcome.Duplicate => "duplicate",
        DeliverEmailOutcome.NotFound => "not_found",
        _ => "unknown",
    };

    /// <summary>
    /// Publishes a copy (SAME message-id, so the inbox treats it as the same message) to a delay
    /// queue whose TTL expiry dead-letters it back to the work queue. Confirmed before the original is ACKed.
    /// </summary>
    private static async Task RepublishDelayedAsync(
        IChannel retryChannel,
        string queue,
        IReadOnlyBasicProperties original,
        byte[] body,
        TimeSpan delay,
        int attemptNumber,
        CancellationToken ct)
    {
        var headers = EmailRequestedEnvelope.ApplicationHeaders(original);
        foreach (var (key, value) in TraceContext.Capture())
        {
            headers[key] = value; // the retry continues the current trace
        }

        headers[AttemptHeader] = attemptNumber;

        var properties = new BasicProperties
        {
            MessageId = original.MessageId,
            Type = original.Type,
            ContentType = original.ContentType,
            DeliveryMode = DeliveryModes.Persistent,
            Timestamp = original.Timestamp,
            Expiration = ((long)Math.Max(1, delay.TotalMilliseconds)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Headers = headers,
        };

        await retryChannel.BasicPublishAsync(RabbitMqTopology.RetryExchange, queue, mandatory: true, properties, body, ct);
    }

    public override void Dispose()
    {
        _abandon.Dispose();
        base.Dispose();
    }
}
