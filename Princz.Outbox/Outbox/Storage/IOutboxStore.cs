namespace Princz.Outbox.Outbox.Storage;

/// <summary>Durable storage operations independent of the broker and application DbContext.</summary>
public interface IOutboxStore
{
    /// <summary>
    /// Takes ownership of up to <paramref name="batchSize"/> eligible messages for the lifetime of the returned batch.
    /// A concurrent reader skips them until that batch is saved or disposed. Dispose the batch exactly when publishing has finished.
    /// </summary>
    ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, CancellationToken ct = default);
    ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default);
    ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default);
    /// <summary>When the oldest message that is neither processed nor dead-lettered was written; null when there is none.
    /// Messages waiting for a retry count as pending.</summary>
    ValueTask<DateTime?> GetOldestPendingAsync(CancellationToken ct = default);
}

/// <summary>
/// Owns one transaction, its connection and its pooled payloads. Nothing is durable until <see cref="SaveAsync"/> returns.
/// Disposing without a successful save rolls back, so every message becomes readable again.
/// </summary>
public interface IOutboxReadBatch : IAsyncDisposable
{
    /// <summary>Payload memory is valid only until this batch is disposed, so every publisher must finish first.</summary>
    IReadOnlyList<OutboxStoredMessage> Messages { get; }

    /// <summary>
    /// Saves the outcomes and commits. Each id must belong to this batch and appear once. Messages in neither list stay unchanged
    /// and are released when the transaction ends. Call this once: after a failure, dispose the batch and read again. Never
    /// retry on another connection, because a failed reply does not prove that the commit failed.
    /// </summary>
    /// <exception cref="InvalidOperationException">An id does not belong to this batch, appears twice, or did not update its row.</exception>
    ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        TimeSpan[] retryIntervals, CancellationToken ct = default);
}

/// <summary>The content memory is valid only until its owning batch is disposed.</summary>
public readonly record struct OutboxStoredMessage(Guid Id, int TypeId, ReadOnlyMemory<byte> Content, int RetryCount);
/// <summary>Counts known to be durable, because the commit that saved them succeeded.</summary>
public readonly record struct OutboxSavedOutcomes(int Completed, int Retried, int Released);
public readonly record struct OutboxRetry(Guid Id, int RetryCount, string Error);
public sealed record OutboxDeadLetter(Guid Id, int TypeId, int RetryCount, string? Error, DateTime FailedOnUtc);
