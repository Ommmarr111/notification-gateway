using Microsoft.Extensions.Diagnostics.HealthChecks;
using NotificationPlatform.Api.Endpoints;
using NotificationPlatform.Infrastructure;
using NotificationPlatform.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddInfrastructure();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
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

await app.RunAsync();

/// <summary>Entry point; public so WebApplicationFactory can boot it in integration tests.</summary>
public partial class Program;
