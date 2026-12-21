using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.UnitTests.Fakes;

internal sealed class FakeRateLimiter : IRateLimiter
{
    public RateLimitDecision Decision { get; set; } = RateLimitDecision.Allowed;

    public List<(TenantId Tenant, Channel Channel)> Calls { get; } = [];

    public Task<RateLimitDecision> TryAcquireAsync(TenantId tenantId, Channel channel, CancellationToken cancellationToken)
    {
        Calls.Add((tenantId, channel));
        return Task.FromResult(Decision);
    }
}
