using System.ComponentModel.DataAnnotations;

namespace NotificationPlatform.Infrastructure.Outbox;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    [Range(1, 1000)]
    public int BatchSize { get; set; } = 30;

    /// <summary>ONE deadline for the whole batch (publish + confirms), not per message.</summary>
    public TimeSpan PublishTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Sleep when the last batch was not full (nothing more to do right now).</summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxPublishBackoff { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Pause after an infrastructure error (DB/broker down) before trying again.</summary>
    public TimeSpan ErrorBackoff { get; set; } = TimeSpan.FromSeconds(5);
}
