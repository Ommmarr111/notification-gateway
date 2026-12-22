using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;
using NotificationPlatform.Infrastructure.RateLimiting;
using StackExchange.Redis;

namespace NotificationPlatform.Infrastructure.UnitTests;

/// <summary>What the limiter does WITHOUT Redis; the Lua script itself is covered by the integration tests.</summary>
public sealed class RedisRateLimiterTests
{
    private const string UnreachableRedis = "127.0.0.1:1";

    private static readonly TenantId Tenant = TenantId.Create("acme");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RedisRateLimiter Limiter(IConnectionMultiplexer redis, ChannelLimit limit) => new(
        redis,
        new StaticOptionsMonitor(new RateLimitOptions { Defaults = new() { ["Email"] = limit } }),
        TimeProvider.System,
        NullLogger<RedisRateLimiter>.Instance);

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(10, 0)]
    public async Task Zero_rate_or_burst_blocks_the_tenant_even_while_redis_is_down(double tokensPerSecond, int burst)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(DependencyInjection.BuildRedisOptions(UnreachableRedis));
        var limiter = Limiter(redis, new() { TokensPerSecond = tokensPerSecond, BurstSize = burst, DailyQuota = 1000 });

        var decision = await limiter.TryAcquireAsync(Tenant, Channel.Email, Ct);

        decision.IsAllowed.ShouldBeFalse();
        decision.Rejection.ShouldBe(RateLimitRejection.RateLimit);
        decision.RetryAfter.ShouldBe(RedisRateLimiter.BlockedRetryAfter);
    }

    [Fact]
    public async Task Redis_outage_fails_open_without_queueing_the_request()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(DependencyInjection.BuildRedisOptions(UnreachableRedis));
        var limiter = Limiter(redis, new() { TokensPerSecond = 1, BurstSize = 1, DailyQuota = 1 });

        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < 5; i++)
        {
            (await limiter.TryAcquireAsync(Tenant, Channel.Email, Ct)).ShouldBe(RateLimitDecision.Allowed);
        }

        // Client defaults would take ~5s PER call; the generous bound keeps slow CI machines green.
        Stopwatch.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Redis_options_fail_fast_by_default()
    {
        var options = DependencyInjection.BuildRedisOptions("redis:6379");

        options.EndPoints.ShouldHaveSingleItem().ShouldBe(new System.Net.DnsEndPoint("redis", 6379));
        options.BacklogPolicy.ShouldBeSameAs(BacklogPolicy.FailFast);
        options.AbortOnConnectFail.ShouldBeFalse();
        options.ConnectTimeout.ShouldBe(500);
        options.SyncTimeout.ShouldBe(500);
        options.AsyncTimeout.ShouldBe(500);
    }

    [Fact]
    public void Connection_string_can_override_the_timeouts_but_not_the_fail_open_startup()
    {
        var options = DependencyInjection.BuildRedisOptions("redis:6379,connectTimeout=2000,asyncTimeout=300,abortConnect=true");

        options.ConnectTimeout.ShouldBe(2000);
        options.AsyncTimeout.ShouldBe(300);
        options.AbortOnConnectFail.ShouldBeFalse();
    }

    private sealed class StaticOptionsMonitor(RateLimitOptions value) : IOptionsMonitor<RateLimitOptions>
    {
        public RateLimitOptions CurrentValue => value;

        public RateLimitOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<RateLimitOptions, string?> listener) => null;
    }
}
