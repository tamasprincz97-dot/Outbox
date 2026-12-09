using DotNext.Buffers;
using System.Buffers;
using System.Collections;
using System.Data;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>Holds the row locks of one read. The reading connection and transaction are the only way to save its outcomes.</summary>
/// <remarks>
/// The session lends the save command for the save alone and takes the connection back on dispose: a pooled store disposes
/// it, a lane store keeps it open for the next batch. The descriptors and payloads come from the store's message pool, so
/// the batch is its own message list: the pooled buffers never escape, and a list kept past dispose reads as empty.
/// <paramref name="external"/> (DeleteInline only, rented from the shared array pool and given back on dispose) says per
/// message whether its content is stored out of line, so the save marks that row instead of deleting it.
/// </remarks>
internal sealed class NpgsqlOutboxReadBatch(NpgsqlConnection connection, NpgsqlTransaction transaction,
    OutboxMessageBatch messages, bool[]? external, IOutboxDispatchSession session, NpgsqlOutboxStore store, OutboxReadLane lane)
    : IOutboxReadBatch, IReadOnlyList<OutboxStoredMessage>, IOutboxBatchIds
{
    private const int Open = 0, Finished = 1, Disposed = 2;
    private int _state;
    // The batch claimed by this batch's save took the connection and the transaction over, so this one must not end them.
    private bool _handedOver;
    // The save committed and the claim after it failed: ending that claim's transaction must not turn the save into an error.
    private bool _claimFailed;

    /// <summary>Set when the save failed midway, so a held connection is not reused.</summary>
    internal bool Faulted { get; private set; }

    public IReadOnlyList<OutboxStoredMessage> Messages => this;

    /// <summary>Zero once disposed: the pooled buffers may already belong to the next batch.</summary>
    public int Count => Volatile.Read(ref _state) == Disposed ? 0 : messages.Count;

    public OutboxStoredMessage this[int index]
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) == Disposed, this);
            return messages[index];
        }
    }

    /// <summary>The dispatcher's id read: one call and one check per batch instead of a whole message per row.</summary>
    public void CopyIdsTo(Span<Guid> destination)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) == Disposed, this);
        messages.CopyIdsTo(destination);
    }

    public IEnumerator<OutboxStoredMessage> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>For failure tests only: never use it to replace or reconnect the owning session.</summary>
    internal NpgsqlConnection Connection => connection;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        CancellationToken ct = default)
    {
        BeginSave(confirmed.Span, failures.Span);
        var save = session.RentSave();
        try
        {
            var command = save.Bind(connection, transaction, confirmed.Span, failures.Span, 0, messages, External);
            await save.EnsurePreparedAsync(ct);
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DivisionByZero)
        {
            ThrowHelper.ThrowInvalidOperationException("An outbox outcome did not update its row, so the batch was rolled back.", ex);
        }
        catch
        {
            Faulted = true;
            throw;
        }
        // Runs only after the round trip finished, so no value is cleared while Npgsql still writes it.
        finally { session.ReturnSave(save); }
        return new OutboxSavedOutcomes(confirmed.Length, failures.Length, messages.Count - confirmed.Length - failures.Length);
    }

    /// <summary>
    /// The save and the fresh lane's next claim as one command: outcomes, COMMIT, BEGIN, a marker row, the claim. Once the
    /// reader stands on the marker the COMMIT has succeeded, so whatever fails after it is the claim's failure and is not
    /// reported as a failed save. The next batch takes over this batch's connection and transaction object. With no
    /// eligible row this batch keeps them and ends the empty transaction when it is disposed.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask<OutboxSavedAndNext> SaveAndReadNextAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        int batchSize, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        // Only the fresh lane is drained batch after batch, and a save without outcomes is not followed by a read.
        if (lane != OutboxReadLane.Fresh || (confirmed.IsEmpty && failures.IsEmpty))
            return new OutboxSavedAndNext(await SaveAsync(confirmed, failures, ct), null);
        BeginSave(confirmed.Span, failures.Span);
        var saved = new OutboxSavedOutcomes(confirmed.Length, failures.Length, messages.Count - confirmed.Length - failures.Length);
        OutboxMessageBatch? next = null;
        bool[]? nextExternal = null;
        var committed = false;
        var save = session.RentSave();
        try
        {
            var command = save.Bind(connection, transaction, confirmed.Span, failures.Span, batchSize, messages, External);
            await save.EnsurePreparedAsync(ct);
            await using var reader = await command.ExecuteReaderAsync(store.ReadBehavior, ct);
            // The reader starts on the first outcome statement's result; the marker is the next result after the last one.
            for (var outcomes = save.Outcomes; outcomes > 0; outcomes--)
                await reader.NextResultAsync(ct);
            committed = true;
            if (await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
            {
                next = store.Batches.Get();
                next.Lease(batchSize, store.StrictContentLeases);
                // Only a DeleteInline batch has flags, and so does the batch its save claims.
                if (external is not null) nextExternal = ArrayPool<bool>.Shared.Rent(batchSize);
                await NpgsqlOutboxStore.ReadMessagesAsync(reader, next, ct, onRow: true, nextExternal);
            }
        }
        catch (PostgresException ex) when (!committed && ex.SqlState == PostgresErrorCodes.DivisionByZero)
        {
            ThrowHelper.ThrowInvalidOperationException("An outbox outcome did not update its row, so the batch was rolled back.", ex);
        }
        catch when (!committed)
        {
            Faulted = true;
            throw;
        }
        // The claim failed after the commit. The caller reads again as usual, and that read reports whatever is still wrong.
        catch
        {
            Faulted = true;
            _claimFailed = true;
            if (next is not null) store.Batches.Return(next);
            if (nextExternal is not null) ArrayPool<bool>.Shared.Return(nextExternal);
            return new OutboxSavedAndNext(saved, null);
        }
        // Runs only after the reader is closed, so no value is cleared while Npgsql still writes it.
        finally { session.ReturnSave(save); }
        if (next is null) return new OutboxSavedAndNext(saved, EmptyOutboxReadBatch.Instance);
        _handedOver = true;
        return new OutboxSavedAndNext(saved, new NpgsqlOutboxReadBatch(connection, transaction, next, nextExternal, session, store, lane));
    }

    // The flags of the messages read; empty without DeleteInline.
    private ReadOnlySpan<bool> External => external is null ? default : external.AsSpan(0, messages.Count);

    /// <summary>Marks the batch saved, so a second save fails, and checks that every outcome belongs to it.</summary>
    private void BeginSave(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures)
    {
        var state = Interlocked.CompareExchange(ref _state, Finished, Open);
        ObjectDisposedException.ThrowIf(state == Disposed, this);
        if (state != Open) ThrowHelper.ThrowInvalidOperationException("This outbox batch has already been saved, or its save failed. Dispose it and read again.");
        RequireOwned(confirmed, failures);
    }

    // 4 KB of stack: a 100-message batch with an outcome per message needs 200 slots.
    private const int StackScratchGuids = 256;

    /// <summary>The walk in batch order when it matches every outcome, otherwise the sorted check, which also words the error.</summary>
    private void RequireOwned(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures)
    {
        if (confirmed.Length + failures.Length == 0 || OwnedInBatchOrder(confirmed, failures)) return;
        RequireOwnedSorted(confirmed, failures);
    }

    /// <summary>
    /// The dispatcher reports successes and failures each in batch order, so one walk over the batch matches them all. A row
    /// takes at most one outcome, so a walk that consumes both lists has proved every outcome owned and single. A foreign id,
    /// a duplicate or another order leaves an outcome unmatched; the walk stops once the rows left cannot match the outcomes
    /// left, and returns false.
    /// </summary>
    private bool OwnedInBatchOrder(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures)
    {
        int c = 0, f = 0;
        var count = messages.Count;
        for (var i = 0; i < count; i++)
        {
            if (count - i < confirmed.Length - c + failures.Length - f) return false;
            var id = messages.GetId(i);
            if (c < confirmed.Length && confirmed[c] == id) c++;
            else if (f < failures.Length && failures[f].Id == id) f++;
            if (c == confirmed.Length && f == failures.Length) return true;
        }
        return false;
    }

    /// <summary>Sorted comparison, so validating a batch uses scratch space instead of allocating a set.</summary>
    [SkipLocalsInit]
    private void RequireOwnedSorted(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures)
    {
        var total = confirmed.Length + failures.Length;
        var size = total + messages.Count;
        // Both slices are filled before either is read, including when the scratch space comes from the pool.
        using var rental = size <= StackScratchGuids ? new SpanOwner<Guid>(stackalloc Guid[size]) : new SpanOwner<Guid>(size);
        var scratch = rental.Span;
        var outcomes = scratch[..total];
        confirmed.CopyTo(outcomes);
        for (var i = 0; i < failures.Length; i++) outcomes[confirmed.Length + i] = failures[i].Id;
        outcomes.Sort();
        var owned = scratch.Slice(total, messages.Count);
        messages.CopyIdsTo(owned);
        owned.Sort();
        var position = 0;
        for (var i = 0; i < outcomes.Length; i++)
        {
            ref readonly var outcome = ref outcomes[i];
            if (i > 0 && outcome == outcomes[i - 1]) ThrowHelper.ThrowInvalidOperationException("An outbox message has more than one outcome.");
            while (position < owned.Length && owned[position].CompareTo(outcome) < 0) position++;
            if (position == owned.Length || owned[position] != outcome) ThrowHelper.ThrowInvalidOperationException("An outbox outcome does not belong to this batch.");
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _state, Disposed) == Disposed) return;
        try
        {
            if (!_handedOver) await EndAsync(connection, transaction, session, !Faulted);
        }
        catch when (_claimFailed)
        {
            // The save committed; ending the failed claim's transaction must not turn it into an error.
        }
        finally
        {
            store.Batches.Return(messages);
            if (external is not null) ArrayPool<bool>.Shared.Return(external);
        }
    }

    /// <summary>Ends the transaction and gives the connection back; a connection whose rollback failed is not reused.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    internal static async ValueTask EndAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        IOutboxDispatchSession session, bool reusable)
    {
        try
        {
            // Rolls back unless a COMMIT already ended the transaction.
            if (transaction is not null) await transaction.DisposeAsync();
        }
        catch
        {
            reusable = false;
            throw;
        }
        finally { await session.ReleaseAsync(connection, reusable); }
    }

    /// <summary>
    /// Ends an empty read's transaction after the caller has its answer. Nothing awaits this, so it never throws; a rollback
    /// that fails leaves a broken connection, which the session closes instead of reusing.
    /// </summary>
    internal static async Task EndInBackgroundAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IOutboxDispatchSession session)
    {
        try { await EndAsync(connection, transaction, session, reusable: true); }
        catch (Exception)
        {
            // ponytail: not logged, since the store logs only partition maintenance; the next read reports the same fault.
        }
    }
}

/// <summary>What a read that found no rows returns: it holds nothing, so one instance serves every empty read.</summary>
internal sealed class EmptyOutboxReadBatch : IOutboxReadBatch
{
    internal static readonly EmptyOutboxReadBatch Instance = new();

    public IReadOnlyList<OutboxStoredMessage> Messages => [];

    /// <summary>Saves nothing and returns zero outcomes; any outcome is rejected, since no message belongs to this batch.</summary>
    public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        CancellationToken ct = default)
    {
        if (!confirmed.IsEmpty || !failures.IsEmpty) ThrowHelper.ThrowInvalidOperationException("An outbox outcome does not belong to this batch.");
        return default;
    }

    public ValueTask DisposeAsync() => default;
}
