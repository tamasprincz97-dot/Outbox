using RedLockNet;

namespace Princz.Outbox.Inbox
{
    public interface IInboxService
    {
        ValueTask<bool> IsMessageAlreadyProcessed(string type, string messageId, CancellationToken ct = default);
        Task<IRedLock> LockMessageForProcessing(string messageId);
        ValueTask<bool> MarkMessageAsProcessed(string type, string messageId, CancellationToken ct = default);
    }
}
