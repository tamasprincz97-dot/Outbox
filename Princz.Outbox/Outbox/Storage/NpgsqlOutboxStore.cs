using CommunityToolkit.Diagnostics;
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
    private readonly NpgsqlConnection? _scopedConnection;
    private readonly IDisposable? _contextOwner;
    private int _scopedBatchActive;
    private int _disposed;

    public NpgsqlOutboxStore(NpgsqlDataSource dataSource) =>
        _dataSource = dataSource ?? ThrowHelper.ThrowArgumentNullException<NpgsqlDataSource>(nameof(dataSource));

    // Factory-created EF contexts retain their provider/data-source configuration. Such a context
    // belongs to this store alone and holds one batch at a time; business contexts are never enlisted.
    internal NpgsqlOutboxStore(NpgsqlConnection connection, IDisposable contextOwner)
    {
        _scopedConnection = connection;
        _contextOwner = contextOwner;
    }

    private readonly struct ConnectionLease(NpgsqlConnection connection, bool owns, bool opened) : IAsyncDisposable
    {
        internal NpgsqlConnection Connection => connection;
        public ValueTask DisposeAsync() => owns ? connection.DisposeAsync()
            : opened ? new ValueTask(connection.CloseAsync()) : ValueTask.CompletedTask;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ConnectionLease> OpenAsync(CancellationToken ct)
    {
        if (_dataSource is not null)
            return new ConnectionLease(await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false), owns: true, opened: true);
        var connection = _scopedConnection!;
        var opened = connection.State != ConnectionState.Open;
        if (opened) await connection.OpenAsync(ct).ConfigureAwait(false);
        return new ConnectionLease(connection, owns: false, opened);
    }

    internal const string ReadSql = """
        SELECT id, type_id, retry_count, octet_length(content), content
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (leased_until IS NULL OR leased_until < clock_timestamp())
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY occurred_on_utc, id LIMIT $1 FOR UPDATE SKIP LOCKED
        """;
    private readonly NpgsqlCommandPool _read = new(static () => Command(ReadSql, new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer }));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        EnterScopedBatch();
        NpgsqlOutboxReadBatch? owner = null;
        ConnectionLease lease = default;
        NpgsqlTransaction? transaction = null;
        OutboxMessageBatch? messages = null;
        try
        {
            lease = await OpenAsync(ct).ConfigureAwait(false);
            transaction = await lease.Connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            messages = new OutboxMessageBatch(batchSize);
            var command = _read.Rent(lease.Connection);
            try
            {
                command.Transaction = transaction;
                ((NpgsqlParameter<int>)command.Parameters[0]).TypedValue = batchSize;
                await command.PrepareAsync(ct).ConfigureAwait(false);
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                await ReadMessagesAsync(reader, messages, ct).ConfigureAwait(false);
            }
            finally { _read.Return(command); }
            var held = lease;
            owner = new NpgsqlOutboxReadBatch(lease.Connection, transaction, messages, () => ReleaseAsync(held));
            // With nothing to publish, there is no reason to hold a connection until the caller disposes.
            if (messages.Count == 0) await owner.DisposeAsync().ConfigureAwait(false);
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
                    messages?.Dispose();
                    await ReleaseAsync(lease).ConfigureAwait(false);
                }
            }
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReleaseAsync(ConnectionLease lease)
    {
        try { if (lease.Connection is not null) await lease.DisposeAsync().ConfigureAwait(false); }
        finally { Volatile.Write(ref _scopedBatchActive, 0); }
    }

    /// <summary>A scoped EF connection can hold only one transaction and one command at a time.</summary>
    private void EnterScopedBatch()
    {
        if (_scopedConnection is not null && Interlocked.CompareExchange(ref _scopedBatchActive, 1, 0) != 0)
            ThrowHelper.ThrowInvalidOperationException("This scoped outbox store already holds a batch. Use one scope per batch.");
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
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                await using (var stream = reader.GetStream(4))
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
                batch.Add(id, typeId, buffer, size, retryCount);
            }
            catch { ArrayPool<byte>.Shared.Return(buffer); throw; }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        EnterScopedBatch();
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
        finally { await ReleaseAsync(lease).ConfigureAwait(false); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        EnterScopedBatch();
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
        finally { await ReleaseAsync(lease).ConfigureAwait(false); }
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
        _contextOwner?.Dispose();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _read.Dispose();
        if (_contextOwner is IAsyncDisposable owner) await owner.DisposeAsync().ConfigureAwait(false);
        else _contextOwner?.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
