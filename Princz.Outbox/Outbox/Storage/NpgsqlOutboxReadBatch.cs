using System.Buffers;
using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>Holds the row locks of one read. The reading connection and transaction are the only way to save its outcomes.</summary>
internal sealed class NpgsqlOutboxReadBatch(NpgsqlOutboxStore store, NpgsqlOutboxStore.ConnectionLease lease,
    NpgsqlTransaction transaction, OutboxMessageBatch messages) : IOutboxReadBatch
{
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
    private static readonly ObjectPool<List<Guid>> CompletionIds = new DefaultObjectPool<List<Guid>>(new CompletionIdsPolicy());
    private static readonly ObjectPool<RetryParameters> RetryBuffers = new DefaultObjectPool<RetryParameters>(new RetryParametersPolicy());
    private int _state;

    public IReadOnlyList<OutboxStoredMessage> Messages => messages;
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

        List<Guid>? ids = null;
        RetryParameters? retries = null;
        try
        {
            await using var batch = new NpgsqlBatch(lease.Connection, transaction);
            if (!confirmed.IsEmpty)
            {
                ids = CompletionIds.Get();
                ids.AddRange(confirmed.Span);
                batch.BatchCommands.Add(CompleteCommand(ids));
            }
            if (!failures.IsEmpty)
            {
                retries = RetryBuffers.Get();
                batch.BatchCommands.Add(retries.CreateCommand(failures.Span, retryIntervals));
            }
            // Without an outcome statement, probe first so an aborted transaction cannot silently roll back at COMMIT.
            if (batch.BatchCommands.Count == 0) batch.BatchCommands.Add(new NpgsqlBatchCommand("SELECT 1"));
            batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
            await batch.PrepareAsync(ct).ConfigureAwait(false);
            await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DivisionByZero)
        {
            ThrowHelper.ThrowInvalidOperationException("An outbox outcome did not update its row, so the batch was rolled back.", ex);
        }
        finally
        {
            if (ids is not null) CompletionIds.Return(ids);
            if (retries is not null) RetryBuffers.Return(retries);
        }
        return new OutboxSavedOutcomes(confirmed.Length, failures.Length, messages.Count - confirmed.Length - failures.Length);
    }

    private static NpgsqlBatchCommand CompleteCommand(List<Guid> confirmed)
    {
        var command = new NpgsqlBatchCommand(CompleteSql);
        command.Parameters.Add(new NpgsqlParameter<List<Guid>> { DataTypeName = "uuid[]", TypedValue = confirmed });
        return command;
    }

    private sealed class CompletionIdsPolicy : PooledObjectPolicy<List<Guid>>
    {
        public override List<Guid> Create() => new();

        public override bool Return(List<Guid> ids)
        {
            ids.Clear();
            return ids.Capacity <= 4096;
        }
    }

    private sealed class RetryParameters
    {
        private Guid[] _ids = [];
        private int[] _counts = [];
        private string[] _errors = [];
        private TimeSpan[] _delays = [];

        internal NpgsqlBatchCommand CreateCommand(ReadOnlySpan<OutboxRetry> failures, TimeSpan[] retryIntervals)
        {
            var count = failures.Length;
            // Npgsql writes entire arrays, so only reuse a set when its length matches the batch.
            if (_ids.Length != count)
            {
                // Every value slot is written before a command sees the arrays.
                (_ids, _counts, _errors, _delays) = (GC.AllocateUninitializedArray<Guid>(count),
                    GC.AllocateUninitializedArray<int>(count), new string[count], GC.AllocateUninitializedArray<TimeSpan>(count));
            }

            for (var i = 0; i < count; i++)
            {
                ref readonly var failure = ref failures[i];
                ArgumentOutOfRangeException.ThrowIfNegative(failure.RetryCount);
                ArgumentNullException.ThrowIfNull(failure.Error);
                _ids[i] = failure.Id;
                _counts[i] = failure.RetryCount;
                _errors[i] = OutboxErrorText.ForStorage(failure.Error);
                _delays[i] = retryIntervals[Math.Min(failure.RetryCount, retryIntervals.Length - 1)];
            }
            var command = new NpgsqlBatchCommand(RetrySql);
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = _ids });
            command.Parameters.Add(new NpgsqlParameter<int[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = _counts });
            command.Parameters.Add(new NpgsqlParameter<string[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = _errors });
            command.Parameters.Add(new NpgsqlParameter<TimeSpan[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Interval, TypedValue = _delays });
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = retryIntervals.Length });
            return command;
        }

        internal bool Reset()
        {
            _errors.AsSpan().Clear();
            return _ids.Length <= 4096;
        }
    }

    private sealed class RetryParametersPolicy : PooledObjectPolicy<RetryParameters>
    {
        public override RetryParameters Create() => new();
        public override bool Return(RetryParameters parameters) => parameters.Reset();
    }

    /// <summary>Sorted comparison, so validating a batch rents scratch space instead of allocating a set.</summary>
    private void RequireOwned(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures)
    {
        var total = confirmed.Length + failures.Length;
        if (total == 0) return;
        // The reader supplies unique primary keys. A fully successful dispatch preserves their order.
        if (failures.IsEmpty && confirmed.Length == messages.Count)
        {
            var i = 0;
            while (i < confirmed.Length && confirmed[i] == messages[i].Id) i++;
            if (i == confirmed.Length)
                return;
        }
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
            finally { await store.ReleaseAsync(lease).ConfigureAwait(false); }
        }
        finally { messages.Dispose(); }
    }
}
