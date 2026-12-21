using Microsoft.EntityFrameworkCore;
using NotificationPlatform.Application.Notifications.Deliver;
using NotificationPlatform.IntegrationTests.Infrastructure;
using static NotificationPlatform.IntegrationTests.Infrastructure.ScriptedEmailSender;

namespace NotificationPlatform.IntegrationTests;

/// <summary>HTTP → outbox → dispatcher → RabbitMQ → consumer → email sender → status, all real except SMTP.</summary>
[Collection(DeadLetterQueueCollection.Name)]
public sealed class DeliveryFlowTests(PlatformFixture platform)
{
    private readonly string _tenant = $"tenant-{Guid.NewGuid():N}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Happy_path_delivers_the_email_and_records_one_successful_attempt()
    {
        var id = await platform.SubmitAsync(_tenant, "jane@example.com");

        var delivered = await platform.WaitForStatusAsync(_tenant, id, "Delivered");

        delivered.DeliveredAt.ShouldNotBeNull();
        delivered.FailedAt.ShouldBeNull();
        var attempt = delivered.Attempts.ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe("Succeeded");
        attempt.Provider.ShouldBe("Scripted");
        platform.EmailSender.CallsFor(id).ShouldBe(1);

        // Outbox row published, and the message closed in the inbox under the same id.
        var outbox = await platform.GetOutboxMessageAsync(id);
        outbox.ProcessedAt.ShouldNotBeNull();
        outbox.PublishAttempts.ShouldBe(0);
        attempt.MessageId.ShouldBe(outbox.Id);
        (await platform.WithDbAsync(db => db.ProcessedMessages.AnyAsync(
                m => m.MessageId == outbox.Id && m.Consumer == DeliverEmailHandler.ConsumerName, Ct)))
            .ShouldBeTrue();
    }

    [Fact]
    public async Task Transient_failure_is_retried_through_the_delay_queue_with_the_same_message_id()
    {
        var id = await platform.SubmitAsync(_tenant, $"jane@{FailsOnceDomain}");

        var delivered = await platform.WaitForStatusAsync(_tenant, id, "Delivered");

        delivered.Attempts.Select(a => a.Outcome).ShouldBe(["TransientFailure", "Succeeded"]);
        delivered.Attempts.Select(a => a.MessageId).Distinct().ShouldHaveSingleItem();
        delivered.Attempts[0].ErrorCode.ShouldBe("451");
        delivered.LastError.ShouldBeNull();
    }

    [Fact]
    public async Task Permanent_failure_fails_the_notification_and_dead_letters_the_message()
    {
        var id = await platform.SubmitAsync(_tenant, $"jane@{PermanentFailureDomain}");

        var failed = await platform.WaitForStatusAsync(_tenant, id, "Failed");

        failed.FailedAt.ShouldNotBeNull();
        var attempt = failed.Attempts.ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe("PermanentFailure");
        attempt.ErrorCode.ShouldBe("550");
        failed.LastError.ShouldBe("550: Mailbox unavailable");

        var deadLetter = await platform.TakeDeadLetterAsync(id);
        deadLetter.MessageId.ShouldBe(attempt.MessageId.ToString());
        deadLetter.Headers.ShouldNotBeNull().ShouldContainKey("x-death");
        platform.EmailSender.CallsFor(id).ShouldBe(1); // never retried
    }

    [Fact]
    public async Task Exhausting_the_retry_budget_fails_the_notification_and_dead_letters_the_message()
    {
        var id = await platform.SubmitAsync(_tenant, $"jane@{AlwaysTransientDomain}");

        var failed = await platform.WaitForStatusAsync(_tenant, id, "Failed");

        failed.Attempts.Count.ShouldBe(PlatformFixture.MaxAttempts);
        failed.Attempts.ShouldAllBe(a => a.Outcome == "TransientFailure");
        await platform.TakeDeadLetterAsync(id);
    }

    [Fact]
    public async Task Redelivered_message_is_deduplicated_by_the_inbox()
    {
        var id = await platform.SubmitAsync(_tenant, "jane@example.com");
        await platform.WaitForStatusAsync(_tenant, id, "Delivered");
        var outbox = await platform.GetOutboxMessageAsync(id);

        // Simulate the broker redelivering (e.g. our ACK was lost): same message-id, same body.
        await platform.PublishAsync(outbox);

        await Eventually.TrueAsync(
            () => platform.InboxLog.DuplicatesSkipped.Contains(outbox.Id), "the duplicate was skipped by the inbox");
        platform.EmailSender.CallsFor(id).ShouldBe(1);
        (await platform.GetAsync(_tenant, id)).ShouldNotBeNull().Attempts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Deferred_send_consumes_no_attempt_and_is_delivered_after_the_deferral()
    {
        var id = await platform.SubmitAsync(_tenant, $"jane@{DeferredOnceDomain}");

        var delivered = await platform.WaitForStatusAsync(_tenant, id, "Delivered");

        delivered.Attempts.ShouldHaveSingleItem().Outcome.ShouldBe("Succeeded");
        platform.EmailSender.CallsFor(id).ShouldBe(2); // deferred once (not an attempt), then sent
    }
}
