using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;
using NotificationPlatform.IntegrationTests.Infrastructure;
using NotificationPlatform.Infrastructure.RateLimiting;
using StackExchange.Redis;

namespace NotificationPlatform.IntegrationTests;

/// <summary>The Lua token bucket + quota against a real Redis.</summary>
public sealed class RedisRateLimiterTests(PlatformFixture platform) : IAsyncLifetime
{
    private ConnectionMultiplexer _redis = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _redis = await ConnectionMultiplexer.ConnectAsync(platform.RedisConnectionString);

    public async ValueTask DisposeAsync() => await _redis.DisposeAsync();

    private static TenantId NewTenant() => TenantId.Create($"t-{Guid.NewGuid():N}");

    private RedisRateLimiter Limiter(double tokensPerSecond, int burst, long dailyQuota, IConnectionMultiplexer? redis = null) =>
        new(
            redis ?? _redis,
            new StaticOptionsMonitor<RateLimitOptions>(new RateLimitOptions
            {
                Defaults = new() { ["Email"] = new ChannelLimit { TokensPerSecond = tokensPerSecond, BurstSize = burst, DailyQuota = dailyQuota } },
            }),
            TimeProvider.System,
            NullLogger<RedisRateLimiter>.Instance);

    [Fact]
    public async Task Allows_the_burst_then_rejects_with_a_retry_after_derived_from_the_refill_rate()
    {
        var limiter = Limiter(tokensPerSecond: 0.5, burst: 3, dailyQuota: 0);
        var tenant = NewTenant();

        for (var i = 0; i < 3; i++)
        {
            (await limiter.TryAcquireAsync(tenant, Channel.Email, Ct)).IsAllowed.ShouldBeTrue();
        }

        var rejected = await limiter.TryAcquireAsync(tenant, Channel.Email, Ct);

        rejected.IsAllowed.ShouldBeFalse();
        rejected.Rejection.ShouldBe(RateLimitRejection.RateLimit);
        rejected.RetryAfter.ShouldBeInRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)); // 1 token at 0.5/s
    }

    [Fact]
    public async Task Tokens_refill_over_time()
    {
        var limiter = Limiter(tokensPerSecond: 20, burst: 1, dailyQuota: 0);
        var tenant = NewTenant();

        (await limiter.TryAcquireAsync(tenant, Channel.Email, Ct)).IsAllowed.ShouldBeTrue();
        (await limiter.TryAcquireAsync(tenant, Channel.Email, Ct)).IsAllowed.ShouldBeFalse();

        await Task.Delay(150, Ct); // 20/s → one token every 50ms

        (await limiter.TryAcquireAsync(tenant, Channel.Email, Ct)).IsAllowed.ShouldBeTrue();
    }

    [Fact]
    public async Task Daily_quota_rejects_until_the_utc_day_ends()
    {
        var limiter = Limiter(tokensPerSecond: 1000, burst: 1000, dailyQuota: 2);
        var tenant = NewTenant();

        (await limiter.TryAcquireAsync(tenant, Channel.Email, Ct)).IsAllowed.ShouldBeTrue();
        (await limiter.TryAcquireAsync(tenant, Channel.Email, Ct)).IsAllowed.ShouldBeTrue();
        var rejected = await limiter.TryAcquireAsync(tenant, Channel.Email, Ct);

        rejected.Rejection.ShouldBe(RateLimitRejection.Quota);
        var now = DateTimeOffset.UtcNow;
        var untilMidnight = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero) - now;
        rejected.RetryAfter.ShouldBeInRange(untilMidnight - TimeSpan.FromMinutes(1), untilMidnight + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Tenants_are_isolated()
    {
        var limiter = Limiter(tokensPerSecond: 0.01, burst: 1, dailyQuota: 0);
        var a = NewTenant();

        (await limiter.TryAcquireAsync(a, Channel.Email, Ct)).IsAllowed.ShouldBeTrue();
        (await limiter.TryAcquireAsync(a, Channel.Email, Ct)).IsAllowed.ShouldBeFalse();
        (await limiter.TryAcquireAsync(NewTenant(), Channel.Email, Ct)).IsAllowed.ShouldBeTrue();
    }

    [Fact]
    public async Task Check_and_consume_is_atomic_under_concurrency()
    {
        var limiter = Limiter(tokensPerSecond: 0.001, burst: 10, dailyQuota: 0);
        var tenant = NewTenant();

        var decisions = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => limiter.TryAcquireAsync(tenant, Channel.Email, Ct)));

        decisions.Count(d => d.IsAllowed).ShouldBe(10);
    }

    [Fact]
    public async Task Fails_open_when_redis_is_unreachable()
    {
        var options = ConfigurationOptions.Parse("127.0.0.1:1");
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 200;
        options.AsyncTimeout = 300;
        await using var unreachable = await ConnectionMultiplexer.ConnectAsync(options);

        var decision = await Limiter(1, 1, 1, unreachable).TryAcquireAsync(NewTenant(), Channel.Email, Ct);

        decision.ShouldBe(RateLimitDecision.Allowed);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}

/// <summary>429 + Retry-After over HTTP, using the tenants with tight limits configured by the fixture.</summary>
public sealed class RateLimitingApiTests(PlatformFixture platform)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpResponseMessage> Submit(string tenant, string key) =>
        platform.Client.SendAsync(PlatformFixture.SubmitRequest(tenant, key, "jane@example.com"), Ct);

    [Fact]
    public async Task Exceeding_the_burst_returns_429_with_retry_after_while_replays_still_succeed()
    {
        const string tenant = PlatformFixture.BurstLimitedTenant;
        using var first = await Submit(tenant, "burst-1");
        using var second = await Submit(tenant, "burst-2");
        using var third = await Submit(tenant, "burst-3");

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        second.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        third.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        third.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
        var problem = await third.Content.ReadFromJsonAsync<ProblemDetails>(Ct);
        problem!.Type.ShouldBe("rate_limit.exceeded");

        // A client retrying an ALREADY ACCEPTED request is never throttled.
        using var replay = await Submit(tenant, "burst-1");
        replay.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        replay.Headers.GetValues("Idempotent-Replayed").ShouldBe(["true"]);
    }

    [Fact]
    public async Task Exhausting_the_daily_quota_returns_429_quota_exceeded()
    {
        const string tenant = PlatformFixture.QuotaLimitedTenant;
        using var first = await Submit(tenant, "quota-1");
        using var second = await Submit(tenant, "quota-2");
        using var third = await Submit(tenant, "quota-3");

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        second.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        third.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await third.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Type.ShouldBe("rate_limit.quota_exceeded");
        third.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldNotBeNull().ShouldBeGreaterThan(TimeSpan.FromSeconds(1));
    }
}
