using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Notifications.Deliver;
using RabbitMQ.Client;

namespace NotificationPlatform.Infrastructure.Messaging;

/// <summary>
/// One long-lived connection per process (connections are expensive; channels are cheap).
/// Topology is declared once, on first connect, so every role (dispatcher-only, consumer-only)
/// can start against an empty broker. Automatic recovery handles network blips afterwards.
/// </summary>
public sealed class RabbitMqConnection(
    IOptions<RabbitMqOptions> options,
    IOptions<DeliveryOptions> deliveryOptions,
    ILogger<RabbitMqConnection> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;

    /// <summary>Retry queues needed: one per retry (= attempts - 1), at least one.</summary>
    public int RetryTiers => Math.Max(1, deliveryOptions.Value.MaxAttempts - 1);

    public async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is { } existing)
        {
            return existing;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_connection is not null)
            {
                return _connection;
            }

            var factory = new ConnectionFactory
            {
                Uri = new Uri(options.Value.ConnectionString),
                ClientProvidedName = options.Value.ClientName,
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true,
            };

            var connection = await factory.CreateConnectionAsync(cancellationToken);
            try
            {
                await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
                await RabbitMqTopology.DeclareAsync(channel, RetryTiers, options.Value.DeliveryLimit, cancellationToken);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }

            logger.LogInformation("Connected to RabbitMQ at {Endpoint}; topology declared", connection.Endpoint);
            return _connection = connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Channel whose BasicPublishAsync completes only once the broker has confirmed the message.</summary>
    public async Task<IChannel> CreateConfirmingChannelAsync(CancellationToken cancellationToken, ushort? consumerConcurrency = null)
    {
        var connection = await GetConnectionAsync(cancellationToken);
        return await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true,
                consumerDispatchConcurrency: consumerConcurrency),
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        _gate.Dispose();
    }
}
