using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Notifications.Deliver;
using NotificationPlatform.Application.Notifications.Get;
using NotificationPlatform.Application.Notifications.Replay;
using NotificationPlatform.Application.Notifications.Submit;
using NotificationPlatform.Infrastructure.Admin;
using NotificationPlatform.Infrastructure.Email;
using NotificationPlatform.Infrastructure.Messaging;
using NotificationPlatform.Infrastructure.Outbox;
using NotificationPlatform.Infrastructure.Persistence;
using NotificationPlatform.Infrastructure.RateLimiting;
using Npgsql;
using Polly;
using StackExchange.Redis;

namespace NotificationPlatform.Infrastructure;

/// <summary>
/// Registration is grouped by ROLE so each host registers exactly what it can construct:
/// <list type="bullet">
///   <item>API: <see cref="AddInfrastructure"/> + <see cref="AddNotificationIntake"/> + <see cref="AddQueueAdministration"/></item>
///   <item>Worker: <see cref="AddInfrastructure"/> + <see cref="AddNotificationWorker"/></item>
/// </list>
/// Configuration is read lazily (at resolve time) so test hosts can override it.
/// </summary>
public static class DependencyInjection
{
    public const string PostgresConnectionStringName = "Postgres";
    public const string RedisConnectionStringName = "Redis";

    private static readonly TimeSpan DatabaseStartupTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DatabaseRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>Persistence (DbContext, repository, outbox, inbox, unit of work). Needed by every host.</summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);

        services.AddDbContext<NotificationDbContext>((sp, options) =>
            options.UseNpgsql(RequiredConnectionString(sp, PostgresConnectionStringName)));

        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IOutbox, EfOutbox>();
        services.AddScoped<IInbox, EfInbox>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();

        services.AddOptions<DeliveryOptions>()
            .BindConfiguration(DeliveryOptions.SectionName)
            .Validate(o => o.MaxAttempts is >= 1 and <= 50, "Delivery:MaxAttempts must be 1-50.")
            .ValidateOnStart();
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<DeliveryOptions>>().Value);

        return services;
    }

    /// <summary>API role: submit / query use cases and the Redis-backed per-tenant rate limiter.</summary>
    public static IServiceCollection AddNotificationIntake(this IServiceCollection services)
    {
        services.AddScoped<SubmitNotificationHandler>();
        services.AddScoped<GetNotificationHandler>();

        services.AddOptions<RateLimitOptions>().BindConfiguration(RateLimitOptions.SectionName);
        services.TryAddSingleton<IConnectionMultiplexer>(sp =>
            ConnectionMultiplexer.Connect(BuildRedisOptions(RequiredConnectionString(sp, RedisConnectionStringName))));
        services.TryAddSingleton<IRateLimiter, RedisRateLimiter>();

        return services;
    }

    /// <summary>
    /// The rate limiter fails open, so a Redis outage must be noticed FAST: with the client's defaults
    /// every request would queue for 5s first. Timeouts can still be overridden in the connection string.
    /// </summary>
    internal static ConfigurationOptions BuildRedisOptions(string connectionString)
    {
        // Later entries win, so these are only defaults for what the connection string doesn't set.
        var options = ConfigurationOptions.Parse(
            $"connectTimeout=500,connectRetry=1,syncTimeout=500,asyncTimeout=500,{connectionString}");
        options.AbortOnConnectFail = false; // start (and fail open) even if Redis is down
        options.BacklogPolicy = BacklogPolicy.FailFast; // disconnected → fail now, don't queue until the timeout
        return options;
    }

    /// <summary>API role: queue monitoring and dead-letter replay.</summary>
    public static IServiceCollection AddQueueAdministration(this IServiceCollection services)
    {
        services.AddRabbitMq();
        services.AddScoped<PrepareReplayHandler>();
        services.TryAddSingleton<QueueAdministration>();
        return services;
    }

    /// <summary>
    /// Worker role: SMTP sender plus the background services, each behind a flag
    /// (<c>Workers:OutboxDispatcher:Enabled</c>, <c>Workers:EmailConsumer:Enabled</c>) so they can
    /// be scaled as separate deployments.
    /// </summary>
    public static IServiceCollection AddNotificationWorker(this IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetValue("Workers:OutboxDispatcher:Enabled", defaultValue: true))
        {
            services.AddOutboxDispatcher();
        }

        if (configuration.GetValue("Workers:EmailConsumer:Enabled", defaultValue: true))
        {
            services.AddSmtpEmailSender();
            services.AddEmailNotificationConsumer();
        }

        return services;
    }

    public static IServiceCollection AddOutboxDispatcher(this IServiceCollection services)
    {
        services.AddRabbitMq();
        services.AddOptions<OutboxOptions>().BindConfiguration(OutboxOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddHostedService<OutboxDispatcher>();
        return services;
    }

    /// <remarks>Needs an <see cref="IEmailSender"/> (see <see cref="AddSmtpEmailSender"/>).</remarks>
    public static IServiceCollection AddEmailNotificationConsumer(this IServiceCollection services)
    {
        services.AddRabbitMq();
        services.AddOptions<EmailConsumerOptions>().BindConfiguration(EmailConsumerOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<RetryOptions>().BindConfiguration(RetryOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<DeliverEmailHandler>();
        services.AddHostedService<EmailNotificationConsumer>();
        return services;
    }

    /// <summary>MailKit SMTP sender wrapped in a Polly circuit breaker + timeout.</summary>
    public static IServiceCollection AddSmtpEmailSender(this IServiceCollection services)
    {
        services.AddOptions<SmtpOptions>().BindConfiguration(SmtpOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<SmtpResilienceOptions>().BindConfiguration(SmtpResilienceOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();

        services.AddResiliencePipeline<string, EmailSendResult>(ResilientEmailSender.PipelineName, (builder, context) =>
            ResilientEmailSender.Configure(
                builder, context.ServiceProvider.GetRequiredService<IOptions<SmtpResilienceOptions>>().Value));

        services.TryAddSingleton<SmtpEmailSender>();
        services.TryAddSingleton<IEmailSender>(sp => new ResilientEmailSender(
            sp.GetRequiredService<SmtpEmailSender>(),
            sp.GetRequiredService<Polly.Registry.ResiliencePipelineProvider<string>>()
                .GetPipeline<EmailSendResult>(ResilientEmailSender.PipelineName),
            sp.GetRequiredService<IOptions<SmtpResilienceOptions>>().Value));
        return services;
    }

    /// <summary>Applies pending EF Core migrations (dev / demo; production runs them as a deploy step).</summary>
    /// <remarks>
    /// Waits up to a minute for Postgres to become reachable: compose's <c>depends_on</c> only orders
    /// <c>docker compose up</c>, not the restarts Docker does itself (e.g. after a reboot).
    /// Non-transient errors, and an outage longer than that, still fail startup.
    /// </remarks>
    public static async Task MigrateNotificationDatabaseAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DependencyInjection));
        var started = timeProvider.GetTimestamp();

        while (true)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<NotificationDbContext>().Database.MigrateAsync(ct);
                return;
            }
            catch (NpgsqlException ex) when (ex.IsTransient && timeProvider.GetElapsedTime(started) < DatabaseStartupTimeout)
            {
                logger.LogWarning("Database not reachable yet ({Error}); retrying in {Delay}", ex.Message, DatabaseRetryDelay);
                await Task.Delay(DatabaseRetryDelay, timeProvider, ct);
            }
        }
    }

    private static void AddRabbitMq(this IServiceCollection services)
    {
        services.AddOptions<RabbitMqOptions>().BindConfiguration(RabbitMqOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.TryAddSingleton<RabbitMqConnection>();
    }

    private static string RequiredConnectionString(IServiceProvider sp, string name) =>
        sp.GetRequiredService<IConfiguration>().GetConnectionString(name)
            ?? throw new InvalidOperationException($"Connection string '{name}' is missing.");
}
