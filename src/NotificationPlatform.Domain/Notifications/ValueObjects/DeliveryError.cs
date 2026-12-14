namespace NotificationPlatform.Domain.Notifications.ValueObjects;

/// <summary>
/// Why a delivery attempt failed. <see cref="Code"/> is short and groupable
/// (e.g. SMTP "451", "Timeout", "InvalidRecipient"); <see cref="Message"/> is free text.
/// </summary>
public sealed record DeliveryError
{
    public const int MaxCodeLength = 50;
    public const int MaxMessageLength = 2000;

    private DeliveryError(string code, string message)
    {
        Code = code;
        Message = message;
    }

    public string Code { get; }

    public string Message { get; }

    /// <remarks>
    /// The message is TRUNCATED, not rejected: failing to record a failure because the
    /// provider returned a verbose error would lose exactly the data we need for debugging.
    /// </remarks>
    public static DeliveryError Create(string code, string? message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(code.Length, MaxCodeLength, nameof(code));

        var text = string.IsNullOrWhiteSpace(message) ? "(no detail provided)" : message.Trim();
        if (text.Length > MaxMessageLength)
        {
            text = text[..MaxMessageLength];
        }

        return new DeliveryError(code, text);
    }

    public override string ToString() => $"{Code}: {Message}";
}
