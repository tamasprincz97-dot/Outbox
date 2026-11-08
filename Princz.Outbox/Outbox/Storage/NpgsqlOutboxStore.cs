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

    /// <summary>A connection and whatever must be disposed to give it back.</summary>
    internal readonly struct ConnectionLease(NpgsqlConnection connection, IAsyncDisposable owner) : IAsyncDisposable, IDisposable
    {
        internal NpgsqlConnection Connection => connection;
        public ValueTask DisposeAsync() => owner?.DisposeAsync() ?? ValueTask.CompletedTask;
        // The owner is also IDisposable; a slot drops its lease synchronously.
        public void Dispose() => (owner as IDisposable)?.Dispose();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ConnectionLease> OpenAsync(CancellationToken ct)
    {
        if (_dataSource is not null)
        {
            var pooled = await _dataSource.OpenConnectionAsync(ct);
            return new ConnectionLease(pooled, pooled);
        }
        // A clone keeps the context's data source and credentials, so the slot holds only a connection, not a whole context
        // (or a pooled context's lease) for as long as it stays pooled.
        NpgsqlConnection clone;
        await using (var context = _createContext!())
        {
            var connection = context.Database.GetDbConnection() as NpgsqlConnection
                ?? ThrowHelper.ThrowNotSupportedException<NpgsqlConnection>("The outbox store requires a PostgreSQL DbContext.");
            clone = (NpgsqlConnection)((ICloneable)connection).Clone();
        }
        try
        {
            await clone.OpenAsync(ct);
            return new ConnectionLease(clone, clone);
        }
        catch
        {
            await clone.DisposeAsync();
            throw;
        }
    }

    internal const string ReadSql = """
        SELECT id, type_id, retry_count, octet_length(content), content
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY occurred_on_utc, id LIMIT $1 FOR UPDATE SKIP LOCKED
        """;
    // Dispatch slots outlive their batch: a warm store reuses the slot's open connection, prepared commands and buffers.
    private readonly Microsoft.Extensions.ObjectPool.ObjectPool<NpgsqlBatchBuffers> _buffers = NpgsqlBatchBuffers.CreatePool();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        NpgsqlOutboxReadBatch? owner = null;
        NpgsqlTransaction? transaction = null;
        NpgsqlBatchBuffers? slot = null;
        try
        {
            slot = _buffers.Get();
            // A retained slot whose connection broke while idle is dropped; a fresh one opens its own connection.
            while (slot.Connection is not null && !slot.IsUsable)
            {
                slot.Dispose();
                slot = _buffers.Get();
            }
            if (slot.Connection is null) slot.Attach(await OpenAsync(ct));
            transaction = await slot.Connection!.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await slot.ReadAsync(transaction, batchSize, ct);
            owner = new NpgsqlOutboxReadBatch(transaction, slot, _buffers);
            // With nothing to publish, the slot goes straight back to the pool for the next read. Disposing twice is safe.
            if (slot.Messages.Count == 0) await owner.DisposeAsync();
            return owner;
        }
        catch
        {
            if (owner is not null) await owner.DisposeAsync();
            else
            {
                // A failed or canceled read may leave the connection mid-statement, so the slot is dropped, not pooled.
                try { if (transaction is not null) await transaction.DisposeAsync(); }
                finally { slot?.Dispose(); }
            }
            throw;
        }
    }

    /// <summary>Reads id, type id, retry count, content length and content, in that order.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask ReadMessagesAsync(NpgsqlDataReader reader, OutboxMessageBatch batch, CancellationToken ct)
    {
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetGuid(0);
            var typeId = reader.GetInt32(1);
            var retryCount = reader.GetInt32(2);
            var size = reader.GetInt32(3);
            // Straight into the batch's payload slab: no per-message buffer.
            await using (var stream = reader.GetStream(4))
                await stream.ReadExactlyAsync(batch.ReservePayload(size), ct);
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
            lease = await OpenAsync(ct);
            await using var command = lease.Connection.CreateCommand();
            command.CommandText = """
                SELECT id, type_id, retry_count, error, failed_permanently_on_utc
                FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL
                ORDER BY failed_permanently_on_utc, id LIMIT $1
                """;
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = limit });
            var items = new List<OutboxDeadLetter>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                items.Add(new OutboxDeadLetter(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetDateTime(4)));
            return items;
        }
        finally { await lease.DisposeAsync(); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ConnectionLease lease = default;
        try
        {
            lease = await OpenAsync(ct);
            await using var transaction = await lease.Connection.BeginTransactionAsync(ct);
            // Unlike a forgotten completion, which only publishes again, a forgotten replay silently dead-letters the message again.
            await using (var durable = lease.Connection.CreateCommand())
            {
                durable.CommandText = "SET LOCAL synchronous_commit = on";
                await durable.ExecuteNonQueryAsync(ct);
            }
            await using var command = lease.Connection.CreateCommand();
            command.CommandText = """
                UPDATE outbox.outbox_messages SET retry_count = 0, error = NULL, next_retry_at = NULL,
                    failed_permanently_on_utc = NULL
                WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL
                """;
            command.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
            var replayed = await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            return replayed;
        }
        finally { await lease.DisposeAsync(); }
    }

    /// <summary>Closes the connections of the retained dispatch slots; slots still in use close when their batch ends.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        (_buffers as IDisposable)?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
