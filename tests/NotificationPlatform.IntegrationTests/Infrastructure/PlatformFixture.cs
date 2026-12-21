using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Notifications.Get;
using NotificationPlatform.Infrastructure;
using NotificationPlatform.Infrastructure.Messaging;
using NotificationPlatform.Infrastructure.Outbox;
using NotificationPlatform.Infrastructure.Persistence;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

[assembly: AssemblyFixture(typeof(NotificationPlatform.IntegrationTests.Infrastructure.PlatformFixture))]

namespace NotificationPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// One real Postgres + one real RabbitMQ for the whole test assembly, and ONE in-process host
/// running the API plus the worker roles (outbox dispatcher + email consumer) — the same
/// registrations the Worker uses. Only the email sender is replaced (scripted per recipient domain).
/// Tests isolate themselves with unique tenants / idempotency keys, so they can run in parallel.
/// </summary>
public sealed class PlatformFixture : IAsyncLifetime
{
    public const int MaxAttempts = 3;
    public const string AdminKey = "test-admin-key";

    // Tenants with tight limits (fresh Redis per run, so fixed names are safe).
    public const string BurstLimitedTenant = "rl-burst";
    public const string QuotaLimitedTenant = "rl-quota";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();
    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder("rabbitmq:4.1-management-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:8-alpine").Build();
    private WebApplicationFactory<Program>? _factory;
    private IConnection? _testConnection;

    internal ScriptedEmailSender EmailSender { get; } = new();

    internal InboxLog InboxLog { get; } = new();

    public HttpClient Client { get; private set; } = null!;

    public string PostgresConnectionString => _postgres.GetConnectionString();

    public string RedisConnectionString => _redis.GetConnectionString();

    public string RabbitMqConnectionString => _rabbit.GetConnectionString();

    public IServiceProvider Services => _factory!.Services;

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync(), _redis.StartAsync());

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
            builder.UseSetting("Database:MigrateOnStartup", "true");
            builder.UseSetting("Delivery:MaxAttempts", MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Messaging:RabbitMq:ConnectionString", _rabbit.GetConnectionString());
            builder.UseSetting("Messaging:Retry:BaseDelay", "00:00:00.200");
            builder.UseSetting("Messaging:Retry:MaxDelay", "00:00:01");
            builder.UseSetting("Messaging:EmailConsumer:ErrorRequeueDelay", "00:00:00.100");
            builder.UseSetting("Outbox:PollingInterval", "00:00:00.100");
            builder.UseSetting("Logging:LogLevel:Default", "Warning");
            builder.UseSetting("ConnectionStrings:Redis", _redis.GetConnectionString());
            builder.UseSetting("Admin:ApiKey", AdminKey);
            builder.UseSetting($"RateLimiting:Tenants:{BurstLimitedTenant}:Email:TokensPerSecond", "0.01");
            builder.UseSetting($"RateLimiting:Tenants:{BurstLimitedTenant}:Email:BurstSize", "2");
            builder.UseSetting($"RateLimiting:Tenants:{BurstLimitedTenant}:Email:DailyQuota", "0");
            builder.UseSetting($"RateLimiting:Tenants:{QuotaLimitedTenant}:Email:TokensPerSecond", "100");
            builder.UseSetting($"RateLimiting:Tenants:{QuotaLimitedTenant}:Email:BurstSize", "100");
            builder.UseSetting($"RateLimiting:Tenants:{QuotaLimitedTenant}:Email:DailyQuota", "2");

            builder.ConfigureTestServices(services =>
            {
                services.AddOutboxDispatcher();
                services.AddEmailNotificationConsumer();

                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(EmailSender);

                services.AddSingleton(InboxLog);
                services.RemoveAll<IInbox>();
                services.AddScoped<IInbox>(sp => new RecordingInbox(
                    ActivatorUtilities.CreateInstance<EfInbox>(sp), sp.GetRequiredService<InboxLog>()));
            });
        });

        Client = _factory.CreateClient(); // boots the host: migrations, dispatcher, consumer

        _testConnection = await new ConnectionFactory { Uri = new Uri(_rabbit.GetConnectionString()) }
            .CreateConnectionAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        if (_testConnection is not null)
        {
            await _testConnection.DisposeAsync();
        }

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbit.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask());
    }

    // ── HTTP helpers ───────────────────────────────────────────────────────

    public static HttpRequestMessage SubmitRequest(
        string tenant, string idempotencyKey, string recipient, string subject = "Hello", string body = "Body text")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/notifications")
        {
            Content = JsonContent.Create(new { recipient, subject, body }),
        };
        request.Headers.Add("X-Tenant-Id", tenant);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return request;
    }

    public async Task<Guid> SubmitAsync(string tenant, string recipient)
    {
        using var response = await Client.SendAsync(
            SubmitRequest(tenant, Guid.NewGuid().ToString(), recipient), TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<IdResponse>(TestContext.Current.CancellationToken);
        return body!.Id;
    }

    public async Task<NotificationDetails?> GetAsync(string tenant, Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/notifications/{id}");
        request.Headers.Add("X-Tenant-Id", tenant);
        using var response = await Client.SendAsync(request, TestContext.Current.CancellationToken);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<NotificationDetails>(TestContext.Current.CancellationToken)
            : null;
    }

    public Task<NotificationDetails> WaitForStatusAsync(string tenant, Guid id, string status) =>
        Eventually.MatchesAsync(
            () => GetAsync(tenant, id),
            n => n?.Status == status,
            $"notification {id} is {status}")!;

    // ── Database / broker helpers ──────────────────────────────────────────

    public async Task<T> WithDbAsync<T>(Func<NotificationDbContext, Task<T>> query)
    {
        await using var scope = _factory!.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NotificationDbContext>());
    }

    internal Task<OutboxMessage> GetOutboxMessageAsync(Guid notificationId) =>
        WithDbAsync(db => db.OutboxMessages
            .FromSql($"SELECT * FROM outbox_messages WHERE payload->>'notificationId' = {notificationId.ToString()}")
            .AsNoTracking()
            .SingleAsync(TestContext.Current.CancellationToken));

    /// <summary>Publishes raw bytes exactly as the dispatcher would (used to simulate broker redelivery).</summary>
    internal async Task PublishAsync(OutboxMessage message)
    {
        await using var channel = await _testConnection!.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
        await channel.BasicPublishAsync(
            message.Exchange,
            message.RoutingKey,
            mandatory: true,
            new BasicProperties { MessageId = message.Id.ToString(), Type = message.MessageType, ContentType = "application/json" },
            Encoding.UTF8.GetBytes(message.Payload));
    }

    /// <summary>
    /// Waits until the DLQ holds a message for <paramref name="notificationId"/> and removes it.
    /// Other tests' dead letters are put back untouched.
    /// </summary>
    internal async Task<IReadOnlyBasicProperties> TakeDeadLetterAsync(Guid notificationId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        var ct = TestContext.Current.CancellationToken;
        await using var channel = await _testConnection!.CreateChannelAsync(cancellationToken: ct);

        while (DateTime.UtcNow < deadline)
        {
            IReadOnlyBasicProperties? found = null;
            var others = new List<ulong>();

            // Unacked messages are not handed out again on this channel, so this drains the queue once.
            while (await channel.BasicGetAsync(RabbitMqTopology.EmailDeadLetterQueue, autoAck: false, ct) is { } message)
            {
                if (found is null && Encoding.UTF8.GetString(message.Body.Span).Contains(notificationId.ToString(), StringComparison.Ordinal))
                {
                    found = message.BasicProperties;
                    await channel.BasicAckAsync(message.DeliveryTag, multiple: false, ct);
                }
                else
                {
                    others.Add(message.DeliveryTag);
                }
            }

            foreach (var tag in others)
            {
                await channel.BasicNackAsync(tag, multiple: false, requeue: true, ct);
            }

            if (found is not null)
            {
                return found;
            }

            await Task.Delay(100, ct);
        }

        throw new TimeoutException($"No dead letter for notification {notificationId}.");
    }

    private sealed record IdResponse(Guid Id);
}
