using NotificationPlatform.Domain.Common;
using NotificationPlatform.Domain.Notifications;
using static NotificationPlatform.Domain.UnitTests.TestData;

namespace NotificationPlatform.Domain.UnitTests.Notifications;

public sealed class NotificationTests
{
    private const int MaxAttempts = 3;

    // ── Creation ────────────────────────────────────────────────────────────

    [Fact]
    public void Create_starts_pending_with_no_attempts()
    {
        var notification = NewNotification();

        notification.Status.ShouldBe(NotificationStatus.Pending);
        notification.Channel.ShouldBe(Channel.Email);
        notification.AttemptCount.ShouldBe(0);
        notification.Attempts.ShouldBeEmpty();
        notification.IsTerminal.ShouldBeFalse();
        notification.DeliveredAt.ShouldBeNull();
        notification.FailedAt.ShouldBeNull();
        notification.LastError.ShouldBeNull();
        notification.CreatedAt.ShouldBe(Now);
        notification.UpdatedAt.ShouldBe(Now);
    }

    [Fact]
    public void Create_assigns_a_time_ordered_uuid_v7()
    {
        var first = NewNotification(Now);
        var second = NewNotification(Now.AddMilliseconds(5));

        first.Id.Version.ShouldBe(7);
        first.Id.CompareTo(second.Id).ShouldBeLessThan(0);
    }

    [Fact]
    public void Create_normalizes_timestamps_to_utc()
    {
        var cairoTime = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.FromHours(2));

        var notification = NewNotification(cairoTime);

        notification.CreatedAt.Offset.ShouldBe(TimeSpan.Zero);
        notification.CreatedAt.ShouldBe(cairoTime); // same instant
    }

    // ── Idempotency replay detection ───────────────────────────────────────

    [Fact]
    public void IsSameRequestAs_is_true_for_an_identical_payload_hash()
    {
        NewNotification().IsSameRequestAs(Fingerprint()).ShouldBeTrue();
    }

    [Fact]
    public void IsSameRequestAs_is_false_when_the_key_is_reused_for_a_different_payload()
    {
        NewNotification().IsSameRequestAs(Fingerprint("a different body")).ShouldBeFalse();
    }

    // ── Success path ────────────────────────────────────────────────────────

    [Fact]
    public void RecordDelivered_moves_to_delivered_and_records_attempt()
    {
        var notification = NewNotification();
        var execution = Execution();

        notification.RecordDelivered(execution);

        notification.Status.ShouldBe(NotificationStatus.Delivered);
        notification.IsTerminal.ShouldBeTrue();
        notification.DeliveredAt.ShouldBe(execution.CompletedAt);
        notification.UpdatedAt.ShouldBe(execution.CompletedAt);
        notification.AttemptCount.ShouldBe(1);

        var attempt = notification.Attempts.ShouldHaveSingleItem();
        attempt.NotificationId.ShouldBe(notification.Id);
        attempt.AttemptNumber.ShouldBe(1);
        attempt.MessageId.ShouldBe(MessageId);
        attempt.Provider.ShouldBe("Smtp");
        attempt.Outcome.ShouldBe(DeliveryOutcome.Succeeded);
        attempt.ErrorCode.ShouldBeNull();
        attempt.ErrorMessage.ShouldBeNull();
    }

    [Fact]
    public void Delivery_after_retries_clears_last_error()
    {
        var notification = NewNotification();
        notification.RecordTransientFailure(Execution(1), Transient(), MaxAttempts);

        notification.RecordDelivered(Execution(10));

        notification.Status.ShouldBe(NotificationStatus.Delivered);
        notification.LastError.ShouldBeNull();
        notification.Attempts.Select(a => a.AttemptNumber).ShouldBe([1, 2]);
    }

    // ── Transient failures & retry budget ──────────────────────────────────

    [Fact]
    public void Transient_failure_within_budget_moves_to_retrying()
    {
        var notification = NewNotification();

        notification.RecordTransientFailure(Execution(), Transient(), MaxAttempts);

        notification.Status.ShouldBe(NotificationStatus.Retrying);
        notification.IsTerminal.ShouldBeFalse();
        notification.FailedAt.ShouldBeNull();
        notification.LastError.ShouldBe("451: Temporary local problem");

        var attempt = notification.Attempts.ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe(DeliveryOutcome.TransientFailure);
        attempt.ErrorCode.ShouldBe("451");
    }

    [Fact]
    public void Transient_failure_that_exhausts_the_budget_moves_to_failed()
    {
        var notification = NewNotification();

        for (var i = 1; i <= MaxAttempts; i++)
        {
            notification.RecordTransientFailure(Execution(i * 10), Transient(), MaxAttempts);
        }

        notification.Status.ShouldBe(NotificationStatus.Failed);
        notification.IsTerminal.ShouldBeTrue();
        notification.FailedAt.ShouldBe(notification.Attempts[^1].CompletedAt);
        notification.AttemptCount.ShouldBe(MaxAttempts);
        notification.Attempts.Select(a => a.AttemptNumber).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public void A_budget_of_one_means_the_first_transient_failure_is_final()
    {
        var notification = NewNotification();

        notification.RecordTransientFailure(Execution(), Transient(), maxAttempts: 1);

        notification.Status.ShouldBe(NotificationStatus.Failed);
    }

    [Fact]
    public void Retries_of_the_same_broker_message_share_the_message_id()
    {
        // The retry path republishes with the SAME AMQP message-id; attempts must accept that.
        var notification = NewNotification();

        notification.RecordTransientFailure(Execution(1), Transient(), MaxAttempts);
        notification.RecordTransientFailure(Execution(2), Transient(), MaxAttempts);

        notification.Attempts.Select(a => a.MessageId).Distinct().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Transient_failure_rejects_a_non_positive_budget(int maxAttempts)
    {
        var notification = NewNotification();

        Should.Throw<ArgumentOutOfRangeException>(
            () => notification.RecordTransientFailure(Execution(), Transient(), maxAttempts));

        notification.Attempts.ShouldBeEmpty(); // nothing half-applied
    }

    // ── Permanent failures ─────────────────────────────────────────────────

    [Fact]
    public void Permanent_failure_moves_straight_to_failed_regardless_of_budget()
    {
        var notification = NewNotification();
        var execution = Execution();

        notification.RecordPermanentFailure(execution, Permanent());

        notification.Status.ShouldBe(NotificationStatus.Failed);
        notification.FailedAt.ShouldBe(execution.CompletedAt);
        notification.LastError.ShouldBe("550: Mailbox unavailable");
        notification.Attempts.ShouldHaveSingleItem().Outcome.ShouldBe(DeliveryOutcome.PermanentFailure);
    }

    // ── Terminal states are final ──────────────────────────────────────────

    public static TheoryData<string, Action<Notification>> TerminalTransitions => new()
    {
        { "delivered", n => n.RecordDelivered(Execution()) },
        { "permanently failed", n => n.RecordPermanentFailure(Execution(), Permanent()) },
        { "retry budget exhausted", n => n.RecordTransientFailure(Execution(), Transient(), maxAttempts: 1) },
    };

    private static readonly (string Name, Action<Notification> Record)[] AllRecordings =
    [
        ("delivered", n => n.RecordDelivered(Execution(99))),
        ("transient", n => n.RecordTransientFailure(Execution(99), Transient(), MaxAttempts)),
        ("permanent", n => n.RecordPermanentFailure(Execution(99), Permanent())),
    ];

    [Theory]
    [MemberData(nameof(TerminalTransitions))]
    public void Terminal_notification_rejects_every_further_attempt(string reason, Action<Notification> makeTerminal)
    {
        foreach (var (name, record) in AllRecordings)
        {
            var notification = NewNotification();
            makeTerminal(notification);
            var statusBefore = notification.Status;
            var attemptsBefore = notification.AttemptCount;

            var ex = Should.Throw<DomainException>(() => record(notification), $"{reason} then {name}");

            ex.Code.ShouldBe(NotificationErrors.AlreadyTerminal);
            notification.Status.ShouldBe(statusBefore);
            notification.AttemptCount.ShouldBe(attemptsBefore);
        }
    }

    // ── Encapsulation ──────────────────────────────────────────────────────

    [Fact]
    public void Attempts_cannot_be_mutated_from_outside_the_aggregate()
    {
        var notification = NewNotification();

        var asCollection = notification.Attempts as ICollection<DeliveryAttempt>;

        asCollection.ShouldNotBeNull().IsReadOnly.ShouldBeTrue();
    }

    [Fact]
    public void LastError_is_truncated_to_the_column_width()
    {
        var notification = NewNotification();
        var verbose = Domain.Notifications.ValueObjects.DeliveryError.Create("451", new string('x', 2000));

        notification.RecordPermanentFailure(Execution(), verbose);

        notification.LastError.ShouldNotBeNull().Length.ShouldBe(Notification.MaxLastErrorLength);
        notification.LastError.ShouldStartWith("451: ");
    }
}
