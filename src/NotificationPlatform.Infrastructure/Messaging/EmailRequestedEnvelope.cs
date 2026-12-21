using NotificationPlatform.Application.Contracts;
using RabbitMQ.Client;

namespace NotificationPlatform.Infrastructure.Messaging;

/// <summary>Parses an AMQP delivery carrying <see cref="EmailNotificationRequestedV1"/>.</summary>
internal static class EmailRequestedEnvelope
{
    public static bool TryParse(
        IReadOnlyBasicProperties properties,
        ReadOnlySpan<byte> body,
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

    /// <summary>Application headers worth carrying to a copy: broker-owned x-* history (x-death) is not.</summary>
    public static Dictionary<string, object?> ApplicationHeaders(IReadOnlyBasicProperties properties) =>
        properties.Headers?
            .Where(h => !h.Key.StartsWith("x-", StringComparison.Ordinal))
            .ToDictionary(h => h.Key, h => h.Value) ?? [];
}
