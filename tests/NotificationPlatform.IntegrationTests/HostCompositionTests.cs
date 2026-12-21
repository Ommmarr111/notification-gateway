using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using NotificationPlatform.IntegrationTests.Infrastructure;

namespace NotificationPlatform.IntegrationTests;

public sealed class HostCompositionTests(PlatformFixture platform)
{
    [Fact]
    public async Task Api_host_starts_with_only_its_own_registrations()
    {
        // Development turns on ValidateOnBuild: every registered service must be constructible
        // from the API's own registrations (no worker roles, no email sender).
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", platform.PostgresConnectionString);
        });

        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeTrue();
    }
}
