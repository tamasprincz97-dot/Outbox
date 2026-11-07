using System.Buffers;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.ObjectPool;
using Npgsql;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>Holds the row locks of one read. The reading connection and transaction are the only way to save its outcomes.</summary>
/// <remarks>
/// The lease is held by value, so handing it over allocates no release callback. Descriptors, payloads and outcome statements
/// live in pooled <see cref="NpgsqlBatchBuffers"/> that go back to the store's pool when this batch is disposed.
/// </remarks>
internal sealed class NpgsqlOutboxReadBatch(NpgsqlOutboxStore.ConnectionLease lease, NpgsqlTransaction transaction,
    NpgsqlBatchBuffers buffers, ObjectPool<NpgsqlBatchBuffers> pool) : IOutboxReadBatch
{
    private readonly OutboxMessageBatch messages = buffers.Messages;
    private bool _saveFailed;

    // Dividing by zero raises an error inside the transaction, so the COMMIT later in the same batch never runs.
    internal const string CompleteSql = """
        WITH updated AS (
            UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp(), locked_by = NULL, leased_until = NULL
            WHERE id = ANY($1::uuid[]) AND processed_on_utc IS NULL
            RETURNING id
        )
        SELECT 1 / CASE WHEN count(*) = cardinality($1::uuid[]) THEN 1 ELSE 0 END FROM updated
        """;
    internal const string RetrySql = """
        WITH updated AS (
            UPDATE outbox.outbox_messages m
            SET retry_count = r.count + 1, error = r.error,
                next_retry_at = CASE WHEN r.count + 1 >= $5 THEN NULL ELSE clock_timestamp() + r.delay END,
                failed_permanently_on_utc = CASE WHEN r.count + 1 >= $5 THEN clock_timestamp() ELSE NULL END,
                locked_by = NULL, leased_until = NULL
            FROM unnest($1::uuid[], $2::integer[], $3::text[], $4::interval[]) AS r(id, count, error, delay)
            WHERE m.id = r.id AND m.processed_on_utc IS NULL
            RETURNING m.id
        )
        SELECT 1 / CASE WHEN count(*) = cardinality($1::uuid[]) THEN 1 ELSE 0 END FROM updated
        """;

    private const int Open = 0, Finished = 1, Disposed = 2;
    private int _state;

    /// <summary>Empty once disposed: the pooled buffers may already belong to the next batch.</summary>
    public IReadOnlyList<OutboxStoredMessage> Messages => Volatile.Read(ref _state) == Disposed ? [] : messages;
    /// <summary>For failure tests only: never use it to replace or reconnect the owning session.</summary>
    internal NpgsqlConnection Connection => lease.Connection;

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

        _saveFailed = true;
        try
        {
            await buffers.SaveAsync(lease.Connection, transaction, confirmed, failures, retryIntervals, ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DivisionByZero)
        {
            ThrowHelper.ThrowInvalidOperationException("An outbox outcome did not update its row, so the batch was rolled back.", ex);
        }
        _saveFailed = false;
        return new OutboxSavedOutcomes(confirmed.Length, failures.Length, messages.Count - confirmed.Length - failures.Length);
    }

    /// <summary>Sorted comparison, so validating a batch rents scratch space instead of allocating a set.</summary>
    private void RequireOwned(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures)
    {
        var total = confirmed.Length + failures.Length;
        if (total == 0) return;
        var rented = ArrayPool<Guid>.Shared.Rent(total + messages.Count);
        try
        {
            var outcomes = rented.AsSpan(0, total);
            confirmed.CopyTo(outcomes);
            for (var i = 0; i < failures.Length; i++) outcomes[confirmed.Length + i] = failures[i].Id;
            outcomes.Sort();
            var owned = rented.AsSpan(total, messages.Count);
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
        finally { ArrayPool<Guid>.Shared.Return(rented); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _state, Disposed) == Disposed) return;
        try
        {
            // Rolls back unless the COMMIT above already ended the transaction.
            try { await transaction.DisposeAsync().ConfigureAwait(false); }
            finally { await lease.DisposeAsync().ConfigureAwait(false); }
        }
        finally
        {
            // A failed save may leave its driver objects mid-statement, so they are dropped rather than reused.
            if (_saveFailed) buffers.Dispose();
            else pool.Return(buffers);
        }
    }
}
