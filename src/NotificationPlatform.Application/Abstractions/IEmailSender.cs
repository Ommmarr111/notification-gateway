namespace NotificationPlatform.Application.Abstractions;

public interface IEmailSender
{
    /// <summary>Recorded on every delivery attempt (max 50 chars), e.g. "Smtp".</summary>
    string ProviderName { get; }

    /// <summary>
    /// Sends one email. Provider failures are RETURNED (classified as transient or permanent),
    /// never thrown; only cancellation and programming errors escape as exceptions.
    /// </summary>
    Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <param name="NotificationId">
/// Used to derive a deterministic RFC 5322 Message-ID, so every retry of the same
/// notification produces the same header and receivers can de-duplicate.
/// </param>
public sealed record EmailMessage(Guid NotificationId, string To, string Subject, string Body);

public enum EmailSendStatus
{
    Sent,
    TransientFailure,
    PermanentFailure,

    /// <summary>
    /// NOTHING was attempted (e.g. the circuit breaker is open because the provider is down).
    /// Not a delivery attempt: it must not consume the retry budget. Try again after <see cref="EmailSendResult.RetryAfter"/>.
    /// </summary>
    Deferred,
}

public sealed record EmailSendResult
{
    private EmailSendResult(EmailSendStatus status, string? errorCode, string? errorMessage, TimeSpan retryAfter = default, bool isProviderFailure = false)
    {
        Status = status;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
        RetryAfter = retryAfter;
        IsProviderFailure = isProviderFailure;
    }

    public EmailSendStatus Status { get; }

    public string? ErrorCode { get; }

    public string? ErrorMessage { get; }

    /// <summary>Only for <see cref="EmailSendStatus.Deferred"/>.</summary>
    public TimeSpan RetryAfter { get; }

    /// <summary>
    /// The provider itself is unhealthy (unreachable, timing out, refusing us), as opposed to rejecting
    /// this one message or recipient. Only these failures may open the circuit breaker.
    /// </summary>
    public bool IsProviderFailure { get; }

    public static EmailSendResult Sent() => new(EmailSendStatus.Sent, null, null);

    public static EmailSendResult Transient(string code, string? message, bool isProviderFailure = false) =>
        new(EmailSendStatus.TransientFailure, code, message, isProviderFailure: isProviderFailure);

    public static EmailSendResult Permanent(string code, string? message, bool isProviderFailure = false) =>
        new(EmailSendStatus.PermanentFailure, code, message, isProviderFailure: isProviderFailure);

    public static EmailSendResult Deferred(TimeSpan retryAfter, string reason) =>
        new(EmailSendStatus.Deferred, "Deferred", reason, retryAfter);
}
