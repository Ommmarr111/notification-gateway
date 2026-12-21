using NotificationPlatform.Infrastructure;
using NotificationPlatform.Infrastructure.Observability;

var builder = Host.CreateApplicationBuilder(args);

builder.AddPlatformTelemetry("notification-worker");

builder.Services
    .AddInfrastructure()
    .AddNotificationWorker(builder.Configuration); // dispatcher / consumer, each behind a Workers:* flag

var host = builder.Build();
await host.RunAsync();
