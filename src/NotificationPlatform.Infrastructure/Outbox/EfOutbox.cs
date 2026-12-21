using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Contracts;
using NotificationPlatform.Infrastructure.Messaging;
using NotificationPlatform.Infrastructure.Observability;
using NotificationPlatform.Infrastructure.Persistence;

namespace NotificationPlatform.Infrastructure.Outbox;

/// <summary>Stages outbox rows on the request's DbContext; committed by <see cref="IUnitOfWork"/>.</summary>
internal sealed class EfOutbox(NotificationDbContext db, TimeProvider timeProvider) : IOutbox
{
    public Guid Enqueue<TMessage>(TMessage message)
        where TMessage : class, IIntegrationMessage
    {
        ArgumentNullException.ThrowIfNull(message);

        var route = OutboxRoutes.For<TMessage>();
        var now = timeProvider.GetUtcNow();

        // W3C traceparent of the current request: the dispatcher continues THIS trace when it publishes.
        var traceHeaders = TraceContext.Capture();

        var outboxMessage = new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            MessageType = route.MessageType,
            Exchange = route.Exchange,
            RoutingKey = route.RoutingKey,
            Payload = MessageSerializer.Serialize(message),
            Headers = traceHeaders.Count > 0 ? MessageSerializer.Serialize(traceHeaders) : null,
            OccurredAt = now,
            AvailableAt = now,
        };

        db.OutboxMessages.Add(outboxMessage);
        return outboxMessage.Id;
    }
}

internal sealed record OutboxRoute(string MessageType, string Exchange, string RoutingKey);

/// <summary>Where each integration message goes. Adding a message type = adding a line here.</summary>
internal static class OutboxRoutes
{
    private static readonly Dictionary<Type, OutboxRoute> Routes = new()
    {
        [typeof(EmailNotificationRequestedV1)] = new(
            EmailNotificationRequestedV1.MessageType,
            RabbitMqTopology.NotificationsExchange,
            RabbitMqTopology.EmailRequestedRoutingKey),
    };

    public static OutboxRoute For<TMessage>() =>
        Routes.TryGetValue(typeof(TMessage), out var route)
            ? route
            : throw new InvalidOperationException($"No outbox route registered for {typeof(TMessage).Name}.");
}
