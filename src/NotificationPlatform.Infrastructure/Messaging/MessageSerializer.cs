using System.Text.Json;

namespace NotificationPlatform.Infrastructure.Messaging;

/// <summary>Single JSON configuration for everything on the wire (camelCase, web defaults).</summary>
internal static class MessageSerializer
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize<T>(T message) => JsonSerializer.Serialize(message, Options);

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json) => JsonSerializer.Deserialize<T>(utf8Json, Options);
}
