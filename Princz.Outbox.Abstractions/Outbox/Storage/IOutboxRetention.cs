namespace Princz.Outbox;

/// <summary>
/// Retention for one storage implementation. Outbox and inbox history older than the cutoffs is deleted in LIMIT-bounded
/// batches until a batch comes back short. Safe to run on several instances (SKIP LOCKED).
/// </summary>
public interface IOutboxRetention
{
    ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore,
        int batchSize, CancellationToken ct = default);
}

/// <summary>
/// Rows removed by one <see cref="IOutboxRetention.PurgeAsync"/>: processed and dead-lettered outbox messages, and inbox
/// entries; with partitioned tables also the partitions created and dropped (a dropped partition's rows are not counted).
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
public readonly record struct OutboxPurged(int Processed, int Failed, int Inbox, int PartitionsCreated = 0, int PartitionsDropped = 0);
