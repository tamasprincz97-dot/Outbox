using System.Runtime.CompilerServices;

namespace Princz.Outbox;

/// <summary>Durable storage operations independent of the broker and application DbContext.</summary>
public interface IOutboxStore
{
    /// <summary>
    /// Takes ownership of up to <paramref name="batchSize"/> eligible messages of one <paramref name="lane"/> for the lifetime
    /// of the returned batch. A concurrent reader skips them until that batch is saved or disposed. Dispose the batch exactly
    /// when publishing has finished.
    /// </summary>
    /// <remarks>
    /// <paramref name="ct"/> is valid for this call only, like the token of every call on the returned batch. The dispatcher
    /// reuses it for later phases and batches, so a batch that keeps it can see a later time limit.
    /// </remarks>
    ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default);
    ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default);
    /// <summary>
    /// Puts a dead letter back with no retries spent. It rejoins the <see cref="OutboxReadLane.Fresh"/> lane. Returns 0 when the id is
    /// not a dead letter.
    /// </summary>
    /// <exception cref="OutboxReplayTooOldException">The dead letter is older than the replay window. Thrown by the built-in stores.</exception>
    ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default);
    /// <summary>
    /// The dry run of <see cref="ReplayManyAsync"/>: counts the dead letters of <paramref name="filter"/> and changes nothing. It takes no
    /// locks, so it also counts a row that a run passed over because another session held it.
    /// </summary>
    /// <exception cref="NotSupportedException">The store does not implement it. The built-in stores do.</exception>
    ValueTask<OutboxDeadLetterCount> CountDeadLettersAsync(OutboxDeadLetterFilter filter, CancellationToken ct = default) =>
        throw new NotSupportedException("This outbox store does not count dead letters by filter.");
    /// <summary>
    /// One run of a replay of many: puts back up to 1,000 dead letters of <paramref name="filter"/>, the oldest failure first, and
    /// returns their number. They join the <see cref="OutboxReadLane.Due"/> lane, beside new messages, with one attempt spent.
    /// </summary>
    /// <remarks>
    /// Letters older than the replay window stay dead letters, and rows locked by another session are passed over. So 0 is not the
    /// end: the job is done when <see cref="CountDeadLettersAsync"/> reports no <see cref="OutboxDeadLetterCount.Replayable"/>. Use the
    /// same filter in every run, also after a stop, and start the next run when it reports no <see cref="OutboxDeadLetterCount.RetriesDue"/>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="OutboxDeadLetterFilter.FailedBefore"/> is in the future.</exception>
    /// <exception cref="NotSupportedException">The store does not implement it. The built-in stores do.</exception>
    ValueTask<int> ReplayManyAsync(OutboxDeadLetterFilter filter, CancellationToken ct = default) =>
        throw new NotSupportedException("This outbox store does not replay dead letters by filter.");
    /// <summary>
    /// The backlog the worker exports as gauges: when the oldest message that could be dispatched now was written (a fresh
    /// one, or a retry already due; null when there is none; retries still waiting do not count), and the number of dead
    /// letters (null when the store does not count them).
    /// </summary>
    /// <remarks>
    /// The built-in stores read the time from message ids, not a stored write time, and look at two rows: the fresh one with
    /// the lowest id and the retry that has been due longest. An older message among the other due retries is not seen, so
    /// the reported age can be too low.
    /// </remarks>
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

    /// <summary>
    /// Saves like <see cref="SaveAsync"/> and, where the store can do both in one round trip, claims the next batch of the
    /// same lane (up to <paramref name="batchSize"/> messages) in a new transaction. With <c>OutboxOptions.ClaimWithSave</c>,
    /// the dispatcher calls it instead of <see cref="SaveAsync"/> while a lane drains. The same rules apply: call one of the two, once.
    /// </summary>
    /// <remarks>
    /// The save never depends on the claim: when the claim fails after the commit, the result still carries the saved
    /// counts, with no next batch. A null <see cref="OutboxSavedAndNext.Next"/> means nothing was claimed, so the caller reads
    /// as usual; a batch without messages means the lane had no eligible row. The caller owns the next batch and disposes it.
    /// The default saves and claims nothing. Await the returned value exactly once.
    /// </remarks>
    // Pooled: a store that keeps the default pays no box per batch when its save suspends.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    async ValueTask<OutboxSavedAndNext> SaveAndReadNextAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        int batchSize, CancellationToken ct = default) => new(await SaveAsync(confirmed, failures, ct), null);
}

/// <summary>Which rows a read claims. Each lane has its own partial index, so neither claim walks past the other's rows.</summary>
public enum OutboxReadLane
{
    /// <summary>Rows not waiting for a retry (never tried, released, or replayed), in write order.</summary>
    Fresh,
    /// <summary>Rows whose retry time has come, earliest first.</summary>
    Due,
}

/// <summary>The content and traceparent memory are valid until their owning batch is disposed. <paramref name="Format"/> and
/// <paramref name="Encoding"/> are the row's stored content_format and content_encoding. <paramref name="TraceParent"/> is the
/// UTF-8 W3C traceparent of the Activity that enqueued the row (empty when none was recorded). <paramref name="CorrelationId"/> is
/// <see cref="IOutboxCorrelated.CorrelationId"/> of an event that carries one. <paramref name="ContentLease"/> lets a transport keep
/// the content alive past its batch; it is null when the store cannot do that, and a publisher then finishes reading the
/// content before its call returns.</summary>
public readonly record struct OutboxStoredMessage(Guid Id, int TypeId, ReadOnlyMemory<byte> Content, int RetryCount,
    OutboxContentFormat Format, OutboxContentEncoding Encoding, ReadOnlyMemory<byte> TraceParent = default, Guid? CorrelationId = null,
    IOutboxContentLease? ContentLease = null)
{
    /// <summary>
    /// The row's stored <c>metadata</c> as UTF-8 JSON; empty for a row that has none. Valid as long as <see cref="Content"/>.
    /// A store passes it on unread. The dispatcher hands a publisher only rows whose metadata this version understands.
    /// </summary>
    public ReadOnlyMemory<byte> Metadata { get; init; }

    /// <summary>
    /// The message id that goes on the wire: the outside id the producer gave (<see cref="OutboxPublishOptions.MessageId"/>),
    /// otherwise <see cref="Id"/>. A publisher sends this id, and takes times, order and its own bookkeeping from <see cref="Id"/>,
    /// because an outside id need not be unique or carry a time. Each call reads <see cref="Metadata"/> again.
    /// </summary>
    /// <exception cref="InvalidOperationException">The metadata is invalid or of a newer version.</exception>
    public Guid WireId => Metadata.IsEmpty ? Id : ReadWireId();

    private Guid ReadWireId() => ReadMetadata().MessageId ?? Id;

    /// <summary>
    /// The headers that the producer gave the message (<see cref="OutboxPublishOptions.Headers"/>), in stored order; empty for a
    /// row without any. A value is a <see cref="string"/>, <see cref="long"/>, <see cref="double"/> or <see cref="bool"/>. A
    /// publisher sends all of them or reports the message as failed. Each call reads <see cref="Metadata"/> again.
    /// </summary>
    /// <exception cref="InvalidOperationException">The metadata is invalid or of a newer version.</exception>
    public IReadOnlyList<KeyValuePair<string, object>> ReadHeaders() =>
        Metadata.IsEmpty ? [] : OutboxMetadata.ReadHeaders(ReadMetadata().Headers);

    /// <summary>
    /// The queue that the message must go to (<see cref="OutboxPublishOptions.Queue"/>); null for a message to the subscribers of its
    /// type. For a publisher with <see cref="IOutboxPublisher.SendsToQueues"/>. Each call reads <see cref="Metadata"/> again.
    /// </summary>
    /// <exception cref="InvalidOperationException">The metadata is invalid or of a newer version.</exception>
    public string? ReadQueue() => ReadMetadata().Queue is { IsEmpty: false } queue ? System.Text.Encoding.UTF8.GetString(queue) : null;

    /// <summary>All of the metadata, in slices of <see cref="Metadata"/>; empty for a row without any.</summary>
    internal OutboxMetadataContent ReadMetadata() => Metadata.IsEmpty ? default
        : OutboxMetadata.ReadAll(Metadata.Span, out OutboxMetadataContent content) == OutboxMetadataState.Readable ? content
        : throw new InvalidOperationException($"The metadata of outbox message {Id} is invalid or of a newer version.");
}
/// <summary>Counts known to be durable, because the commit that saved them succeeded. <paramref name="Retried"/> is the
/// number of failures saved, the dead-lettered ones (a null <see cref="OutboxRetry.RetryAfter"/>) included, as the built-in
/// stores report it. A store should return the number of failures it was given: only then does the dispatcher count each
/// retry under its row's <c>outbox.type_id</c>. For another number it subtracts the dead letters and the deferrals and
/// counts <c>outbox.messages_retried</c> without the tag.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
public readonly record struct OutboxSavedOutcomes(int Completed, int Retried, int Released);
/// <summary>What <see cref="IOutboxReadBatch.SaveAndReadNextAsync"/> returns: the durable counts, and the batch claimed with the
/// save (null when none was claimed).</summary>
public readonly record struct OutboxSavedAndNext(OutboxSavedOutcomes Saved, IOutboxReadBatch? Next);
/// <summary>A failed publish or a deferral to record. The store sets retry_count to <see cref="NextRetryCount"/>, which is
/// <paramref name="RetryCount"/> + 1, exactly that sum. For a failure <paramref name="RetryCount"/> is the row's count as read. For a deferral (a row put off without
/// spending a retry, because this process cannot send it) it is one less, so the stored count stays as it was: -1 for a row
/// never charged. A store must accept -1, and must not increment its stored column instead, which would charge every
/// deferral. The store stores <paramref name="Error"/>, from which the dispatcher has removed NUL characters,
/// cut it to 2,048 characters (UTF-16 code units) and replaced each surrogate left without its pair by U+FFFD. The store
/// holds no retry policy (the dispatcher decides): a
/// null <paramref name="RetryAfter"/> dead-letters the row, otherwise the row is due that long after the save.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
public readonly record struct OutboxRetry(Guid Id, int RetryCount, string Error, TimeSpan? RetryAfter)
{
    // Ticks and a flag instead of TimeSpan?: 40 bytes instead of 48. A null delay always stores zero ticks, so equality holds.
    private readonly long _retryAfterTicks = RetryAfter.GetValueOrDefault().Ticks;
    private readonly bool _hasRetryAfter = RetryAfter.HasValue;

    /// <summary>The retry_count to store: <see cref="RetryCount"/> + 1. Never negative: 0 for the deferral of a row never charged.</summary>
    public int NextRetryCount => RetryCount + 1;

    /// <summary>How long after the save the row is due again; null dead-letters it.</summary>
    public TimeSpan? RetryAfter
    {
        get => _hasRetryAfter ? TimeSpan.FromTicks(_retryAfterTicks) : null;
        init
        {
            _retryAfterTicks = value.GetValueOrDefault().Ticks;
            _hasRetryAfter = value.HasValue;
        }
    }
}
/// <summary>One dead-lettered row for an administrator. A value: a page of rows is one array, with no object per row.</summary>
public readonly record struct OutboxDeadLetter(Guid Id, int TypeId, int RetryCount, string? Error, DateTime FailedOnUtc);

/// <summary>Which dead letters <see cref="IOutboxStore.CountDeadLettersAsync"/> counts and <see cref="IOutboxStore.ReplayManyAsync"/>
/// puts back: those that meet every condition set. Times are UTC and mean the time of the failure, not of the message.</summary>
public sealed record OutboxDeadLetterFilter
{
    /// <summary>Only letters that failed before this time. Take the current time once, before the first run, and keep it for the whole
    /// job: a message that fails again during the job is then not taken again.</summary>
    public required DateTime FailedBefore { get; init; }

    /// <summary>Only letters that failed at or after this time. Null: no limit.</summary>
    public DateTime? FailedFrom { get; init; }

    /// <summary>Only letters of this type id. Null: every type.</summary>
    public int? TypeId { get; init; }

    /// <summary>Only letters whose error contains this text, case-sensitive. Null: every letter, also one without an error.</summary>
    public string? ErrorContains { get; init; }
}

/// <summary>What <see cref="IOutboxStore.CountDeadLettersAsync"/> reports. <paramref name="Replayable"/> letters can be put back;
/// <paramref name="TooOld"/> ones are older than the replay window and stay dead letters. <paramref name="AttemptsLeft"/> is the number
/// of publish attempts each letter gets after <see cref="IOutboxStore.ReplayManyAsync"/>, by the retry intervals configured in this
/// process (null when the store does not know them). <paramref name="RetriesDue"/> says whether any retry is due and not
/// yet sent, rows of the last run included.</summary>
public readonly record struct OutboxDeadLetterCount(long Replayable, long TooOld, int? AttemptsLeft, bool RetriesDue);
