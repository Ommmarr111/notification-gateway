using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.Notifications.Deliver;

/// <summary>
/// Performs ONE delivery attempt for one message and records the outcome. Transport-agnostic:
/// the caller (e.g. a RabbitMQ consumer) maps the returned outcome to ACK / retry / dead-letter.
/// </summary>
/// <remarks>
/// Delivery is at-least-once. The inbox, the terminal-state guard and optimistic concurrency
/// make duplicates harmless to our STATE; the deterministic Message-ID set by the sender lets
/// receivers de-duplicate the rare double SEND (crash between SMTP 250 and our commit).
/// </remarks>
public sealed class DeliverEmailHandler(
    INotificationRepository notifications,
    IInbox inbox,
    IUnitOfWork unitOfWork,
    IEmailSender emailSender,
    DeliveryOptions options,
    TimeProvider timeProvider)
{
    /// <summary>Inbox consumer name. Part of the processed_messages key: never change it.</summary>
    public const string ConsumerName = "email-delivery";

    public async Task<DeliverEmailResult> HandleAsync(DeliverEmailCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (await inbox.HasProcessedAsync(command.MessageId, ConsumerName, cancellationToken))
        {
            return new DeliverEmailResult(DeliverEmailOutcome.Duplicate);
        }

        var notification = await notifications.GetByIdAsync(command.NotificationId, cancellationToken);
        if (notification is null)
        {
            return new DeliverEmailResult(
                DeliverEmailOutcome.NotFound, Error: $"Notification {command.NotificationId} does not exist.");
        }

        if (notification.IsTerminal)
        {
            // E.g. a manual re-publish of an already delivered notification: never send twice.
            return new DeliverEmailResult(DeliverEmailOutcome.Duplicate, notification.AttemptCount);
        }

        var startedAt = timeProvider.GetUtcNow();
        var result = await emailSender.SendAsync(
            new EmailMessage(
                notification.Id,
                notification.Recipient.Value,
                notification.Content.Subject,
                notification.Content.Body),
            cancellationToken);

        if (result.Status == EmailSendStatus.Deferred)
        {
            // The provider was never contacted: recording an attempt would burn the retry budget
            // during an outage and fail notifications that never had a real chance.
            return new DeliverEmailResult(
                DeliverEmailOutcome.Deferred, notification.AttemptCount, result.ErrorMessage, result.RetryAfter);
        }

        var execution = AttemptExecution.Create(
            command.MessageId, emailSender.ProviderName, startedAt, timeProvider.GetUtcNow());

        DeliverEmailOutcome outcome;
        switch (result.Status)
        {
            case EmailSendStatus.Sent:
                notification.RecordDelivered(execution);
                outcome = DeliverEmailOutcome.Delivered;
                break;

            case EmailSendStatus.TransientFailure:
                notification.RecordTransientFailure(execution, ToError(result), options.MaxAttempts);
                outcome = notification.IsTerminal ? DeliverEmailOutcome.Failed : DeliverEmailOutcome.RetryScheduled;
                break;

            case EmailSendStatus.PermanentFailure:
                notification.RecordPermanentFailure(execution, ToError(result));
                outcome = DeliverEmailOutcome.Failed;
                break;

            default:
                throw new InvalidOperationException($"Unknown send status {result.Status}.");
        }

        // Only a FINAL outcome closes the message. A retry re-uses the same message-id,
        // so marking it now would make the retry look like a duplicate.
        if (notification.IsTerminal)
        {
            inbox.MarkProcessed(command.MessageId, ConsumerName);
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is ConcurrencyConflictException or UniqueConstraintViolationException)
        {
            // A concurrent redelivery of the same message recorded its attempt first.
            // Their write won; ours is discarded and the message is settled.
            return new DeliverEmailResult(DeliverEmailOutcome.Duplicate, notification.AttemptCount);
        }

        return new DeliverEmailResult(outcome, notification.AttemptCount, notification.LastError);
    }

    private static DeliveryError ToError(EmailSendResult result) =>
        DeliveryError.Create(result.ErrorCode ?? "Unknown", result.ErrorMessage);
}
