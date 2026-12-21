using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Notifications.Deliver;
using NotificationPlatform.Application.Notifications.Get;
using NotificationPlatform.Application.Notifications.Submit;
using NotificationPlatform.Infrastructure.Email;
using NotificationPlatform.Infrastructure.Messaging;
using NotificationPlatform.Infrastructure.Outbox;
using NotificationPlatform.Infrastructure.Persistence;

namespace NotificationPlatform.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "Postgres";

    /// <summary>Persistence + the API-side handlers. Needed by every host.</summary>
    /// <remarks>Configuration is read lazily (at resolve time) so test hosts can override it.</remarks>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);

        services.AddDbContext<NotificationDbContext>((sp, options) =>
            options.UseNpgsql(
                sp.GetRequiredService<IConfiguration>().GetConnectionString(ConnectionStringName)
                    ?? throw new InvalidOperationException($"Connection string '{ConnectionStringName}' is missing.")));

        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IOutbox, EfOutbox>();
        services.AddScoped<IInbox, EfInbox>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();

        services.AddOptions<DeliveryOptions>()
            .BindConfiguration(DeliveryOptions.SectionName)
            .Validate(o => o.MaxAttempts is >= 1 and <= 50, "Delivery:MaxAttempts must be 1-50.")
            .ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<DeliveryOptions>>().Value);

        services.AddScoped<SubmitNotificationHandler>();
        services.AddScoped<GetNotificationHandler>();

        return services;
    }

    public static IServiceCollection AddOutboxDispatcher(this IServiceCollection services)
    {
        services.AddRabbitMq();
        services.AddOptions<OutboxOptions>().BindConfiguration(OutboxOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddHostedService<OutboxDispatcher>();
        return services;
    }

    public static IServiceCollection AddEmailNotificationConsumer(this IServiceCollection services)
    {
        services.AddRabbitMq();
        services.AddOptions<EmailConsumerOptions>().BindConfiguration(EmailConsumerOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<RetryOptions>().BindConfiguration(RetryOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<DeliverEmailHandler>(); // needs an IEmailSender, which only the consumer role registers
        services.AddHostedService<EmailNotificationConsumer>();
        return services;
    }

    public static IServiceCollection AddSmtpEmailSender(this IServiceCollection services)
    {
        services.AddOptions<SmtpOptions>().BindConfiguration(SmtpOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.TryAddSingleton<IEmailSender, SmtpEmailSender>();
        return services;
    }

    /// <summary>Applies pending EF Core migrations (dev / tests; production runs them as a deploy step).</summary>
    public static async Task MigrateNotificationDatabaseAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotificationDbContext>().Database.MigrateAsync(ct);
    }

    private static void AddRabbitMq(this IServiceCollection services)
    {
        services.AddOptions<RabbitMqOptions>().BindConfiguration(RabbitMqOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.TryAddSingleton<RabbitMqConnection>();
    }
}
