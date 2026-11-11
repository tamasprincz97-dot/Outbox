using Princz.Outbox.Serialization;
namespace Princz.Outbox.Outbox.Storage;

/// <summary>Durable storage operations independent of the broker and application DbContext.</summary>
public interface IOutboxStore
{
    /// <summary>
    /// Takes ownership of up to <paramref name="batchSize"/> eligible messages of one <paramref name="lane"/> for the lifetime
    /// of the returned batch. A concurrent reader skips them until that batch is saved or disposed. Dispose the batch exactly
    /// when publishing has finished.
    /// </summary>
    ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default);
    ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default);
    /// <summary>Puts a dead letter back with no retries spent. It rejoins the <see cref="OutboxReadLane.Fresh"/> lane.</summary>
    ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default);
    /// <summary>
    /// The backlog the worker exports as gauges: when the oldest message that could be dispatched now was written (a fresh
    /// one, or a retry already due; null when there is none; retries still waiting do not count), and the number of dead
    /// letters (null when the store does not count them).
    /// </summary>
    ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default);
}

/// <summary>What <see cref="IOutboxStore.GetBacklogAsync"/> reports. <paramref name="DeadLetters"/> is null when the store does
/// not count them; the built-in stores count at most 10001, so the gauge saturates there.</summary>
public readonly record struct OutboxBacklog(DateTime? OldestPending, long? DeadLetters);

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
        CancellationToken ct = default);
}

/// <summary>Which rows a read claims. Each lane has its own partial index, so neither claim walks past the other's rows.</summary>
public enum OutboxReadLane
{
    /// <summary>Rows not waiting for a retry (never tried, released, or replayed), in write order.</summary>
    Fresh,
    /// <summary>Rows whose retry time has come, earliest first.</summary>
    Due,
}

/// <summary>The content memory is valid only until its owning batch is disposed. <paramref name="Format"/> and
/// <paramref name="Encoding"/> are the row's stored content_format and content_encoding. <paramref name="TraceParent"/> is the
/// W3C traceparent of the Activity that enqueued the row (null when none was recorded); <paramref name="CorrelationId"/> is
/// <see cref="Interface.IOutboxCorrelated.CorrelationId"/> of an event that carries one.</summary>
public readonly record struct OutboxStoredMessage(Guid Id, int TypeId, ReadOnlyMemory<byte> Content, int RetryCount,
    OutboxContentFormat Format, OutboxContentEncoding Encoding, string? TraceParent = null, Guid? CorrelationId = null);
/// <summary>Counts known to be durable, because the commit that saved them succeeded.</summary>
public readonly record struct OutboxSavedOutcomes(int Completed, int Retried, int Released);
/// <summary>A failed publish to record. <paramref name="RetryCount"/> is the row's count as read, before this failure; the store
/// sets retry_count to it + 1 and stores <paramref name="Error"/>. The store holds no retry policy (the dispatcher decides): a
/// null <paramref name="RetryAfter"/> dead-letters the row, otherwise the row is due that long after the save.</summary>
public readonly record struct OutboxRetry(Guid Id, int RetryCount, string Error, TimeSpan? RetryAfter);
public sealed record OutboxDeadLetter(Guid Id, int TypeId, int RetryCount, string? Error, DateTime FailedOnUtc);
