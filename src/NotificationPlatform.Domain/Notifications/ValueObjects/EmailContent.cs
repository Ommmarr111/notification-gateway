using NotificationPlatform.Domain.Common;

namespace NotificationPlatform.Domain.Notifications.ValueObjects;

/// <summary>Subject + plain-text body of an email notification.</summary>
public sealed record EmailContent
{
    public const int MaxSubjectLength = 500;
    public const int MaxBodyLength = 100_000;

    private EmailContent(string subject, string body)
    {
        Subject = subject;
        Body = body;
    }

    public string Subject { get; }

    public string Body { get; }

    public static EmailContent Create(string? subject, string? body)
    {
        var trimmedSubject = subject?.Trim();

        if (string.IsNullOrEmpty(trimmedSubject) || trimmedSubject.Length > MaxSubjectLength)
        {
            throw new DomainException(
                NotificationErrors.InvalidSubject,
                $"Subject must be 1-{MaxSubjectLength} characters.");
        }

        // The subject becomes an SMTP header: a line break would allow header injection.
        if (trimmedSubject.AsSpan().ContainsAny('\r', '\n'))
        {
            throw new DomainException(
                NotificationErrors.InvalidSubject,
                "Subject must not contain line breaks.");
        }

        // Body is NOT trimmed: leading/trailing whitespace can be meaningful formatting.
        if (string.IsNullOrWhiteSpace(body) || body.Length > MaxBodyLength)
        {
            throw new DomainException(
                NotificationErrors.InvalidBody,
                $"Body must be non-blank and at most {MaxBodyLength} characters.");
        }

        return new EmailContent(trimmedSubject, body);
    }

    // Don't dump potentially large / sensitive bodies into logs via ToString().
    public override string ToString() => $"EmailContent {{ Subject = {Subject}, BodyLength = {Body.Length} }}";
}
