using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace NotificationPlatform.Infrastructure.Observability;

/// <summary>
/// The platform's own ActivitySource and Meter. BCL types only (System.Diagnostics), so the code
/// emitting telemetry doesn't depend on OpenTelemetry; the SDK just subscribes by name.
/// </summary>
public static class PlatformTelemetry
{
    public const string Name = "NotificationPlatform";

    public static readonly ActivitySource ActivitySource = new(Name);

    public static readonly Meter Meter = new(Name);

    /// <summary>POST /api/notifications outcomes. Tag: outcome (accepted|replayed|mismatch|rate_limited|quota_exceeded).</summary>
    public static readonly Counter<long> Submissions =
        Meter.CreateCounter<long>("np.notifications.submissions", "{request}", "Notification submissions by outcome.");

    /// <summary>Tag: outcome (published|failed).</summary>
    public static readonly Counter<long> OutboxPublished =
        Meter.CreateCounter<long>("np.outbox.messages", "{message}", "Outbox messages published to the broker.");

    /// <summary>Time from the business transaction committing to the broker confirming the message.</summary>
    public static readonly Histogram<double> OutboxLag =
        Meter.CreateHistogram<double>("np.outbox.lag", "ms", "Delay between outbox write and confirmed publish.");

    /// <summary>Tag: outcome (delivered|retry_scheduled|failed|deferred|duplicate|not_found).</summary>
    public static readonly Counter<long> Deliveries =
        Meter.CreateCounter<long>("np.email.deliveries", "{message}", "Email delivery message outcomes.");

    /// <summary>Tag: status (sent|transient|permanent|deferred).</summary>
    public static readonly Histogram<double> SendDuration =
        Meter.CreateHistogram<double>("np.email.send.duration", "ms", "Duration of one email provider call.");

    /// <summary>Tag: result (replayed|discarded|kept).</summary>
    public static readonly Counter<long> DeadLettersReplayed =
        Meter.CreateCounter<long>("np.dlq.replay", "{message}", "Dead letters handled by the replay endpoint.");
}
