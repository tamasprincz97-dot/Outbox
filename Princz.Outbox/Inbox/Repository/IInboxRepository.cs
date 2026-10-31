namespace Princz.Outbox.Inbox.Repository
{
    public interface IInboxRepository
    {
        /// <summary>
        /// Atomically inserts a dedup record for (messageId, consumerType).
        /// Returns true if inserted (first time seen), false if already present (duplicate).
        /// Must be called BEFORE the consumer handler runs. Commits its own transaction.
        /// </summary>
        Task<bool> TryAddAsync(string messageId, string consumerType, CancellationToken ct = default);

        /// <summary>
        /// Removes the dedup record for (messageId, consumerType). Called when the consumer
        /// handler throws AFTER the dedup record was committed, so the message can be redelivered
        /// and reprocessed (preserves at-least-once semantics). No-op if the record is absent.
        /// </summary>
        Task RemoveAsync(string messageId, string consumerType, CancellationToken ct = default);
    }
}
