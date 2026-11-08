using RedLockNet;

namespace Princz.Outbox.Inbox;

/// <summary>Uses the durable repository without optional Redis calls or lock acquisition.</summary>
internal sealed class DatabaseOnlyInboxService : IInboxService
{
    internal static readonly DatabaseOnlyInboxService Instance = new();

    public ValueTask<bool> IsMessageAlreadyProcessed(string type, string messageId, CancellationToken ct = default)
        => ValueTask.FromResult(false);

    public Task<IRedLock> LockMessageForProcessing(string messageId)
        => Task.FromResult<IRedLock>(null!);

    public ValueTask<bool> MarkMessageAsProcessed(string type, string messageId, CancellationToken ct = default)
        => ValueTask.FromResult(false);
}
