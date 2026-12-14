using NotificationPlatform.Domain.Common;

namespace NotificationPlatform.Domain.Notifications.ValueObjects;

/// <summary>
/// Client-supplied key making POST /api/notifications safe to retry.
/// Opaque to us: never trimmed or case-folded (two keys differing only in case ARE different keys).
/// Restricted to visible ASCII (0x21-0x7E) so it is safe in headers, logs and SQL tooling.
/// </summary>
public sealed record IdempotencyKey
{
    public const int MaxLength = 100;

    private IdempotencyKey(string value) => Value = value;

    public string Value { get; }

    public static IdempotencyKey Create(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            throw new DomainException(
                NotificationErrors.InvalidIdempotencyKey,
                $"Idempotency key must be 1-{MaxLength} characters.");
        }

        if (!value.All(c => c is >= '!' and <= '~'))
        {
            throw new DomainException(
                NotificationErrors.InvalidIdempotencyKey,
                "Idempotency key may only contain visible ASCII characters (no whitespace).");
        }

        return new IdempotencyKey(value);
    }

    public override string ToString() => Value;
}
