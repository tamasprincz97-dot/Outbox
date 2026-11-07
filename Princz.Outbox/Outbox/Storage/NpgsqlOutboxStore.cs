using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>A data-source-scoped PostgreSQL outbox store. The caller owns the data source.</summary>
public sealed class NpgsqlOutboxStore : IOutboxStore, IDisposable, IAsyncDisposable
{
    private readonly NpgsqlDataSource? _dataSource;
    private readonly Func<DbContext>? _createContext;
    private int _disposed;

    public NpgsqlOutboxStore(NpgsqlDataSource dataSource) =>
        _dataSource = dataSource ?? ThrowHelper.ThrowArgumentNullException<NpgsqlDataSource>(nameof(dataSource));

    /// <summary>
    /// Every batch and administrative call gets its own context from a singleton factory, so one store serves concurrent
    /// batches. Factory-created contexts keep their provider configuration; business contexts are never enlisted.
    /// </summary>
    internal NpgsqlOutboxStore(Func<DbContext> createContext) => _createContext = createContext;

    /// <summary>A connection and whatever must be disposed to give it back: the pooled connection itself, or its context.</summary>
    internal readonly struct ConnectionLease(NpgsqlConnection connection, IAsyncDisposable owner) : IAsyncDisposable
    {
        internal NpgsqlConnection Connection => connection;
        public ValueTask DisposeAsync() => owner?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ConnectionLease> OpenAsync(CancellationToken ct)
    {
        if (_dataSource is not null)
        {
            var pooled = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            return new ConnectionLease(pooled, pooled);
        }
        var context = _createContext!();
        try
        {
            var connection = context.Database.GetDbConnection() as NpgsqlConnection
                ?? ThrowHelper.ThrowNotSupportedException<NpgsqlConnection>("The outbox store requires a PostgreSQL DbContext.");
            // The context opened it, so disposing the context closes it.
            await context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            return new ConnectionLease(connection, context);
        }
        catch
        {
            await context.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal const string ReadSql = """
        SELECT id, type_id, retry_count, octet_length(content), content
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (leased_until IS NULL OR leased_until < clock_timestamp())
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY occurred_on_utc, id LIMIT $1 FOR UPDATE SKIP LOCKED
        """;
    // Batch buffers outlive their batch, so a warm store reuses descriptors, payload slabs and outcome statements.
    private readonly Microsoft.Extensions.ObjectPool.ObjectPool<NpgsqlBatchBuffers> _buffers = NpgsqlBatchBuffers.CreatePool();
    private readonly NpgsqlCommandPool _read = new(static () => Command(ReadSql, new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer }));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        NpgsqlOutboxReadBatch? owner = null;
        ConnectionLease lease = default;
        NpgsqlTransaction? transaction = null;
        NpgsqlBatchBuffers? buffers = null;
        try
        {
            lease = await OpenAsync(ct).ConfigureAwait(false);
            transaction = await lease.Connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            buffers = _buffers.Get();
            buffers.Messages.Lease(batchSize);
            var command = _read.Rent(lease.Connection);
            try
            {
                command.Transaction = transaction;
                ((NpgsqlParameter<int>)command.Parameters[0]).TypedValue = batchSize;
                await command.PrepareAsync(ct).ConfigureAwait(false);
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                await ReadMessagesAsync(reader, buffers.Messages, ct).ConfigureAwait(false);
            }
            finally { _read.Return(command); }
            owner = new NpgsqlOutboxReadBatch(lease, transaction, buffers, _buffers);
            // With nothing to publish, there is no reason to hold a connection until the caller disposes.
            if (buffers.Messages.Count == 0) await owner.DisposeAsync().ConfigureAwait(false);
            return owner;
        }
        catch
        {
            if (owner is not null) await owner.DisposeAsync().ConfigureAwait(false);
            else
            {
                try { if (transaction is not null) await transaction.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    if (buffers is not null) _buffers.Return(buffers);
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
            throw;
        }
    }

    /// <summary>Reads id, type id, retry count, content length and content, in that order.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask ReadMessagesAsync(NpgsqlDataReader reader, OutboxMessageBatch batch, CancellationToken ct)
    {
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var typeId = reader.GetInt32(1);
            var retryCount = reader.GetInt32(2);
            var size = reader.GetInt32(3);
            // Straight into the batch's payload slab: no per-message buffer.
            await using (var stream = reader.GetStream(4))
                await stream.ReadExactlyAsync(batch.ReservePayload(size), ct).ConfigureAwait(false);
            batch.Add(id, typeId, size, retryCount);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ConnectionLease lease = default;
        try
        {
            lease = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = lease.Connection.CreateCommand();
            command.CommandText = """
                SELECT id, type_id, retry_count, error, failed_permanently_on_utc
                FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL
                ORDER BY failed_permanently_on_utc, id LIMIT $1
                """;
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = limit });
            var items = new List<OutboxDeadLetter>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                items.Add(new OutboxDeadLetter(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetDateTime(4)));
            return items;
        }
        finally { await lease.DisposeAsync().ConfigureAwait(false); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ConnectionLease lease = default;
        try
        {
            lease = await OpenAsync(ct).ConfigureAwait(false);
            await using var transaction = await lease.Connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            // Unlike a forgotten completion, which only publishes again, a forgotten replay silently dead-letters the message again.
            await using (var durable = lease.Connection.CreateCommand())
            {
                durable.CommandText = "SET LOCAL synchronous_commit = on";
                await durable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await using var command = lease.Connection.CreateCommand();
            command.CommandText = """
                UPDATE outbox.outbox_messages SET retry_count = 0, error = NULL, next_retry_at = NULL,
                    failed_permanently_on_utc = NULL, locked_by = NULL, leased_until = NULL
                WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL
                """;
            command.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
            var replayed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return replayed;
        }
        finally { await lease.DisposeAsync().ConfigureAwait(false); }
    }

    internal static NpgsqlCommand Command(string sql, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql);
        command.Parameters.AddRange(parameters);
        return command;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _read.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
