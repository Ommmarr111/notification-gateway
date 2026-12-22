using System.ComponentModel.DataAnnotations;

namespace NotificationPlatform.Infrastructure.Email;

public sealed class SmtpResilienceOptions
{
    public const string SectionName = "Smtp:Resilience";

    /// <summary>
    /// Hard ceiling for one whole send (connect + auth + DATA). Deliberately LONGER than MailKit's
    /// per-command timeout, so normally MailKit times out first with a precise error, and this only
    /// catches a send that hangs across many commands.
    /// </summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Open the circuit when at least this fraction of sends in the window hit a provider failure...</summary>
    [Range(0.01, 1.0)]
    public double FailureRatio { get; set; } = 0.5;

    /// <summary>...and at least this many sends happened in the window (avoid tripping on 1 of 1).</summary>
    [Range(2, 10_000)]
    public int MinimumThroughput { get; set; } = 5;

    public TimeSpan SamplingDuration { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long the circuit stays open before a single probe send is allowed (half-open).</summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(15);
}
