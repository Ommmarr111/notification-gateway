using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationPlatform.Infrastructure.Messaging;
using NotificationPlatform.Infrastructure.Observability;
using NotificationPlatform.Infrastructure.Persistence;
using RabbitMQ.Client;

namespace NotificationPlatform.Infrastructure.Outbox;

/// <summary>
/// Publishes outbox rows to RabbitMQ.
/// </summary>
/// <remarks>
/// Per batch, in ONE database transaction:
///  1. Claim up to <see cref="OutboxOptions.BatchSize"/> due rows with <c>FOR UPDATE SKIP LOCKED</c>
///     (several dispatcher instances can run; each gets a disjoint batch, nobody blocks).
///  2. Publish them CONCURRENTLY on a confirm-tracking channel: each publish completes when the broker
///     confirms it, so the batch costs ~one round-trip instead of N. A single deadline
///     (<see cref="OutboxOptions.PublishTimeout"/>) bounds the whole batch, so the row locks are held
///     for a bounded time.
///  3. Mark confirmed rows processed; push failed rows into the future with backoff. Commit.
/// A crash after publish but before commit re-publishes those rows later: delivery is
/// at-least-once by design and consumers de-duplicate on message-id.
/// </remarks>
internal sealed class OutboxDispatcher(
    IServiceScopeFactory scopeFactory,
    RabbitMqConnection rabbit,
    IOptions<OutboxOptions> options,
    TimeProvider timeProvider,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    private readonly OutboxOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var channel = await rabbit.CreateConfirmingChannelAsync(stoppingToken);

                // Leave the inner loop if the channel dies (e.g. closed by the broker): it gets recreated.
                while (!stoppingToken.IsCancellationRequested && channel.IsOpen)
                {
                    var claimed = await DispatchBatchAsync(channel, stoppingToken);
                    if (claimed < _options.BatchSize)
                    {
                        await Task.Delay(_options.PollingInterval, timeProvider, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox dispatch failed; retrying in {Delay}", _options.ErrorBackoff);
                try
                {
                    await Task.Delay(_options.ErrorBackoff, timeProvider, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <returns>Number of rows claimed (a full batch means "there is probably more, don't sleep").</returns>
    internal async Task<int> DispatchBatchAsync(IChannel channel, CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(stoppingToken);

        var now = timeProvider.GetUtcNow();
        var batch = await db.OutboxMessages
            .FromSql($"""
                SELECT * FROM outbox_messages
                WHERE processed_at IS NULL AND available_at <= {now}
                ORDER BY available_at, id
                LIMIT {_options.BatchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(stoppingToken);

        if (batch.Count == 0)
        {
            return 0;
        }

        string?[] errors;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            deadline.CancelAfter(_options.PublishTimeout);
            errors = await Task.WhenAll(batch.Select(m => PublishAsync(channel, m, deadline.Token, stoppingToken)));
        }

        var completedAt = timeProvider.GetUtcNow();
        for (var i = 0; i < batch.Count; i++)
        {
            if (errors[i] is { } error)
            {
                batch[i].MarkPublishFailed(error, completedAt, _options.MaxPublishBackoff);
            }
            else
            {
                batch[i].MarkPublished(completedAt);
            }
        }

        await db.SaveChangesAsync(stoppingToken);
        await transaction.CommitAsync(stoppingToken);

        var failed = errors.Count(e => e is not null);
        if (failed > 0)
        {
            logger.LogWarning(
                "Outbox batch: {Published} published, {Failed} failed (first error: {Error})",
                batch.Count - failed, failed, errors.First(e => e is not null));
        }
        else
        {
            logger.LogDebug("Outbox batch: {Published} published", batch.Count);
        }

        return batch.Count;
    }

    /// <returns><see langword="null"/> on a confirmed publish, otherwise the error text.</returns>
    private async Task<string?> PublishAsync(
        IChannel channel, OutboxMessage message, CancellationToken deadline, CancellationToken stoppingToken)
    {
        // Continue the trace of the request that wrote this row (parent = its traceparent).
        var stored = string.IsNullOrEmpty(message.Headers)
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(message.Headers);
        using var activity = PlatformTelemetry.ActivitySource.StartActivity(
            $"{message.Exchange} publish", ActivityKind.Producer, TraceContext.Extract(stored));
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.operation.type", "send");
        activity?.SetTag("messaging.destination.name", message.Exchange);
        activity?.SetTag("messaging.rabbitmq.destination.routing_key", message.RoutingKey);
        activity?.SetTag("messaging.message.id", message.Id);

        try
        {
            // The consumer's parent becomes THIS publish span (or, when nobody is tracing, the stored context).
            var headers = activity is not null ? TraceContext.Capture(activity) : stored ?? [];
            var properties = new BasicProperties
            {
                MessageId = message.Id.ToString(),
                Type = message.MessageType,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent,
                Timestamp = new AmqpTimestamp(message.OccurredAt.ToUnixTimeSeconds()),
                Headers = headers.Count == 0 ? null : headers.ToDictionary(h => h.Key, h => (object?)h.Value),
            };

            // mandatory: an unroutable message (missing binding) is a FAILURE, not a silent drop.
            await channel.BasicPublishAsync(
                message.Exchange,
                message.RoutingKey,
                mandatory: true,
                properties,
                Encoding.UTF8.GetBytes(message.Payload),
                deadline);

            PlatformTelemetry.OutboxPublished.Add(1, new KeyValuePair<string, object?>("outcome", "published"));
            PlatformTelemetry.OutboxLag.Record((timeProvider.GetUtcNow() - message.OccurredAt).TotalMilliseconds);
            return null;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw; // shutting down: abandon the batch (transaction rolls back, rows stay pending)
        }
        catch (Exception ex)
        {
            var error = ex is OperationCanceledException
                ? $"Publish not confirmed within {_options.PublishTimeout.TotalSeconds:0.#}s batch timeout."
                : $"{ex.GetType().Name}: {ex.Message}";

            logger.LogDebug(ex, "Publishing outbox message {MessageId} failed", message.Id);
            activity?.SetStatus(ActivityStatusCode.Error, error);
            PlatformTelemetry.OutboxPublished.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));
            return error;
        }
    }
}
