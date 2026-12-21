using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NotificationPlatform.Application.Contracts;
using NotificationPlatform.Application.Notifications.Replay;
using NotificationPlatform.Infrastructure.Messaging;
using NotificationPlatform.Infrastructure.Observability;
using RabbitMQ.Client;

namespace NotificationPlatform.Infrastructure.Admin;

public sealed record QueueStats(string Name, uint Messages, uint Consumers);

public sealed record QueueOverview(IReadOnlyList<QueueStats> Queues, uint DeadLetters);

public sealed record DeadLetterReplayReport(
    int Inspected,
    int Replayed,
    int Discarded,
    int Kept,
    IReadOnlyList<DeadLetterReplayItem> Items);

/// <param name="Result">replayed | discarded (already delivered) | kept (not replayable / unknown / error).</param>
public sealed record DeadLetterReplayItem(string? MessageId, Guid? NotificationId, string Result, string Reason, string? NewMessageId);

/// <summary>Operational views and actions on the broker (admin endpoints).</summary>
public sealed class QueueAdministration(
    RabbitMqConnection rabbit,
    IServiceScopeFactory scopeFactory,
    ILogger<QueueAdministration> logger)
{
    public const int MaxReplayLimit = 1000;

    /// <summary>Ready-message counts (unacked in-flight messages are not included) and consumer counts.</summary>
    public async Task<QueueOverview> GetOverviewAsync(CancellationToken ct)
    {
        await using var channel = await rabbit.CreateConfirmingChannelAsync(ct);
        var queues = new List<QueueStats>();
        foreach (var name in RabbitMqTopology.AllQueues(rabbit.RetryTiers))
        {
            var ok = await channel.QueueDeclarePassiveAsync(name, ct);
            queues.Add(new QueueStats(name, ok.MessageCount, ok.ConsumerCount));
        }

        return new QueueOverview(queues, queues.Single(q => q.Name == RabbitMqTopology.EmailDeadLetterQueue).Messages);
    }

    /// <summary>
    /// Moves up to <paramref name="limit"/> dead letters back to the work queue — SAFELY:
    /// <list type="bullet">
    ///   <item>Already-delivered notifications: the dead letter is discarded, never re-sent.</item>
    ///   <item>Permanent failures, unknown notifications, malformed messages: kept in the DLQ.</item>
    ///   <item>Transient-exhausted failures: the notification is reopened (committed) first, then a
    ///         new message is published (confirmed), and only then is the dead letter ACKed.</item>
    /// </list>
    /// The replay message-id is DERIVED from (dead-letter id, attempt count), so if this process crashes
    /// after publishing but before the ACK, a second replay produces the SAME id and the consumer's
    /// inbox drops the duplicate: replays are idempotent.
    /// </summary>
    public async Task<DeadLetterReplayReport> ReplayDeadLettersAsync(int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, MaxReplayLimit);
        using var activity = PlatformTelemetry.ActivitySource.StartActivity("dlq replay");
        activity?.SetTag("dlq.limit", limit);

        var connection = await rabbit.GetConnectionAsync(ct);
        await using var source = await connection.CreateChannelAsync(cancellationToken: ct);
        await using var target = await rabbit.CreateConfirmingChannelAsync(ct);

        var items = new List<DeadLetterReplayItem>();
        var keep = new List<ulong>();
        try
        {
            // Unacked messages are not handed out again on this channel, so each dead letter is seen once.
            while (items.Count < limit
                && await source.BasicGetAsync(RabbitMqTopology.EmailDeadLetterQueue, autoAck: false, ct) is { } deadLetter)
            {
                var item = await ReplayOneAsync(target, deadLetter, ct);
                items.Add(item);

                if (item.Result == "kept")
                {
                    keep.Add(deadLetter.DeliveryTag);
                }
                else
                {
                    await source.BasicAckAsync(deadLetter.DeliveryTag, multiple: false, ct);
                }

                PlatformTelemetry.DeadLettersReplayed.Add(1, new KeyValuePair<string, object?>("result", item.Result));
            }
        }
        finally
        {
            foreach (var tag in keep)
            {
                await source.BasicNackAsync(tag, multiple: false, requeue: true, CancellationToken.None);
            }
        }

        var report = new DeadLetterReplayReport(
            items.Count,
            items.Count(i => i.Result == "replayed"),
            items.Count(i => i.Result == "discarded"),
            items.Count(i => i.Result == "kept"),
            items);
        logger.LogInformation(
            "DLQ replay: {Inspected} inspected, {Replayed} replayed, {Discarded} discarded, {Kept} kept",
            report.Inspected, report.Replayed, report.Discarded, report.Kept);
        return report;
    }

    private async Task<DeadLetterReplayItem> ReplayOneAsync(IChannel target, BasicGetResult deadLetter, CancellationToken ct)
    {
        var properties = deadLetter.BasicProperties;
        if (!EmailRequestedEnvelope.TryParse(properties, deadLetter.Body.Span, out var messageId, out var message))
        {
            return new(properties.MessageId, null, "kept", "Malformed message.", null);
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<PrepareReplayHandler>();
            var prepared = await handler.HandleAsync(message.NotificationId, ct);

            switch (prepared.Decision)
            {
                case ReplayDecision.AlreadyDelivered:
                    return new(properties.MessageId, message.NotificationId, "discarded", "Already delivered.", null);
                case ReplayDecision.NotReplayable:
                    return new(properties.MessageId, message.NotificationId, "kept", "Permanent failure; replay would fail again.", null);
                case ReplayDecision.NotFound:
                    return new(properties.MessageId, message.NotificationId, "kept", "Notification not found.", null);
            }

            var replayId = DeriveReplayMessageId(messageId, prepared.AttemptCount);
            var headers = EmailRequestedEnvelope.ApplicationHeaders(properties);
            foreach (var (key, value) in TraceContext.Capture())
            {
                headers[key] = value;
            }

            headers["x-replayed-from"] = messageId.ToString();

            await target.BasicPublishAsync(
                RabbitMqTopology.NotificationsExchange,
                RabbitMqTopology.EmailRequestedRoutingKey,
                mandatory: true,
                new BasicProperties
                {
                    MessageId = replayId.ToString(),
                    Type = EmailNotificationRequestedV1.MessageType,
                    ContentType = "application/json",
                    DeliveryMode = DeliveryModes.Persistent,
                    Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                    Headers = headers,
                },
                deadLetter.Body,
                ct);

            return new(properties.MessageId, message.NotificationId, "replayed", "Re-published to the work queue.", replayId.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Replaying dead letter {MessageId} failed; keeping it", properties.MessageId);
            Activity.Current?.AddException(ex);
            return new(properties.MessageId, message.NotificationId, "kept", $"Replay failed: {ex.Message}", null);
        }
    }

    /// <summary>Deterministic UUID (RFC 9562 version 8) from the dead letter's id and the attempt count.</summary>
    internal static Guid DeriveReplayMessageId(Guid deadLetterMessageId, int attemptCount)
    {
        Span<byte> input = stackalloc byte[20];
        deadLetterMessageId.TryWriteBytes(input[..16], bigEndian: true, out _);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(input[16..], attemptCount);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80); // version 8 (custom)
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(hash[..16], bigEndian: true);
    }
}
