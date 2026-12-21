using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NotificationPlatform.IntegrationTests.Infrastructure;

namespace NotificationPlatform.IntegrationTests;

public sealed class IdempotencyTests(PlatformFixture platform)
{
    private readonly string _tenant = $"tenant-{Guid.NewGuid():N}";
    private readonly string _key = $"key-{Guid.NewGuid():N}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Client => platform.Client;

    private Task<int> CountNotificationsAsync() =>
        platform.WithDbAsync(db => db.Notifications.CountAsync(n => n.TenantId == Domain.Notifications.ValueObjects.TenantId.Create(_tenant), Ct));

    [Fact]
    public async Task Replay_with_the_same_key_and_body_returns_the_original_notification()
    {
        using var first = await Client.SendAsync(PlatformFixture.SubmitRequest(_tenant, _key, "jane@example.com"), Ct);
        using var replay = await Client.SendAsync(PlatformFixture.SubmitRequest(_tenant, _key, "jane@example.com"), Ct);

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        replay.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        first.Headers.Contains("Idempotent-Replayed").ShouldBeFalse();
        replay.Headers.GetValues("Idempotent-Replayed").ShouldBe(["true"]);

        var firstId = (await first.Content.ReadFromJsonAsync<IdBody>(Ct))!.Id;
        var replayId = (await replay.Content.ReadFromJsonAsync<IdBody>(Ct))!.Id;
        replayId.ShouldBe(firstId);
        first.Headers.Location!.ToString().ShouldBe($"/api/notifications/{firstId}");

        (await CountNotificationsAsync()).ShouldBe(1);
        await platform.GetOutboxMessageAsync(firstId); // exactly one outbox row (SingleAsync)
    }

    [Fact]
    public async Task Same_key_with_a_different_body_is_rejected_with_422()
    {
        using var first = await Client.SendAsync(PlatformFixture.SubmitRequest(_tenant, _key, "jane@example.com", body: "v1"), Ct);
        using var mismatch = await Client.SendAsync(PlatformFixture.SubmitRequest(_tenant, _key, "jane@example.com", body: "v2"), Ct);

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        mismatch.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var problem = await mismatch.Content.ReadFromJsonAsync<ProblemDetails>(Ct);
        problem!.Type.ShouldBe("notification.idempotency_key_mismatch");
        (await CountNotificationsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_identical_requests_create_exactly_one_notification()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Client.SendAsync(PlatformFixture.SubmitRequest(_tenant, _key, "jane@example.com"), Ct)));

        responses.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Accepted);
        var ids = await Task.WhenAll(responses.Select(async r => (await r.Content.ReadFromJsonAsync<IdBody>(Ct))!.Id));
        ids.Distinct().ShouldHaveSingleItem();
        (await CountNotificationsAsync()).ShouldBe(1);

        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task Keys_are_scoped_per_tenant()
    {
        using var acme = await Client.SendAsync(PlatformFixture.SubmitRequest(_tenant, _key, "jane@example.com"), Ct);
        using var other = await Client.SendAsync(PlatformFixture.SubmitRequest(_tenant + "-other", _key, "jane@example.com"), Ct);

        var acmeId = (await acme.Content.ReadFromJsonAsync<IdBody>(Ct))!.Id;
        var otherId = (await other.Content.ReadFromJsonAsync<IdBody>(Ct))!.Id;
        otherId.ShouldNotBe(acmeId);

        // ...and one tenant can't read the other's notification.
        (await platform.GetAsync(_tenant + "-other", acmeId)).ShouldBeNull();
    }

    [Theory]
    [InlineData("X-Tenant-Id")]
    [InlineData("Idempotency-Key")]
    public async Task Missing_required_header_is_a_400(string header)
    {
        using var request = PlatformFixture.SubmitRequest(_tenant, _key, "jane@example.com");
        request.Headers.Remove(header);

        using var response = await Client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Type.ShouldBe("request.missing_header");
    }

    [Fact]
    public async Task Invalid_input_is_a_400_with_the_domain_error_code()
    {
        using var response = await Client.SendAsync(PlatformFixture.SubmitRequest(_tenant, _key, "not-an-email"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Type.ShouldBe("notification.invalid_recipient");
    }

    [Fact]
    public async Task Unknown_notification_is_a_404()
    {
        (await platform.GetAsync(_tenant, Guid.CreateVersion7())).ShouldBeNull();
    }

    private sealed record IdBody(Guid Id);
}
