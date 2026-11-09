using DotNext.Buffers;
using System.Collections;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>Holds the row locks of one read. The reading connection and transaction are the only way to save its outcomes.</summary>
/// <remarks>
/// The session lends the save command for the save alone and takes the connection back on dispose: a pooled store disposes
/// it, a lane store keeps it open for the next batch. The descriptors and payloads come from the store's message pool, so
/// the batch is its own message list: the pooled buffers never escape, and a list kept past dispose reads as empty.
/// </remarks>
internal sealed class NpgsqlOutboxReadBatch(NpgsqlConnection connection, NpgsqlTransaction transaction,
    OutboxMessageBatch messages, IOutboxDispatchSession session, ObjectPool<OutboxMessageBatch> batches)
    : IOutboxReadBatch, IReadOnlyList<OutboxStoredMessage>
{
    private const int Open = 0, Finished = 1, Disposed = 2;
    private int _state;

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

    public IEnumerator<OutboxStoredMessage> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>For failure tests only: never use it to replace or reconnect the owning session.</summary>
    internal NpgsqlConnection Connection => connection;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        TimeSpan[] retryIntervals, CancellationToken ct = default)
    {
        var state = Interlocked.CompareExchange(ref _state, Finished, Open);
        ObjectDisposedException.ThrowIf(state == Disposed, this);
        if (state != Open) ThrowHelper.ThrowInvalidOperationException("This outbox batch has already been saved, or its save failed. Dispose it and read again.");
        if (!failures.IsEmpty)
        {
            ArgumentNullException.ThrowIfNull(retryIntervals);
            ArgumentOutOfRangeException.ThrowIfZero(retryIntervals.Length);
        }
        RequireOwned(confirmed.Span, failures.Span);

        var save = session.RentSave();
        try
        {
            var command = save.Bind(connection, transaction, confirmed.Span, failures.Span, retryIntervals);
            await command.EnsurePreparedAsync(ct);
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

    // 4 KB of stack: a 100-message batch with an outcome per message needs 200 slots.
    private const int StackScratchGuids = 256;

    /// <summary>Sorted comparison, so validating a batch uses scratch space instead of allocating a set.</summary>
    private void RequireOwned(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures)
    {
        var total = confirmed.Length + failures.Length;
        if (total == 0) return;
        var size = total + messages.Count;
        using var rental = size <= StackScratchGuids ? new SpanOwner<Guid>(stackalloc Guid[size]) : new SpanOwner<Guid>(size);
        var scratch = rental.Span;
        var outcomes = scratch[..total];
        confirmed.CopyTo(outcomes);
        for (var i = 0; i < failures.Length; i++) outcomes[confirmed.Length + i] = failures[i].Id;
        outcomes.Sort();
        var owned = scratch.Slice(total, messages.Count);
        for (var i = 0; i < owned.Length; i++) owned[i] = messages[i].Id;
        owned.Sort();
        var position = 0;
        for (var i = 0; i < outcomes.Length; i++)
        {
            if (i > 0 && outcomes[i] == outcomes[i - 1]) ThrowHelper.ThrowInvalidOperationException("An outbox message has more than one outcome.");
            while (position < owned.Length && owned[position].CompareTo(outcomes[i]) < 0) position++;
            if (position == owned.Length || owned[position] != outcomes[i]) ThrowHelper.ThrowInvalidOperationException("An outbox outcome does not belong to this batch.");
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _state, Disposed) == Disposed) return;
        try { await EndAsync(connection, transaction, session, !Faulted); }
        finally { batches.Return(messages); }
    }

    /// <summary>Ends the transaction and gives the connection back; a connection whose rollback failed is not reused.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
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
}

/// <summary>What a read that found no rows returns: it holds nothing, so one instance serves every empty read.</summary>
internal sealed class EmptyOutboxReadBatch : IOutboxReadBatch
{
    internal static readonly EmptyOutboxReadBatch Instance = new();

    public IReadOnlyList<OutboxStoredMessage> Messages => [];

    /// <summary>Saves nothing and returns zero outcomes; any outcome is rejected, since no message belongs to this batch.</summary>
    public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
        TimeSpan[] retryIntervals, CancellationToken ct = default)
    {
        if (!confirmed.IsEmpty || !failures.IsEmpty) ThrowHelper.ThrowInvalidOperationException("An outbox outcome does not belong to this batch.");
        return default;
    }

    public ValueTask DisposeAsync() => default;
}
