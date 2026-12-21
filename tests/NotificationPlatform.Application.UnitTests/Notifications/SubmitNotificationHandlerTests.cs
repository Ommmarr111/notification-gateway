using Microsoft.Extensions.Time.Testing;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Contracts;
using NotificationPlatform.Application.Notifications.Submit;
using NotificationPlatform.Application.UnitTests.Fakes;
using NotificationPlatform.Domain.Common;
using NotificationPlatform.Domain.Notifications;
using static NotificationPlatform.Application.UnitTests.TestData;

namespace NotificationPlatform.Application.UnitTests.Notifications;

public sealed class SubmitNotificationHandlerTests
{
    private readonly InMemoryStore _store = new();
    private readonly FakeRateLimiter _limiter = new();
    private readonly SubmitNotificationHandler _handler;

    public SubmitNotificationHandlerTests()
    {
        _handler = new SubmitNotificationHandler(_store, _store, _store, _limiter, new FakeTimeProvider(Now));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task New_request_creates_a_pending_notification_and_enqueues_one_message_atomically()
    {
        var result = await _handler.HandleAsync(Submit(), Ct);

        result.Status.ShouldBe(SubmitNotificationStatus.Accepted);
        _store.SaveCount.ShouldBe(1);

        var notification = _store.Notifications.ShouldHaveSingleItem();
        notification.Id.ShouldBe(result.NotificationId);
        notification.Status.ShouldBe(NotificationStatus.Pending);
        notification.TenantId.Value.ShouldBe("acme");
        notification.CreatedAt.ShouldBe(Now);

        var message = _store.PublishedMessages.ShouldHaveSingleItem().ShouldBeOfType<EmailNotificationRequestedV1>();
        message.NotificationId.ShouldBe(notification.Id);
        message.TenantId.ShouldBe("acme");
    }

    [Fact]
    public async Task Same_key_and_same_request_is_a_replay_that_writes_nothing()
    {
        var first = await _handler.HandleAsync(Submit(), Ct);

        var second = await _handler.HandleAsync(Submit(), Ct);

        second.ShouldBe(SubmitNotificationResult.Replayed(first.NotificationId));
        _store.SaveCount.ShouldBe(1);
        _store.Notifications.Count.ShouldBe(1);
        _store.PublishedMessages.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Replay_ignores_formatting_differences_that_normalize_away()
    {
        var first = await _handler.HandleAsync(Submit(subject: "Welcome"), Ct);

        var second = await _handler.HandleAsync(Submit(subject: "  Welcome  ", recipient: " jane@example.com "), Ct);

        second.ShouldBe(SubmitNotificationResult.Replayed(first.NotificationId));
    }

    [Fact]
    public async Task Same_key_with_a_different_request_is_a_mismatch()
    {
        var first = await _handler.HandleAsync(Submit(body: "Hello Jane"), Ct);

        var second = await _handler.HandleAsync(Submit(body: "Hello John"), Ct);

        second.Status.ShouldBe(SubmitNotificationStatus.IdempotencyKeyMismatch);
        second.NotificationId.ShouldBe(first.NotificationId);
        _store.Notifications.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Idempotency_keys_are_scoped_per_tenant()
    {
        var acme = await _handler.HandleAsync(Submit(tenant: "acme"), Ct);

        var globex = await _handler.HandleAsync(Submit(tenant: "globex"), Ct);

        globex.Status.ShouldBe(SubmitNotificationStatus.Accepted);
        globex.NotificationId.ShouldNotBe(acme.NotificationId);
    }

    [Fact]
    public async Task Losing_a_concurrent_race_returns_the_winners_notification()
    {
        var winner = Notification.Create(
            Domain.Notifications.ValueObjects.TenantId.Create("acme"),
            Domain.Notifications.ValueObjects.IdempotencyKey.Create("key-1"),
            RequestFingerprinter.Compute(
                Channel.Email,
                Domain.Notifications.ValueObjects.EmailAddress.Create("jane@example.com"),
                Domain.Notifications.ValueObjects.EmailContent.Create("Welcome", "Hello Jane")),
            Domain.Notifications.ValueObjects.EmailAddress.Create("jane@example.com"),
            Domain.Notifications.ValueObjects.EmailContent.Create("Welcome", "Hello Jane"),
            Now);
        _store.FailNextSaveWith = new UniqueConstraintViolationException(
            "uq_notifications_tenant_idempotency_key", new InvalidOperationException());
        _store.BeforeFailedSave = () => _store.Notifications.Add(winner);

        var result = await _handler.HandleAsync(Submit(), Ct);

        result.ShouldBe(SubmitNotificationResult.Replayed(winner.Id));
        _store.PublishedMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Unrelated_unique_violation_is_rethrown()
    {
        _store.FailNextSaveWith = new UniqueConstraintViolationException("pk_something", new InvalidOperationException());

        await Should.ThrowAsync<UniqueConstraintViolationException>(() => _handler.HandleAsync(Submit(), Ct));
    }

    [Theory]
    [InlineData(null, "key", "jane@example.com", "s", "b", NotificationErrors.InvalidTenantId)]
    [InlineData("acme", "", "jane@example.com", "s", "b", NotificationErrors.InvalidIdempotencyKey)]
    [InlineData("acme", "key", "not-an-email", "s", "b", NotificationErrors.InvalidRecipient)]
    [InlineData("acme", "key", "jane@example.com", "", "b", NotificationErrors.InvalidSubject)]
    [InlineData("acme", "key", "jane@example.com", "s", " ", NotificationErrors.InvalidBody)]
    public async Task Invalid_input_is_rejected_with_a_stable_error_code(
        string? tenant, string? key, string? recipient, string? subject, string? body, string expectedCode)
    {
        var ex = await Should.ThrowAsync<DomainException>(
            () => _handler.HandleAsync(new SubmitNotificationCommand(tenant, key, recipient, subject, body), Ct));

        ex.Code.ShouldBe(expectedCode);
        _store.SaveCount.ShouldBe(0);
    }

    // ── Rate limiting ──────────────────────────────────────────────────────

    [Fact]
    public async Task New_request_is_metered_per_tenant_and_channel()
    {
        await _handler.HandleAsync(Submit(tenant: "acme"), Ct);

        var call = _limiter.Calls.ShouldHaveSingleItem();
        call.Tenant.Value.ShouldBe("acme");
        call.Channel.ShouldBe(Channel.Email);
    }

    [Fact]
    public async Task Rate_limited_request_stores_and_enqueues_nothing()
    {
        _limiter.Decision = RateLimitDecision.RateLimited(TimeSpan.FromSeconds(2));

        var result = await _handler.HandleAsync(Submit(), Ct);

        result.Status.ShouldBe(SubmitNotificationStatus.RateLimited);
        result.RateLimit.ShouldBe(RateLimitDecision.RateLimited(TimeSpan.FromSeconds(2)));
        _store.SaveCount.ShouldBe(0);
        _store.PublishedMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Replays_are_not_metered_so_they_succeed_even_when_the_tenant_is_limited()
    {
        var first = await _handler.HandleAsync(Submit(), Ct);
        _limiter.Decision = RateLimitDecision.QuotaExceeded(TimeSpan.FromHours(3));

        var replay = await _handler.HandleAsync(Submit(), Ct);
        var mismatch = await _handler.HandleAsync(Submit(body: "other"), Ct);

        replay.ShouldBe(SubmitNotificationResult.Replayed(first.NotificationId));
        mismatch.Status.ShouldBe(SubmitNotificationStatus.IdempotencyKeyMismatch);
        _limiter.Calls.Count.ShouldBe(1);
    }
}
