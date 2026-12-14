using NotificationPlatform.Domain.Common;

namespace NotificationPlatform.Domain.Notifications.ValueObjects;

/// <summary>
/// Identifies the calling tenant. Scopes idempotency keys now and quotas/rate limits in Phase 2.
/// Restricted to a URL/log/metric-label-safe alphabet: <c>[A-Za-z0-9._-]</c>, starting alphanumeric.
/// </summary>
public sealed record TenantId
{
    public const int MaxLength = 100;

    private TenantId(string value) => Value = value;

    public string Value { get; }

    public static TenantId Create(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            throw new DomainException(
                NotificationErrors.InvalidTenantId,
                $"Tenant id must be 1-{MaxLength} characters.");
        }

        if (!char.IsAsciiLetterOrDigit(value[0]) || !value.All(IsAllowed))
        {
            throw new DomainException(
                NotificationErrors.InvalidTenantId,
                "Tenant id may only contain ASCII letters, digits, '.', '_' or '-', and must start with a letter or digit.");
        }

        return new TenantId(value);
    }

    public override string ToString() => Value;

    private static bool IsAllowed(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';
}
