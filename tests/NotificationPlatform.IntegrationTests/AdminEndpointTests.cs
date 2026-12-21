using System.Net;
using System.Net.Http.Json;
using System.Text;
using NotificationPlatform.IntegrationTests.Infrastructure;
using NotificationPlatform.Infrastructure.Admin;
using NotificationPlatform.Infrastructure.Messaging;
using RabbitMQ.Client;
using static NotificationPlatform.IntegrationTests.Infrastructure.ScriptedEmailSender;

namespace NotificationPlatform.IntegrationTests;

[Collection(DeadLetterQueueCollection.Name)]
public sealed class AdminEndpointTests(PlatformFixture platform)
{
    private readonly string _tenant = $"tenant-{Guid.NewGuid():N}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Admin(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Admin-Key", PlatformFixture.AdminKey);
        return request;
    }

    private async Task<QueueOverview> GetQueuesAsync()
    {
        using var response = await platform.Client.SendAsync(Admin(HttpMethod.Get, "/api/admin/queues"), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<QueueOverview>(Ct))!;
    }

    private async Task<DeadLetterReplayReport> ReplayAsync(int limit = 1000)
    {
        using var response = await platform.Client.SendAsync(Admin(HttpMethod.Post, $"/api/admin/dlq/replay?limit={limit}"), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<DeadLetterReplayReport>(Ct))!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-key")]
    public async Task Admin_endpoints_require_the_admin_key(string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/queues");
        if (key is not null)
        {
            request.Headers.Add("X-Admin-Key", key);
        }

        using var response = await platform.Client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Queue_overview_lists_every_queue_with_its_depth()
    {
        var overview = await GetQueuesAsync();

        overview.Queues.Select(q => q.Name).ShouldBe(
            [
                RabbitMqTopology.EmailQueue,
                .. Enumerable.Range(1, PlatformFixture.MaxAttempts - 1).Select(RabbitMqTopology.EmailRetryQueue),
                RabbitMqTopology.EmailDeferredQueue,
                RabbitMqTopology.EmailDeadLetterQueue,
            ],
            ignoreOrder: true);
        overview.Queues.Single(q => q.Name == RabbitMqTopology.EmailQueue).Consumers.ShouldBeGreaterThanOrEqualTo(1u);
    }

    [Fact]
    public async Task Invalid_replay_limit_is_a_400()
    {
        using var response = await platform.Client.SendAsync(Admin(HttpMethod.Post, "/api/admin/dlq/replay?limit=0"), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Replay_redelivers_exhausted_notifications_and_keeps_permanent_failures_in_the_dlq()
    {
        // An outage exhausts the retry budget; a bad mailbox fails permanently.
        var outageId = await platform.SubmitAsync(_tenant, $"jane@{OutageDomain}");
        var permanentId = await platform.SubmitAsync(_tenant, $"john@{PermanentFailureDomain}");
        await platform.WaitForStatusAsync(_tenant, outageId, "Failed");
        await platform.WaitForStatusAsync(_tenant, permanentId, "Failed");
        await Eventually.MatchesAsync(GetQueuesAsync, o => o.DeadLetters >= 2, "both dead letters are in the DLQ");

        // The provider recovers; an operator replays the DLQ.
        platform.EmailSender.Heal(outageId);
        var report = await ReplayAsync();

        var replayed = report.Items.Single(i => i.NotificationId == outageId);
        replayed.Result.ShouldBe("replayed");
        report.Items.Single(i => i.NotificationId == permanentId).Result.ShouldBe("kept");

        var delivered = await platform.WaitForStatusAsync(_tenant, outageId, "Delivered");
        delivered.Attempts.Count.ShouldBe(PlatformFixture.MaxAttempts + 1); // history kept, ONE extra attempt
        delivered.Attempts[^1].MessageId.ToString().ShouldBe(replayed.NewMessageId);

        await platform.TakeDeadLetterAsync(permanentId); // still there, untouched
    }

    [Fact]
    public async Task Dead_letter_of_an_already_delivered_notification_is_discarded_never_resent()
    {
        var id = await platform.SubmitAsync(_tenant, "jane@example.com");
        await platform.WaitForStatusAsync(_tenant, id, "Delivered");
        var outbox = await platform.GetOutboxMessageAsync(id);

        // Simulate a stale dead letter for a delivered notification.
        var factory = new ConnectionFactory { Uri = new Uri(platform.RabbitMqConnectionString) };
        await using (var connection = await factory.CreateConnectionAsync(Ct))
        await using (var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), Ct))
        {
            await channel.BasicPublishAsync(
                string.Empty,
                RabbitMqTopology.EmailDeadLetterQueue,
                mandatory: true,
                new BasicProperties { MessageId = outbox.Id.ToString(), Type = outbox.MessageType },
                Encoding.UTF8.GetBytes(outbox.Payload),
                Ct);
        }

        var report = await ReplayAsync();

        report.Items.Single(i => i.NotificationId == id).Result.ShouldBe("discarded");
        await Task.Delay(500, Ct);
        platform.EmailSender.CallsFor(id).ShouldBe(1);
    }
}

[CollectionDefinition(Name)]
public sealed class DeadLetterQueueCollection
{
    /// <summary>Tests that read or replay the shared DLQ run sequentially.</summary>
    public const string Name = "DeadLetterQueue";
}
