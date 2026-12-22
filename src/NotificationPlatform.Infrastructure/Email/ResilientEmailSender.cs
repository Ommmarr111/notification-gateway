using System.Diagnostics;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Infrastructure.Observability;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace NotificationPlatform.Infrastructure.Email;

/// <summary>
/// Wraps the real provider with a circuit breaker (outer) and a timeout (inner).
/// </summary>
/// <remarks>
/// Design choices:
///  - NO in-process retry. Retries go through RabbitMQ, where every attempt is recorded and the
///    deterministic Message-ID applies. A hidden Polly retry could re-send an email that was in fact
///    accepted (e.g. the 250 reply was lost) without anyone knowing.
///  - Only PROVIDER failures (<see cref="EmailSendResult.IsProviderFailure"/>) and timeouts count as breaker
///    failures. A rejected recipient or message (greylisting 4xx, unknown mailbox 5xx) says nothing about
///    provider health, so one tenant's bad list must not pause email for everyone.
///  - When the circuit is open the provider is NOT called and the result is
///    <see cref="EmailSendStatus.Deferred"/>: no attempt is recorded, so an outage pauses
///    delivery instead of burning every notification's retry budget.
/// </remarks>
internal sealed class ResilientEmailSender(IEmailSender inner, ResiliencePipeline<EmailSendResult> pipeline, SmtpResilienceOptions options)
    : IEmailSender
{
    public const string PipelineName = "smtp-send";

    public string ProviderName => inner.ProviderName;

    public static void Configure(ResiliencePipelineBuilder<EmailSendResult> builder, SmtpResilienceOptions options)
    {
        builder
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions<EmailSendResult>
            {
                FailureRatio = options.FailureRatio,
                MinimumThroughput = options.MinimumThroughput,
                SamplingDuration = options.SamplingDuration,
                BreakDuration = options.BreakDuration,
                ShouldHandle = new PredicateBuilder<EmailSendResult>()
                    .Handle<TimeoutRejectedException>()
                    .HandleResult(r => r.IsProviderFailure),
            })
            .AddTimeout(options.AttemptTimeout);
    }

    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        EmailSendResult result;
        try
        {
            result = await pipeline.ExecuteAsync(
                static (state, ct) => new ValueTask<EmailSendResult>(state.inner.SendAsync(state.message, ct)),
                (inner, message),
                cancellationToken);
        }
        catch (BrokenCircuitException ex)
        {
            result = EmailSendResult.Deferred(
                ex.RetryAfter ?? options.BreakDuration,
                "Circuit open: the email provider is failing, delivery paused.");
        }
        catch (TimeoutRejectedException)
        {
            result = EmailSendResult.Transient(
                "Timeout", $"Send did not complete within {options.AttemptTimeout.TotalSeconds:0.#}s.", isProviderFailure: true);
        }

        PlatformTelemetry.SendDuration.Record(
            Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            new KeyValuePair<string, object?>("status", result.Status.ToString().ToLowerInvariant()));

        return result;
    }
}
