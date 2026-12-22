using Microsoft.Extensions.Time.Testing;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Infrastructure.Email;
using Polly;

namespace NotificationPlatform.Infrastructure.UnitTests;

public sealed class ResilientEmailSenderTests
{
    private static readonly EmailMessage Message = new(Guid.CreateVersion7(), "jane@example.com", "s", "b");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
    private readonly CountingSender _inner = new();
    private readonly SmtpResilienceOptions _options = new()
    {
        FailureRatio = 0.5,
        MinimumThroughput = 4,
        SamplingDuration = TimeSpan.FromSeconds(30),
        BreakDuration = TimeSpan.FromSeconds(30),
        AttemptTimeout = TimeSpan.FromMilliseconds(200),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ResilientEmailSender CreateSender()
    {
        var builder = new ResiliencePipelineBuilder<EmailSendResult> { TimeProvider = _time };
        ResilientEmailSender.Configure(builder, _options);
        return new ResilientEmailSender(_inner, builder.Build(), _options);
    }

    [Fact]
    public async Task Results_pass_through_while_the_provider_is_healthy()
    {
        var sender = CreateSender();

        (await sender.SendAsync(Message, Ct)).ShouldBe(EmailSendResult.Sent());
        sender.ProviderName.ShouldBe("Counting");
    }

    [Fact]
    public async Task Repeated_provider_failures_open_the_circuit_and_further_sends_are_deferred_without_calling_the_provider()
    {
        _inner.Next = () => EmailSendResult.Transient("421", "down", isProviderFailure: true);
        var sender = CreateSender();

        for (var i = 0; i < _options.MinimumThroughput; i++)
        {
            (await sender.SendAsync(Message, Ct)).Status.ShouldBe(EmailSendStatus.TransientFailure);
        }

        var deferred = await sender.SendAsync(Message, Ct);

        deferred.Status.ShouldBe(EmailSendStatus.Deferred);
        deferred.RetryAfter.ShouldBeGreaterThan(TimeSpan.Zero);
        deferred.RetryAfter.ShouldBeLessThanOrEqualTo(_options.BreakDuration);
        _inner.Calls.ShouldBe(_options.MinimumThroughput); // the dead provider was NOT hammered
    }

    [Fact]
    public async Task After_the_break_a_successful_probe_closes_the_circuit()
    {
        _inner.Next = () => EmailSendResult.Transient("421", "down", isProviderFailure: true);
        var sender = CreateSender();
        for (var i = 0; i < _options.MinimumThroughput; i++)
        {
            await sender.SendAsync(Message, Ct);
        }

        _time.Advance(_options.BreakDuration + TimeSpan.FromSeconds(1));
        _inner.Next = EmailSendResult.Sent;

        (await sender.SendAsync(Message, Ct)).ShouldBe(EmailSendResult.Sent()); // half-open probe
        (await sender.SendAsync(Message, Ct)).ShouldBe(EmailSendResult.Sent()); // closed again
    }

    [Fact]
    public async Task Provider_level_5xx_also_opens_the_circuit()
    {
        _inner.Next = () => EmailSendResult.Permanent("530", "authentication required", isProviderFailure: true);
        var sender = CreateSender();
        for (var i = 0; i < _options.MinimumThroughput; i++)
        {
            await sender.SendAsync(Message, Ct);
        }

        (await sender.SendAsync(Message, Ct)).Status.ShouldBe(EmailSendStatus.Deferred);
    }

    [Theory]
    [InlineData("450", EmailSendStatus.TransientFailure)] // greylisting
    [InlineData("550", EmailSendStatus.PermanentFailure)] // unknown user
    public async Task Rejected_recipients_do_not_trip_the_circuit(string code, EmailSendStatus status)
    {
        _inner.Next = () => status == EmailSendStatus.TransientFailure
            ? EmailSendResult.Transient(code, "rejected")
            : EmailSendResult.Permanent(code, "rejected");
        var sender = CreateSender();

        for (var i = 0; i < _options.MinimumThroughput * 3; i++)
        {
            (await sender.SendAsync(Message, Ct)).Status.ShouldBe(status);
        }

        _inner.Calls.ShouldBe(_options.MinimumThroughput * 3);
    }

    [Fact]
    public async Task A_hung_send_times_out_as_a_transient_failure()
    {
        _inner.Hang = true;
        var builder = new ResiliencePipelineBuilder<EmailSendResult>(); // real time for the timeout
        ResilientEmailSender.Configure(builder, _options);
        var sender = new ResilientEmailSender(_inner, builder.Build(), _options);

        var result = await sender.SendAsync(Message, Ct);

        result.Status.ShouldBe(EmailSendStatus.TransientFailure);
        result.ErrorCode.ShouldBe("Timeout");
        result.IsProviderFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Caller_cancellation_is_not_swallowed()
    {
        _inner.Hang = true;
        var sender = CreateSender();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => sender.SendAsync(Message, cts.Token));
    }

    private sealed class CountingSender : IEmailSender
    {
        public Func<EmailSendResult> Next { get; set; } = EmailSendResult.Sent;

        public bool Hang { get; set; }

        public int Calls { get; private set; }

        public string ProviderName => "Counting";

        public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            Calls++;
            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Next();
        }
    }
}
