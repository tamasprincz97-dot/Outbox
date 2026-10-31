using Princz.Outbox.Outbox.OutboxMessage;

namespace Princz.Outbox.Outbox.Repository
{
    internal interface IOutboxRepository
    {
        /// <summary>
        /// Phase A of lease-based dispatch: atomically marks up to <paramref name="batchSize"/> unprocessed
        /// messages as leased (sets leased_until and locked_by). Commits immediately — no row locks held
        /// after this returns. Returns exactly the ids leased by this acquisition.
        /// </summary>
        Task<IReadOnlyList<Guid>> AcquireLeaseAsync(int batchSize, string instanceId, TimeSpan leaseDuration, CancellationToken ct = default);

        /// <summary>Returns the requested messages leased by this instance (locked_by = instanceId).</summary>
        Task<IReadOnlyList<OutboxLeaseDto>> GetLeasedMessagesAsync(IReadOnlyList<Guid> ids, string instanceId, CancellationToken ct = default);

        /// <summary>Marks messages as successfully processed (sets processed_on_utc, clears lease columns).</summary>
        Task MarkProcessedAsync(IReadOnlyList<Guid> ids, string instanceId, CancellationToken ct = default);

        /// <summary>
        /// Schedules a retry or dead-letters the message if max retries exhausted.
        /// Increments retry_count, sets next_retry_at = now() + retryIntervals[retryCount],
        /// sets failed_permanently_on_utc if retryCount+1 >= maxRetries.
        /// Clears lease columns.
        /// </summary>
        Task ScheduleRetryAsync(Guid id, string instanceId, int currentRetryCount, string error,
            TimeSpan[] retryIntervals, int maxRetries, CancellationToken ct = default);
    }

    internal sealed record OutboxLeaseDto(Guid Id, int TypeId, byte[] Content, int RetryCount);
}
