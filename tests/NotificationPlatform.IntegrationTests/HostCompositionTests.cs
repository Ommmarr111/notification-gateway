using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.IntegrationTests.Infrastructure;
using NotificationPlatform.Infrastructure;

namespace NotificationPlatform.IntegrationTests;

/// <summary>Each host must be constructible from ITS OWN registrations (Development = ValidateOnBuild).</summary>
public sealed class HostCompositionTests(PlatformFixture platform)
{
    [Fact]
    public async Task Api_host_starts_with_only_its_own_registrations()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", platform.PostgresConnectionString);
            builder.UseSetting("ConnectionStrings:Redis", platform.RedisConnectionString);
        });

        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Worker_registrations_are_self_contained_for_every_role_combination(bool dispatcher, bool consumer)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = platform.PostgresConnectionString,
            ["Messaging:RabbitMq:ConnectionString"] = platform.RabbitMqConnectionString,
            ["Workers:OutboxDispatcher:Enabled"] = dispatcher.ToString(),
            ["Workers:EmailConsumer:Enabled"] = consumer.ToString(),
        });
        builder.Services.AddInfrastructure().AddNotificationWorker(builder.Configuration);

        using var host = builder.Build(); // throws if any registration can't be constructed

        if (consumer)
        {
            host.Services.GetRequiredService<IEmailSender>().GetType().Name.ShouldBe("ResilientEmailSender");
        }
    }
}
