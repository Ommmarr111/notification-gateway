using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Application.Contracts;
using NotificationPlatform.Domain.Notifications;
using NotificationPlatform.Domain.Notifications.ValueObjects;

namespace NotificationPlatform.Application.UnitTests.Fakes;

/// <summary>
/// One fake backing all persistence ports, with unit-of-work semantics: Add/Enqueue/MarkProcessed
/// are staged and only become visible after <see cref="SaveChangesAsync"/>, like a DbContext.
/// </summary>
internal sealed class InMemoryStore : INotificationRepository, IOutbox, IInbox, IUnitOfWork
{
    private readonly List<Notification> _stagedNotifications = [];
    private readonly List<IIntegrationMessage> _stagedMessages = [];
    private readonly List<(Guid, string)> _stagedInbox = [];

    public List<Notification> Notifications { get; } = [];

    public List<IIntegrationMessage> PublishedMessages { get; } = [];

    public HashSet<(Guid MessageId, string Consumer)> ProcessedMessages { get; } = [];

    public int SaveCount { get; private set; }

    /// <summary>Exception to throw from the next SaveChangesAsync (then cleared).</summary>
    public Exception? FailNextSaveWith { get; set; }

    /// <summary>Runs just before a failing save, e.g. to simulate the concurrent winner committing.</summary>
    public Action? BeforeFailedSave { get; set; }

    public Task<Notification?> GetByIdAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(Notifications.SingleOrDefault(n => n.Id == id));

    public Task<Notification?> FindByIdempotencyKeyAsync(
        TenantId tenantId, IdempotencyKey idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult(Notifications.SingleOrDefault(n => n.TenantId == tenantId && n.IdempotencyKey == idempotencyKey));

    public void Add(Notification notification) => _stagedNotifications.Add(notification);

    public Guid Enqueue<TMessage>(TMessage message)
        where TMessage : class, IIntegrationMessage
    {
        _stagedMessages.Add(message);
        return Guid.CreateVersion7();
    }

    public Task<bool> HasProcessedAsync(Guid messageId, string consumer, CancellationToken cancellationToken) =>
        Task.FromResult(ProcessedMessages.Contains((messageId, consumer)));

    public void MarkProcessed(Guid messageId, string consumer) => _stagedInbox.Add((messageId, consumer));

    public Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (FailNextSaveWith is { } failure)
        {
            FailNextSaveWith = null;
            BeforeFailedSave?.Invoke();
            Discard();
            throw failure;
        }

        SaveCount++;
        Notifications.AddRange(_stagedNotifications);
        PublishedMessages.AddRange(_stagedMessages);
        foreach (var entry in _stagedInbox)
        {
            ProcessedMessages.Add(entry);
        }

        Discard();
        return Task.CompletedTask;
    }

    private void Discard()
    {
        _stagedNotifications.Clear();
        _stagedMessages.Clear();
        _stagedInbox.Clear();
    }
}
