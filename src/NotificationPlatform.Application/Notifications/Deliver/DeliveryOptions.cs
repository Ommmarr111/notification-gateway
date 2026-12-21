namespace NotificationPlatform.Application.Notifications.Deliver;

public sealed class DeliveryOptions
{
    public const string SectionName = "Delivery";

    /// <summary>Total attempt budget per notification, first try included.</summary>
    public int MaxAttempts { get; set; } = 5;
}
