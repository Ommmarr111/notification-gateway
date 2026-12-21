using NotificationPlatform.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddInfrastructure();
builder.Services.AddSmtpEmailSender();

// Each role can be switched off, so dispatcher and consumer can scale as separate deployments.
if (builder.Configuration.GetValue("Workers:OutboxDispatcher:Enabled", defaultValue: true))
{
    builder.Services.AddOutboxDispatcher();
}

if (builder.Configuration.GetValue("Workers:EmailConsumer:Enabled", defaultValue: true))
{
    builder.Services.AddEmailNotificationConsumer();
}

var host = builder.Build();
await host.RunAsync();
