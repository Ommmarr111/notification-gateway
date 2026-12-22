using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;
using StackExchange.Redis;

namespace NotificationPlatform.Infrastructure.RateLimiting;

/// <summary>
/// Token bucket (rate) + fixed UTC-day counter (quota), evaluated in ONE Lua script so that the
/// check-and-consume is atomic across any number of API instances. Time comes from the Redis
/// server (TIME), so API instances with skewed clocks still agree.
/// </summary>
/// <remarks>
/// FAIL-OPEN: if Redis is unreachable the request is allowed and a warning is logged. Rate limiting
/// protects downstream capacity; it must not turn a Redis outage into a full ingestion outage.
/// </remarks>
internal sealed class RedisRateLimiter(
    IConnectionMultiplexer redis,
    IOptionsMonitor<RateLimitOptions> options,
    TimeProvider timeProvider,
    ILogger<RedisRateLimiter> logger) : IRateLimiter
{
    /// <summary>Retry-After for a blocked tenant: only a configuration change can unblock it.</summary>
    internal static readonly TimeSpan BlockedRetryAfter = TimeSpan.FromHours(1);

    // Returns { allowed (1/0), retryAfterMs, rejection (0 none, 1 rate, 2 quota), quotaUsed }.
    private const string Script = """
        local t = redis.call('TIME')
        local now = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        local rate = tonumber(ARGV[1])
        local burst = tonumber(ARGV[2])
        local quota = tonumber(ARGV[3])
        local day_end = (math.floor(now / 86400000) + 1) * 86400000

        local used = tonumber(redis.call('GET', KEYS[2]) or '0')
        if quota > 0 and used >= quota then
          return {0, day_end - now, 2, used}
        end

        local bucket = redis.call('HMGET', KEYS[1], 'tokens', 'ts')
        local tokens = tonumber(bucket[1])
        local ts = tonumber(bucket[2])
        if tokens == nil then
          tokens = burst
          ts = now
        end
        tokens = math.min(burst, tokens + math.max(0, now - ts) * rate / 1000)

        local ttl = math.ceil(burst * 1000 / rate) + 1000
        if tokens < 1 then
          redis.call('HSET', KEYS[1], 'tokens', tostring(tokens), 'ts', now)
          redis.call('PEXPIRE', KEYS[1], ttl)
          return {0, math.ceil((1 - tokens) * 1000 / rate), 1, used}
        end

        redis.call('HSET', KEYS[1], 'tokens', tostring(tokens - 1), 'ts', now)
        redis.call('PEXPIRE', KEYS[1], ttl)
        used = redis.call('INCR', KEYS[2])
        if used == 1 then
          redis.call('PEXPIREAT', KEYS[2], day_end + 3600000)
        end
        return {1, 0, 0, used}
        """;

    public async Task<RateLimitDecision> TryAcquireAsync(TenantId tenantId, Channel channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        var current = options.CurrentValue;
        if (!current.Enabled)
        {
            return RateLimitDecision.Allowed;
        }

        var limit = current.Resolve(tenantId.Value, channel);
        if (limit.TokensPerSecond <= 0 || limit.BurstSize < 1)
        {
            // Zero means zero: no tokens ever, so the tenant is blocked. Decided without Redis, so it also
            // holds while the limiter is failing open.
            return RateLimitDecision.RateLimited(BlockedRetryAfter);
        }

        // Hash tag {tenant:channel} keeps both keys in one cluster slot (required for multi-key scripts).
        var slot = $"{{{tenantId.Value}:{channel}}}";
        var day = timeProvider.GetUtcNow().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        RedisKey[] keys = [$"np:rl:{slot}:bucket", $"np:rl:{slot}:quota:{day}"];
        RedisValue[] args = [limit.TokensPerSecond, limit.BurstSize, limit.DailyQuota];

        try
        {
            var result = (RedisResult[])(await redis.GetDatabase().ScriptEvaluateAsync(Script, keys, args))!;
            var allowed = (long)result[0] == 1;
            var retryAfter = TimeSpan.FromMilliseconds((long)result[1]);

            return allowed ? RateLimitDecision.Allowed
                : (long)result[2] == 2 ? RateLimitDecision.QuotaExceeded(retryAfter)
                : RateLimitDecision.RateLimited(retryAfter);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Rate limiter unavailable; allowing request for tenant {TenantId} (fail-open)", tenantId);
            return RateLimitDecision.Allowed;
        }
    }
}
