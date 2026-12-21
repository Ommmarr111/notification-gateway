using System.Collections.Concurrent;
using System.Diagnostics;
using NotificationPlatform.IntegrationTests.Infrastructure;
using NotificationPlatform.Infrastructure.Observability;

namespace NotificationPlatform.IntegrationTests;

/// <summary>
/// One trace across the async flow: HTTP request → outbox row → AMQP headers → consumer.
/// The client supplies a traceparent; every span of the flow must carry that trace id.
/// </summary>
public sealed class TracePropagationTests : IDisposable
{
    private readonly ConcurrentBag<Activity> _activities = [];
    private readonly ActivityListener _listener;
    private readonly PlatformFixture _platform;

    public TracePropagationTests(PlatformFixture platform)
    {
        _platform = platform;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is PlatformTelemetry.Name or "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _activities.Add,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    [Fact]
    public async Task Client_trace_id_flows_through_the_outbox_and_the_broker_to_the_consumer()
    {
        var traceId = ActivityTraceId.CreateRandom();
        var tenant = $"tenant-{Guid.NewGuid():N}";
        using var request = PlatformFixture.SubmitRequest(tenant, Guid.NewGuid().ToString(), "jane@example.com");
        request.Headers.Add("traceparent", $"00-{traceId}-{ActivitySpanId.CreateRandom()}-01");

        using var response = await _platform.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var id = (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<IdBody>(
            response.Content, TestContext.Current.CancellationToken))!.Id;
        await _platform.WaitForStatusAsync(tenant, id, "Delivered");

        // 1. Persisted with the outbox row.
        var outbox = await _platform.GetOutboxMessageAsync(id);
        outbox.Headers.ShouldNotBeNull().ShouldContain(traceId.ToString());

        // 2. Publish (producer) and process (consumer) spans in the SAME trace, correctly parented.
        var trace = await Eventually.MatchesAsync(
            () => Task.FromResult(_activities.Where(a => a.TraceId == traceId).ToList()),
            spans => spans.Any(a => a.Kind == ActivityKind.Consumer),
            "the consumer span is recorded");

        var server = trace.Single(a => a.Kind == ActivityKind.Server);
        var publish = trace.Single(a => a.Kind == ActivityKind.Producer);
        var process = trace.Single(a => a.Kind == ActivityKind.Consumer);

        publish.ParentSpanId.ShouldBe(server.SpanId);
        process.ParentSpanId.ShouldBe(publish.SpanId);
        process.GetTagItem("notification.id").ShouldBe(id);
        process.GetTagItem("notification.delivery.outcome").ShouldBe("delivered");
    }

    private sealed record IdBody(Guid Id);
}
