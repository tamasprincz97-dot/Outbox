using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>
/// What both PostgreSQL outbox stores share: the SQL, the administrative calls and the dispatch read. The two differ only in
/// where a batch's connection and commands come from: <see cref="NpgsqlPooledOutboxStore"/> rents a pooled connection per
/// batch, <see cref="NpgsqlLaneOutboxStore"/> keeps a few open ones. The caller owns the data source.
/// </summary>
public abstract class NpgsqlOutboxStore : IOutboxStore, IDisposable, IAsyncDisposable
{
    private readonly NpgsqlDataSource? _dataSource;
    private readonly Func<DbContext>? _createContext;
    // The context's connection, never opened: each batch opens a clone of it.
    private NpgsqlConnection? _template;
    private int _disposed;

    private protected NpgsqlOutboxStore(NpgsqlDataSource dataSource) =>
        _dataSource = dataSource ?? ThrowHelper.ThrowArgumentNullException<NpgsqlDataSource>(nameof(dataSource));

    /// <summary>
    /// Connections are cloned from a context of the singleton factory, so one store serves concurrent batches.
    /// Factory-created contexts keep their provider configuration; business contexts are never enlisted.
    /// </summary>
    private protected NpgsqlOutboxStore(Func<DbContext> createContext) => _createContext = createContext;

    /// <summary>An open connection the caller disposes, which gives it back to its pool.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private protected async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (_dataSource is not null) return await _dataSource.OpenConnectionAsync(ct);
        // A clone keeps the context's data source and credentials, so a batch holds only a connection, not a whole context.
        // The template is taken once, before any context opens it, so its connection string still carries its password.
        var connection = (NpgsqlConnection)((ICloneable)(_template ??= await CreateTemplateAsync())).Clone();
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async ValueTask<NpgsqlConnection> CreateTemplateAsync()
    {
        await using var context = _createContext!();
        var original = context.Database.GetDbConnection() as NpgsqlConnection
            ?? ThrowHelper.ThrowNotSupportedException<NpgsqlConnection>("The outbox store requires a PostgreSQL DbContext.");
        // ponytail: a race builds two templates and keeps one; both are unopened, so the extra one needs no dispose.
        return (NpgsqlConnection)((ICloneable)original).Clone();
    }

    internal const string ReadSql = """
        SELECT id, type_id, retry_count, octet_length(content), content
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY occurred_on_utc, id LIMIT $1 FOR UPDATE SKIP LOCKED
        """;
    // Message buffers are pooled per store in both modes; the read batch gives its messages back here.
    private readonly ObjectPool<OutboxMessageBatch> _batches = NpgsqlCommandPool.Create(static () => new OutboxMessageBatch(capacity: 1, reusable: true));

    /// <summary>An open connection for one batch and the session that lends its commands and takes it back.</summary>
    private protected abstract ValueTask<(NpgsqlConnection Connection, IOutboxDispatchSession Session)> AcquireAsync(CancellationToken ct);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        var (connection, session) = await AcquireAsync(ct);
        NpgsqlTransaction? transaction = null;
        OutboxMessageBatch? messages = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var read = session.RentRead();
            try
            {
                var command = read.Bind(connection, transaction, batchSize);
                await command.EnsurePreparedAsync(ct);
                await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
                if (await reader.ReadAsync(ct))
                {
                    // Buffers are rented only once a row arrives, so an empty read rents none.
                    messages = _batches.Get();
                    messages.Lease(batchSize);
                    await ReadMessagesAsync(reader, messages, ct, onRow: true);
                }
            }
            finally { session.ReturnRead(read); }
        }
        catch
        {
            // The read may have stopped mid-statement, so the connection is not reused.
            try { await NpgsqlOutboxReadBatch.EndAsync(connection, transaction, session, reusable: false); }
            finally { if (messages is not null) _batches.Return(messages); }
            throw;
        }
        if (messages is not null) return new NpgsqlOutboxReadBatch(connection, transaction!, messages, session, _batches);
        // Nothing to publish: the connection goes straight back for the next read, and every empty read shares one batch.
        await NpgsqlOutboxReadBatch.EndAsync(connection, transaction, session, reusable: true);
        return EmptyOutboxReadBatch.Instance;
    }

    /// <summary>
    /// Reads id, type id, retry count, content length and content, in that order. <paramref name="onRow"/> says the reader is
    /// already on the first row.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask ReadMessagesAsync(NpgsqlDataReader reader, OutboxMessageBatch batch, CancellationToken ct, bool onRow = false)
    {
        for (var more = onRow || await reader.ReadAsync(ct); more; more = await reader.ReadAsync(ct))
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
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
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

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Unlike a forgotten completion, which only publishes again, a forgotten replay silently dead-letters the message again.
        await using (var durable = connection.CreateCommand())
        {
            durable.CommandText = "SET LOCAL synchronous_commit = on";
            await durable.ExecuteNonQueryAsync(ct);
        }
        await using var command = connection.CreateCommand();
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

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<DateTime?> GetOldestPendingAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // Same predicate as IX_outbox_messages_pending, whose first column is occurred_on_utc, so this is one index probe.
        command.CommandText = """
            SELECT min(occurred_on_utc) FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
            """;
        return await command.ExecuteScalarAsync(ct) is DateTime oldest ? oldest : null;
    }

    /// <summary>Disposes the retained message batches and whatever the mode retains. Ones rented by running batches are disposed when they come back.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        DisposeRetained();
        (_batches as IDisposable)?.Dispose();
        _template?.Dispose();
    }

    /// <summary>Disposes the commands or connections this mode keeps between batches.</summary>
    private protected abstract void DisposeRetained();

    private protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);
}

/// <summary>Where one batch's commands come from and where its connection goes when the batch ends.</summary>
internal interface IOutboxDispatchSession
{
    NpgsqlOutboxReadCommand RentRead();
    void ReturnRead(NpgsqlOutboxReadCommand read);
    NpgsqlOutboxSaveCommand RentSave();
    void ReturnSave(NpgsqlOutboxSaveCommand save);
    /// <summary>Takes the connection back after the transaction ended. <paramref name="reusable"/> is false after a failed read or save.</summary>
    ValueTask ReleaseAsync(NpgsqlConnection connection, bool reusable);
}
