using NotificationPlatform.Api.Endpoints;
using NotificationPlatform.Infrastructure;
using NotificationPlatform.Infrastructure.Observability;
using NotificationPlatform.Infrastructure.Persistence;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

builder.AddPlatformTelemetry(
    "notification-api",
    tracing: t => t
        .AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health"))
        .AddHttpClientInstrumentation(),
    metrics: m => m.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation());

builder.Services
    .AddInfrastructure()
    .AddNotificationIntake()
    .AddQueueAdministration();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();

// Readiness = "can accept notifications" = Postgres only. RabbitMQ is deliberately NOT a dependency:
// the outbox lets the API keep accepting (202) while the broker is down.
builder.Services.AddHealthChecks().AddDbContextCheck<NotificationDbContext>("postgres", tags: ["ready"]);

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await app.Services.MigrateNotificationDatabaseAsync();
}

app.MapGet("/health/live", () => Results.Ok());
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") });
app.MapNotificationEndpoints();
app.MapAdminEndpoints();

await app.RunAsync();

/// <summary>Entry point; public so WebApplicationFactory can boot it in integration tests.</summary>
public partial class Program;
