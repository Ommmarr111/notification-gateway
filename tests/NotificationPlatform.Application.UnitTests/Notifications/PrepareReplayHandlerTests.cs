using Microsoft.Extensions.Time.Testing;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Notifications.Deliver;
using NotificationPlatform.Application.Notifications.Replay;
using NotificationPlatform.Application.Notifications.Submit;
using NotificationPlatform.Application.UnitTests.Fakes;
using NotificationPlatform.Domain.Notifications;
using static NotificationPlatform.Application.UnitTests.TestData;

namespace NotificationPlatform.Application.UnitTests.Notifications;

public sealed class PrepareReplayHandlerTests
{
    private readonly InMemoryStore _store = new();
    private readonly FakeEmailSender _sender = new();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly PrepareReplayHandler _handler;

    public PrepareReplayHandlerTests()
    {
        _handler = new PrepareReplayHandler(_store, _store, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Notification> GivenNotification(params EmailSendResult[] sendResults)
    {
        var submit = new SubmitNotificationHandler(_store, _store, _store, new FakeRateLimiter(), _time);
        var id = (await submit.HandleAsync(Submit(), Ct)).NotificationId;
        _sender.Returns(sendResults);

        var deliver = new DeliverEmailHandler(_store, _store, _store, _sender, new DeliveryOptions { MaxAttempts = sendResults.Length }, _time);
        foreach (var _ in sendResults)
        {
            await deliver.HandleAsync(new DeliverEmailCommand(Guid.CreateVersion7(), id), Ct);
        }

        return _store.Notifications.Single(n => n.Id == id);
    }

    [Fact]
    public async Task Transient_exhausted_notification_is_reopened_and_replayed()
    {
        var notification = await GivenNotification(EmailSendResult.Transient("421", "down"), EmailSendResult.Transient("421", "down"));
        notification.Status.ShouldBe(NotificationStatus.Failed);
        var savesBefore = _store.SaveCount;

        var result = await _handler.HandleAsync(notification.Id, Ct);

        result.ShouldBe(new PrepareReplayResult(ReplayDecision.Replay, 2));
        notification.Status.ShouldBe(NotificationStatus.Retrying);
        _store.SaveCount.ShouldBe(savesBefore + 1); // reopen committed BEFORE the message is re-published
    }

    [Fact]
    public async Task Permanent_failure_is_not_replayable()
    {
        var notification = await GivenNotification(EmailSendResult.Permanent("550", "no such user"));

        (await _handler.HandleAsync(notification.Id, Ct)).Decision.ShouldBe(ReplayDecision.NotReplayable);
        notification.Status.ShouldBe(NotificationStatus.Failed);
    }

    [Fact]
    public async Task Delivered_notification_makes_the_dead_letter_obsolete()
    {
        var notification = await GivenNotification(EmailSendResult.Sent());

        (await _handler.HandleAsync(notification.Id, Ct)).Decision.ShouldBe(ReplayDecision.AlreadyDelivered);
    }

    [Fact]
    public async Task Open_notification_is_replayed_without_changes()
    {
        var notification = await GivenNotification();
        var savesBefore = _store.SaveCount;

        (await _handler.HandleAsync(notification.Id, Ct)).ShouldBe(new PrepareReplayResult(ReplayDecision.Replay, 0));
        _store.SaveCount.ShouldBe(savesBefore);
    }

    [Fact]
    public async Task Unknown_notification_is_not_found()
    {
        (await _handler.HandleAsync(Guid.CreateVersion7(), Ct)).Decision.ShouldBe(ReplayDecision.NotFound);
    }
}
