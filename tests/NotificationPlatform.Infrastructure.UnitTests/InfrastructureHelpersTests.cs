using System.Diagnostics;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Infrastructure.Admin;
using NotificationPlatform.Infrastructure.Messaging;
using NotificationPlatform.Infrastructure.Observability;
using NotificationPlatform.Infrastructure.RateLimiting;

namespace NotificationPlatform.Infrastructure.UnitTests;

public sealed class RetryBackoffTests
{
    private static readonly RetryOptions Options = new()
    {
        BaseDelay = TimeSpan.FromSeconds(5),
        MaxDelay = TimeSpan.FromSeconds(60),
        JitterFactor = 0.2,
    };

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(5, 60)] // capped
    [InlineData(30, 60)]
    public void Doubles_per_tier_within_the_jitter_band(int tier, double expectedSeconds)
    {
        var random = new Random(42);
        for (var i = 0; i < 200; i++)
        {
            var delay = RetryBackoff.Compute(tier, Options, random).TotalSeconds;
            delay.ShouldBeInRange(expectedSeconds * 0.8, expectedSeconds * 1.2);
        }
    }

    [Fact]
    public void Jitter_actually_spreads_the_delays()
    {
        var random = new Random(7);
        var delays = Enumerable.Range(0, 50).Select(_ => RetryBackoff.Compute(1, Options, random)).Distinct();
        delays.Count().ShouldBeGreaterThan(10);
    }
}

public sealed class ReplayMessageIdTests
{
    [Fact]
    public void Same_dead_letter_and_attempt_count_gives_the_same_id_so_replays_are_idempotent()
    {
        var deadLetter = Guid.CreateVersion7();

        QueueAdministration.DeriveReplayMessageId(deadLetter, 5)
            .ShouldBe(QueueAdministration.DeriveReplayMessageId(deadLetter, 5));
    }

    [Fact]
    public void A_later_replay_after_another_attempt_gets_a_new_id()
    {
        var deadLetter = Guid.CreateVersion7();

        QueueAdministration.DeriveReplayMessageId(deadLetter, 5)
            .ShouldNotBe(QueueAdministration.DeriveReplayMessageId(deadLetter, 6));
        QueueAdministration.DeriveReplayMessageId(deadLetter, 5)
            .ShouldNotBe(QueueAdministration.DeriveReplayMessageId(Guid.CreateVersion7(), 5));
    }

    [Fact]
    public void Is_a_version_8_uuid()
    {
        QueueAdministration.DeriveReplayMessageId(Guid.CreateVersion7(), 1).Version.ShouldBe(8);
    }
}

public sealed class RateLimitOptionsTests
{
    private static readonly ChannelLimit Default = new() { TokensPerSecond = 10, BurstSize = 20, DailyQuota = 100 };
    private static readonly ChannelLimit Acme = new() { TokensPerSecond = 1, BurstSize = 2, DailyQuota = 5 };

    private readonly RateLimitOptions _options = new()
    {
        Defaults = new() { ["email"] = Default },
        Tenants = new() { ["acme"] = new() { ["Email"] = Acme } },
    };

    [Fact]
    public void Tenant_override_wins() => _options.Resolve("acme", Channel.Email).ShouldBeSameAs(Acme);

    [Fact]
    public void Other_tenants_get_the_channel_default_case_insensitively() =>
        _options.Resolve("globex", Channel.Email).ShouldBeSameAs(Default);

    [Fact]
    public void Tenant_ids_are_case_sensitive() => _options.Resolve("ACME", Channel.Email).ShouldBeSameAs(Default);

    [Fact]
    public void Built_in_default_applies_when_nothing_is_configured() =>
        new RateLimitOptions().Resolve("x", Channel.Email).ShouldBeSameAs(RateLimitOptions.BuiltInDefault);
}

public sealed class TraceContextTests
{
    [Fact]
    public void Round_trips_through_string_headers_and_amqp_byte_headers()
    {
        using var activity = new Activity("test").SetIdFormat(ActivityIdFormat.W3C).Start();

        var captured = TraceContext.Capture(activity);
        captured.ShouldContainKey("traceparent");

        var fromStrings = TraceContext.Extract((IReadOnlyDictionary<string, string>)captured);
        var fromAmqp = TraceContext.Extract(captured.ToDictionary(
            h => h.Key, h => (object?)System.Text.Encoding.UTF8.GetBytes(h.Value)) as IDictionary<string, object?>);

        fromStrings.TraceId.ShouldBe(activity.TraceId);
        fromStrings.SpanId.ShouldBe(activity.SpanId);
        fromAmqp.TraceId.ShouldBe(activity.TraceId);
        fromAmqp.IsRemote.ShouldBeTrue();
    }

    [Fact]
    public void Missing_or_garbage_headers_give_an_empty_context()
    {
        TraceContext.Extract((IDictionary<string, object?>?)null).ShouldBe(default);
        TraceContext.Extract(new Dictionary<string, string> { ["traceparent"] = "garbage" } as IReadOnlyDictionary<string, string>)
            .ShouldBe(default);
    }
}
