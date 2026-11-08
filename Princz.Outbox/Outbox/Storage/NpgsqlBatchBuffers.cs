using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// One dispatch slot: a dedicated open connection with its prepared read command and save batch, plus the message
/// descriptors, the payload slab and the outcome parameter lists. A store pools slots, so a warm batch opens no connection,
/// prepares nothing and allocates none of these.
/// </summary>
/// <remarks>
/// The commands are bound to the slot's one connection for the slot's whole life and only the transaction changes per batch.
/// Npgsql tracks a prepared statement by name per physical connection and does not re-check it when a command moves, so
/// prepared objects must never move to another connection. A slot whose connection breaks, or whose save failed, is dropped
/// (its connection closed), never pooled; the next batch gets a fresh slot. Owned by exactly one batch at a time.
/// </remarks>
internal sealed class NpgsqlBatchBuffers : IDisposable
{
    private const int RetainedListCapacity = 4096;

    private NpgsqlOutboxStore.ConnectionLease _lease;
    private readonly NpgsqlCommand _read = new(NpgsqlOutboxStore.ReadSql);
    private readonly NpgsqlParameter<int> _readLimit = new() { NpgsqlDbType = NpgsqlDbType.Integer };
    private readonly NpgsqlBatch _save = new();
    private readonly NpgsqlBatchCommand _complete = new(NpgsqlOutboxReadBatch.CompleteSql);
    private readonly NpgsqlBatchCommand _retry = new(NpgsqlOutboxReadBatch.RetrySql);
    private readonly NpgsqlBatchCommand _probe = new("SELECT 1");
    private readonly NpgsqlBatchCommand _commit = new("COMMIT");
    private readonly List<Guid> _completed = [];
    private readonly List<Guid> _retryIds = [];
    private readonly List<int> _retryCounts = [];
    private readonly List<string> _retryErrors = [];
    private readonly List<TimeSpan> _retryDelays = [];
    private readonly NpgsqlParameter<int> _maxRetries = new() { NpgsqlDbType = NpgsqlDbType.Integer };

    internal NpgsqlBatchBuffers()
    {
        _read.Parameters.Add(_readLimit);
        _complete.Parameters.Add(new NpgsqlParameter<List<Guid>> { DataTypeName = "uuid[]", TypedValue = _completed });
        _retry.Parameters.Add(new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = _retryIds });
        _retry.Parameters.Add(new NpgsqlParameter<List<int>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = _retryCounts });
        _retry.Parameters.Add(new NpgsqlParameter<List<string>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = _retryErrors });
        _retry.Parameters.Add(new NpgsqlParameter<List<TimeSpan>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Interval, TypedValue = _retryDelays });
        _retry.Parameters.Add(_maxRetries);
    }

    internal OutboxMessageBatch Messages { get; } = new(capacity: 1, reusable: true);

    /// <summary>The slot's connection; <see langword="null"/> until <see cref="Attach"/>.</summary>
    internal NpgsqlConnection? Connection { get; private set; }

    /// <summary>False once the connection is closed or broken; such a slot must be dropped.</summary>
    internal bool IsUsable => Connection is { FullState: ConnectionState.Open };

    /// <summary>Gives a new slot its connection, once. The commands stay bound to it until the slot is dropped.</summary>
    internal void Attach(NpgsqlOutboxStore.ConnectionLease lease)
    {
        _lease = lease;
        Connection = lease.Connection;
        _read.Connection = Connection;
        _save.Connection = Connection;
    }

    /// <summary>Locks and reads up to <paramref name="batchSize"/> eligible rows into <see cref="Messages"/>.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask ReadAsync(NpgsqlTransaction transaction, int batchSize, CancellationToken ct)
    {
        Messages.Lease(batchSize);
        _read.Transaction = transaction;
        _readLimit.TypedValue = batchSize;
        try
        {
            // Prepared on this slot's connection by its first batch; later calls find it and send nothing.
            await _read.PrepareAsync(ct);
            await using var reader = await _read.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            await NpgsqlOutboxStore.ReadMessagesAsync(reader, Messages, ct);
        }
        finally { _read.Transaction = null; }
    }

    /// <summary>Saves the outcomes and commits in one round trip on the batch's own connection and transaction.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SaveAsync(NpgsqlTransaction transaction, ReadOnlyMemory<Guid> confirmed,
        ReadOnlyMemory<OutboxRetry> failures, TimeSpan[] retryIntervals, CancellationToken ct)
    {
        Stage(confirmed.Span, failures.Span, retryIntervals);
        _save.Transaction = transaction;
        try
        {
            await _save.PrepareAsync(ct);
            await _save.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            // Runs only after the round trip finished, so no value is cleared while Npgsql still writes it.
            _save.Transaction = null;
            _completed.Clear();
            _retryIds.Clear();
            _retryCounts.Clear();
            _retryErrors.Clear();
            _retryDelays.Clear();
        }
    }

    private void Stage(ReadOnlySpan<Guid> confirmed, ReadOnlySpan<OutboxRetry> failures, TimeSpan[] retryIntervals)
    {
        var commands = _save.BatchCommands;
        commands.Clear();
        if (!confirmed.IsEmpty)
        {
            _completed.AddRange(confirmed);
            commands.Add(_complete);
        }
        if (!failures.IsEmpty)
        {
            foreach (var failure in failures)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(failure.RetryCount);
                ArgumentNullException.ThrowIfNull(failure.Error);
                _retryIds.Add(failure.Id);
                _retryCounts.Add(failure.RetryCount);
                _retryErrors.Add(OutboxErrorText.ForStorage(failure.Error));
                _retryDelays.Add(retryIntervals[Math.Min(failure.RetryCount, retryIntervals.Length - 1)]);
            }
            _maxRetries.TypedValue = retryIntervals.Length;
            commands.Add(_retry);
        }
        // Without an outcome statement, probe first so an aborted transaction cannot silently roll back at COMMIT.
        if (commands.Count == 0) commands.Add(_probe);
        commands.Add(_commit);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _read.Dispose();
        _save.Dispose();
        Messages.ReleaseArrays();
        _lease.Dispose();
        Connection = null;
    }

    /// <summary>
    /// Retains at most as many slots as batches ran at once (the pool never creates more than are rented), bounded per store.
    /// Disposing the pool closes the retained slots' connections, and slots returned after that.
    /// </summary>
    internal static ObjectPool<NpgsqlBatchBuffers> CreatePool() =>
        new DefaultObjectPoolProvider { MaximumRetained = Math.Max(4, Environment.ProcessorCount) }.Create(new Policy());

    private sealed class Policy : PooledObjectPolicy<NpgsqlBatchBuffers>
    {
        public override NpgsqlBatchBuffers Create() => new();

        public override bool Return(NpgsqlBatchBuffers buffers)
        {
            buffers.Messages.Recycle();
            // false: the disposable pool disposes the slot, closing its connection.
            return buffers.IsUsable && buffers._completed.Capacity <= RetainedListCapacity && buffers._retryIds.Capacity <= RetainedListCapacity;
        }
    }
}
