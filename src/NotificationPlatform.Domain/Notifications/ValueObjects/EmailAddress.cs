using System.Net.Mail;
using NotificationPlatform.Domain.Common;

namespace NotificationPlatform.Domain.Notifications.ValueObjects;

/// <summary>
/// A bare email address (<c>local@domain</c>). Display-name forms such as
/// <c>"Jane" &lt;jane@example.com&gt;</c> are rejected: the API takes an address, not a header value.
/// </summary>
public sealed record EmailAddress
{
    /// <summary>Column width. (RFC 5321 effectively caps usable addresses at 254.)</summary>
    public const int MaxLength = 320;

    private EmailAddress(string value) => Value = value;

    public string Value { get; }

    public static EmailAddress Create(string? value)
    {
        var candidate = value?.Trim();

        if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxLength)
        {
            throw Invalid($"Recipient must be 1-{MaxLength} characters.");
        }

        // Explicit CR/LF check: header injection must be impossible regardless of parser quirks.
        if (candidate.AsSpan().ContainsAny('\r', '\n'))
        {
            throw Invalid("Recipient must not contain line breaks.");
        }

        if (!MailAddress.TryCreate(candidate, out var parsed)
            || parsed.DisplayName.Length != 0
            || !string.Equals(parsed.Address, candidate, StringComparison.Ordinal))
        {
            throw Invalid("Recipient is not a valid email address.");
        }

        return new EmailAddress(candidate);
    }

    public override string ToString() => Value;

    private static DomainException Invalid(string message) =>
        new(NotificationErrors.InvalidRecipient, message);
}
