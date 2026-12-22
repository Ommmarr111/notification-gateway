using NotificationPlatform.Domain.Notifications;

namespace NotificationPlatform.Infrastructure.RateLimiting;

/// <summary>
/// <code>
/// "RateLimiting": {
///   "Enabled": true,
///   "Defaults": { "Email": { "TokensPerSecond": 50, "BurstSize": 100, "DailyQuota": 1000000 } },
///   "Tenants":  { "acme":  { "Email": { "TokensPerSecond": 5, "BurstSize": 10, "DailyQuota": 1000 } } }
/// }
/// </code>
/// </summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimiting";

    public bool Enabled { get; set; } = true;

    /// <summary>Per-channel defaults, keyed by channel name.</summary>
    public Dictionary<string, ChannelLimit> Defaults { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-tenant overrides: tenant id → channel name → limit.</summary>
    public Dictionary<string, Dictionary<string, ChannelLimit>> Tenants { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Fallback when neither a tenant override nor a channel default is configured.</summary>
    public static ChannelLimit BuiltInDefault { get; } = new() { TokensPerSecond = 50, BurstSize = 100, DailyQuota = 1_000_000 };

    public ChannelLimit Resolve(string tenantId, Channel channel)
    {
        var channelName = channel.ToString();

        if (Tenants.TryGetValue(tenantId, out var overrides)
            && TryGet(overrides, channelName, out var tenantLimit))
        {
            return tenantLimit;
        }

        return TryGet(Defaults, channelName, out var channelDefault) ? channelDefault : BuiltInDefault;
    }

    // Config binding may produce case-sensitive dictionaries: look channels up case-insensitively.
    private static bool TryGet(Dictionary<string, ChannelLimit> map, string channel, out ChannelLimit limit)
    {
        foreach (var (key, value) in map)
        {
            if (string.Equals(key, channel, StringComparison.OrdinalIgnoreCase))
            {
                limit = value;
                return true;
            }
        }

        limit = null!;
        return false;
    }
}

public sealed class ChannelLimit
{
    /// <summary>Sustained rate (token refill per second). Fractions allowed (0.5 = one every 2s). 0 or unset blocks the tenant.</summary>
    public double TokensPerSecond { get; set; }

    /// <summary>Bucket capacity: how many requests may arrive at once after a quiet period. 0 or unset blocks the tenant.</summary>
    public int BurstSize { get; set; }

    /// <summary>Accepted notifications per UTC day. 0 = unlimited.</summary>
    public long DailyQuota { get; set; }
}
