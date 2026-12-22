using Microsoft.Extensions.Time.Testing;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Notifications.Deliver;
using NotificationPlatform.Application.Notifications.Submit;
using NotificationPlatform.Application.UnitTests.Fakes;
using NotificationPlatform.Domain.Notifications;
using static NotificationPlatform.Application.UnitTests.TestData;

namespace NotificationPlatform.Application.UnitTests.Notifications;

public sealed class DeliverEmailHandlerTests
{
    private const int MaxAttempts = 3;

    private readonly InMemoryStore _store = new();
    private readonly FakeEmailSender _sender = new();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly DeliverEmailHandler _handler;
    private readonly Guid _messageId = Guid.CreateVersion7();

    public DeliverEmailHandlerTests()
    {
        _handler = new DeliverEmailHandler(
            _store, _store, _store, _sender, new DeliveryOptions { MaxAttempts = MaxAttempts }, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Notification> GivenNotification()
    {
        var submit = new SubmitNotificationHandler(_store, _store, _store, new FakeRateLimiter(), _time);
        var result = await submit.HandleAsync(Submit(), Ct);
        return _store.Notifications.Single(n => n.Id == result.NotificationId);
    }

    private Task<DeliverEmailResult> Deliver(Notification notification) =>
        _handler.HandleAsync(new DeliverEmailCommand(_messageId, notification.Id), Ct);

    private bool InboxContainsMessage => _store.ProcessedMessages.Contains((_messageId, DeliverEmailHandler.ConsumerName));

    [Fact]
    public async Task Success_sends_the_email_records_delivery_and_closes_the_message()
    {
        var notification = await GivenNotification();

        var result = await Deliver(notification);

        result.ShouldBe(new DeliverEmailResult(DeliverEmailOutcome.Delivered, 1));
        var sent = _sender.Sent.ShouldHaveSingleItem();
        sent.ShouldBe(new EmailMessage(notification.Id, "jane@example.com", "Welcome", "Hello Jane"));

        notification.Status.ShouldBe(NotificationStatus.Delivered);
        var attempt = notification.Attempts.ShouldHaveSingleItem();
        attempt.MessageId.ShouldBe(_messageId);
        attempt.Provider.ShouldBe("Fake");
        InboxContainsMessage.ShouldBeTrue();
    }

    [Fact]
    public async Task Transient_failure_with_budget_left_schedules_a_retry_and_keeps_the_message_open()
    {
        var notification = await GivenNotification();
        _sender.Returns(EmailSendResult.Transient("451", "try later"));

        var result = await Deliver(notification);

        result.Outcome.ShouldBe(DeliverEmailOutcome.RetryScheduled);
        result.AttemptNumber.ShouldBe(1);
        notification.Status.ShouldBe(NotificationStatus.Retrying);
        notification.LastError.ShouldBe("451: try later");
        InboxContainsMessage.ShouldBeFalse(); // the retry re-uses this message id
    }

    [Fact]
    public async Task Retry_of_the_same_message_is_not_treated_as_a_duplicate()
    {
        var notification = await GivenNotification();
        _sender.Returns(EmailSendResult.Transient("451", "try later"), EmailSendResult.Sent());

        await Deliver(notification);
        var retry = await Deliver(notification);

        retry.ShouldBe(new DeliverEmailResult(DeliverEmailOutcome.Delivered, 2));
        notification.Attempts.Select(a => a.Outcome)
            .ShouldBe([DeliveryOutcome.TransientFailure, DeliveryOutcome.Succeeded]);
    }

    [Fact]
    public async Task Transient_failure_on_the_last_attempt_fails_the_notification()
    {
        var notification = await GivenNotification();
        _sender.Returns(
            EmailSendResult.Transient("451", "1"),
            EmailSendResult.Transient("451", "2"),
            EmailSendResult.Transient("451", "3"));

        await Deliver(notification);
        await Deliver(notification);
        var last = await Deliver(notification);

        last.Outcome.ShouldBe(DeliverEmailOutcome.Failed);
        last.AttemptNumber.ShouldBe(MaxAttempts);
        notification.Status.ShouldBe(NotificationStatus.Failed);
        InboxContainsMessage.ShouldBeTrue();
    }

    [Fact]
    public async Task Permanent_failure_fails_immediately()
    {
        var notification = await GivenNotification();
        _sender.Returns(EmailSendResult.Permanent("550", "no such user"));

        var result = await Deliver(notification);

        result.ShouldBe(new DeliverEmailResult(DeliverEmailOutcome.Failed, 1, "550: no such user"));
        notification.Status.ShouldBe(NotificationStatus.Failed);
        InboxContainsMessage.ShouldBeTrue();
    }

    [Fact]
    public async Task Already_processed_message_is_skipped_without_sending()
    {
        var notification = await GivenNotification();
        await Deliver(notification);

        var redelivery = await Deliver(notification);

        redelivery.Outcome.ShouldBe(DeliverEmailOutcome.Duplicate);
        _sender.Sent.Count.ShouldBe(1);
        notification.AttemptCount.ShouldBe(1);
    }

    [Fact]
    public async Task Different_message_for_an_already_terminal_notification_is_skipped_without_sending()
    {
        var notification = await GivenNotification();
        await Deliver(notification);

        var republished = await _handler.HandleAsync(new DeliverEmailCommand(Guid.CreateVersion7(), notification.Id), Ct);

        republished.Outcome.ShouldBe(DeliverEmailOutcome.Duplicate);
        _sender.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Unknown_notification_is_reported_as_not_found()
    {
        var result = await _handler.HandleAsync(new DeliverEmailCommand(_messageId, Guid.CreateVersion7()), Ct);

        result.Outcome.ShouldBe(DeliverEmailOutcome.NotFound);
        _sender.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task Losing_a_concurrent_write_settles_the_message_as_a_duplicate()
    {
        var notification = await GivenNotification();
        _store.FailNextSaveWith = new ConcurrencyConflictException(new InvalidOperationException());

        var result = await Deliver(notification);

        result.Outcome.ShouldBe(DeliverEmailOutcome.Duplicate);
        InboxContainsMessage.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_message_redelivered_after_a_crash_is_dead_lettered_not_acked(bool permanent)
    {
        // The failure was committed, then the worker died before the broker saw the NACK.
        var notification = await GivenNotification();
        _sender.Returns(permanent
            ? [EmailSendResult.Permanent("550", "no such user")]
            : [.. Enumerable.Repeat(EmailSendResult.Transient("451", "later"), MaxAttempts)]);
        DeliverEmailResult failed;
        do
        {
            failed = await Deliver(notification);
        }
        while (failed.Outcome == DeliverEmailOutcome.RetryScheduled);
        var sends = _sender.Sent.Count;

        var redelivery = await Deliver(notification);

        failed.Outcome.ShouldBe(DeliverEmailOutcome.Failed);
        redelivery.ShouldBe(failed); // Failed → dead-letter; Duplicate would ACK and lose it
        _sender.Sent.Count.ShouldBe(sends);
        notification.AttemptCount.ShouldBe(sends);
    }

    [Fact]
    public async Task Failed_message_stays_a_duplicate_once_a_replay_has_reopened_the_notification()
    {
        var notification = await GivenNotification();
        _sender.Returns([.. Enumerable.Repeat(EmailSendResult.Transient("451", "later"), MaxAttempts)]);
        for (var i = 0; i < MaxAttempts; i++)
        {
            await Deliver(notification);
        }

        notification.Reopen(_time.GetUtcNow()); // the replay message owns the next attempt

        (await Deliver(notification)).Outcome.ShouldBe(DeliverEmailOutcome.Duplicate);
        _sender.Sent.Count.ShouldBe(MaxAttempts);
    }

    [Fact]
    public async Task Different_message_for_a_failed_notification_is_a_duplicate()
    {
        var notification = await GivenNotification();
        _sender.Returns(EmailSendResult.Permanent("550", "no such user"));
        await Deliver(notification);

        var other = await _handler.HandleAsync(new DeliverEmailCommand(Guid.CreateVersion7(), notification.Id), Ct);

        other.Outcome.ShouldBe(DeliverEmailOutcome.Duplicate);
    }

    [Fact]
    public async Task Losing_a_concurrent_write_to_a_failure_still_dead_letters_the_message()
    {
        // The winner's channel may be gone, so its NACK can't be relied on. The fake shares one instance,
        // so the "winner" is the failure this very attempt recorded.
        var notification = await GivenNotification();
        _sender.Returns(EmailSendResult.Permanent("550", "no such user"));
        _store.FailNextSaveWith = new ConcurrencyConflictException(new InvalidOperationException());

        (await Deliver(notification)).Outcome.ShouldBe(DeliverEmailOutcome.Failed);
    }

    [Fact]
    public async Task Shutdown_during_a_send_still_records_the_outcome()
    {
        var notification = await GivenNotification();
        using var shutdown = new CancellationTokenSource();
        _sender.OnSend = shutdown.Cancel;

        var result = await _handler.HandleAsync(new DeliverEmailCommand(_messageId, notification.Id), shutdown.Token);

        result.Outcome.ShouldBe(DeliverEmailOutcome.Delivered);
        InboxContainsMessage.ShouldBeTrue(); // otherwise the redelivery would send it again
    }

    [Fact]
    public async Task Attempt_timing_comes_from_the_time_provider()
    {
        var notification = await GivenNotification();
        _time.AutoAdvanceAmount = TimeSpan.FromMilliseconds(40);

        await Deliver(notification);

        var attempt = notification.Attempts.ShouldHaveSingleItem();
        attempt.StartedAt.ShouldBeGreaterThanOrEqualTo(Now);
        attempt.CompletedAt.ShouldBe(attempt.StartedAt + TimeSpan.FromMilliseconds(40));
    }

    [Fact]
    public async Task Deferred_send_records_no_attempt_and_keeps_the_budget()
    {
        var notification = await GivenNotification();
        _sender.Returns(EmailSendResult.Deferred(TimeSpan.FromSeconds(30), "circuit open"));

        var result = await Deliver(notification);

        result.ShouldBe(new DeliverEmailResult(DeliverEmailOutcome.Deferred, 0, "circuit open", TimeSpan.FromSeconds(30)));
        notification.Status.ShouldBe(NotificationStatus.Pending);
        notification.Attempts.ShouldBeEmpty();
        InboxContainsMessage.ShouldBeFalse();
        _store.SaveCount.ShouldBe(1); // only the original submit
    }

    [Fact]
    public async Task Deferrals_never_exhaust_the_retry_budget()
    {
        var notification = await GivenNotification();
        _sender.Returns(Enumerable.Repeat(EmailSendResult.Deferred(TimeSpan.FromSeconds(1), "open"), 10).ToArray());

        for (var i = 0; i < 10; i++)
        {
            (await Deliver(notification)).Outcome.ShouldBe(DeliverEmailOutcome.Deferred);
        }

        (await Deliver(notification)).Outcome.ShouldBe(DeliverEmailOutcome.Delivered);
        notification.AttemptCount.ShouldBe(1);
    }
}
