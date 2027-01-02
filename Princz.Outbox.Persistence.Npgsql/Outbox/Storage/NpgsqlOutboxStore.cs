using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// What both PostgreSQL outbox stores share: the SQL, the administrative calls and the dispatch read. The two differ only in
/// where a batch's connection and commands come from: <see cref="NpgsqlPooledOutboxStore"/> rents a pooled connection per
/// batch, <see cref="NpgsqlLaneOutboxStore"/> keeps a few open ones. The caller owns the data source.
/// </summary>
#pragma warning disable CA1063, S3881 // A closed hierarchy (private protected constructors) without a finalizer: DisposeRetained is the extension point.
public abstract class NpgsqlOutboxStore : IOutboxStore, IOutboxEarlyClaimStore, IOutboxRetention, IDisposable, IAsyncDisposable
#pragma warning restore CA1063, S3881
{
    private readonly NpgsqlDataSource? _dataSource;
    private readonly Func<NpgsqlConnection>? _createTemplate;
    // A connection that is never opened: each batch opens a clone of it.
    private NpgsqlConnection? _template;
    private int _disposed;

    private protected NpgsqlOutboxStore(NpgsqlDataSource dataSource) =>
        _dataSource = dataSource ?? ThrowHelper.ThrowArgumentNullException<NpgsqlDataSource>(nameof(dataSource));

    /// <summary>
    /// For a caller without a data source, such as the EF Core package: <paramref name="createTemplate"/> returns an
    /// unopened connection, asked for once, and every batch opens a clone of it. One store so serves concurrent batches.
    /// </summary>
    private protected NpgsqlOutboxStore(Func<NpgsqlConnection> createTemplate) => _createTemplate = createTemplate;

    /// <summary>An open connection the caller disposes, which gives it back to its pool.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (_dataSource is not null) return await _dataSource.OpenConnectionAsync(ct);
        var connection = CreateUnopenedConnection();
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

    /// <summary>An unopened connection to the database the store reads: the startup check compares it with the writers'.</summary>
    internal NpgsqlConnection CreateUnopenedConnection()
    {
        if (_dataSource is not null) return _dataSource.CreateConnection();
        // A clone keeps the template's data source and credentials. The template is taken once and never opened, so its
        // connection string still carries its password.
        // ponytail: a race builds two templates and keeps one; both are unopened, so the extra one needs no dispose.
        // ! Without a data source, the store was built with a template factory.
        return (NpgsqlConnection)((ICloneable)(_template ??= _createTemplate!())).Clone();
    }

    // Locks and integrity. SingleTable: one claim per lane, each over its own partial index (IX_outbox_messages_fresh,
    // IX_outbox_messages_due), locking FOR NO KEY UPDATE, which is enough for the UPDATE outcomes (they never change the key).
    // DeleteMessage's DELETE upgrades the lock to FOR UPDATE, which conflicts only with FOR KEY SHARE; the outbox tables have
    // no foreign keys. Split: the claim locks only state rows, inside a MATERIALIZED CTE over the state lane indexes, and
    // reads the immutable records unlocked. There is no foreign key between the tables: the writers insert a record and its
    // state row in one statement or transaction. Record rows are deleted only after their state row in the same statement
    // (DeleteMessage, retention), so every multi-table statement goes state,
    // then records, and there is no new deadlock edge. The statements live in OutboxLayoutSql.

    // Message buffers are pooled per store in both modes; the read batch gives its messages back here.
    private readonly ObjectPool<OutboxMessageBatch> _batches = NpgsqlCommandPool.Create(static () => new OutboxMessageBatch(capacity: 1, reusable: true),
        maximumRetained: Environment.ProcessorCount * 2);

    /// <summary>Where a read batch, and the batch its chained save claims, give their messages back.</summary>
    internal ObjectPool<OutboxMessageBatch> Batches => _batches;

    /// <summary>
    /// How the read and a chained save's claim run their reader. SequentialAccess (the default) streams each payload into the
    /// batch's slab; Default buffers whole rows. Internal: an Outbox.Tuning arm, not an option.
    /// </summary>
    internal CommandBehavior ReadBehavior { get; init; } = CommandBehavior.SequentialAccess;

    /// <summary>Tests: how many payload bytes fit in one batch, instead of the largest array.</summary>
    internal int? MaxBatchPayload { get; init; }

    /// <summary>
    /// DeleteInline takes a content whose stored size (pg_column_size) is above this as stored out of line, and marks its row
    /// instead of deleting it. ponytail: PostgreSQL's default toast_tuple_target (2032 B per row) keeps an inline content below
    /// about 1,990 B, so nothing above this is inline; a smaller value that a long error text pushed out of line is deleted,
    /// which is correct but also removes its TOAST chunks. Read pg_column_toast_chunk_id (PostgreSQL 17) if that shows up.
    /// </summary>
    internal const int InlineLimit = 2000;

    /// <summary>
    /// Whether an empty read returns before its rollback has finished. A pooled store returns at once and gives the connection
    /// back when the rollback is done; a lane store waits, because the next read wants the same connection.
    /// </summary>
    private protected virtual bool EndsEmptyReadsInBackground => false;

#pragma warning disable S2292 // Configure writes these fields after construction, which an init-only auto-property does not allow.
    /// <summary>
    /// What a published message's save does (<see cref="OutboxCompletion"/>); retention follows it. Retries and dead letters
    /// are the same in every mode. Set once, when the store is built. Default MarkProcessed.
    /// </summary>
    public OutboxCompletion Completion { get => _completion; init => _completion = value; }

    /// <summary>
    /// The table layout this store reads, saves and purges; it must match the schema. Set once, when the store is built.
    /// Default <see cref="OutboxStorageLayout.SingleTable"/>.
    /// </summary>
    public OutboxStorageLayout Layout { get => _sql.Layout; init => _sql = OutboxLayoutSql.For(value, Schema); }

    /// <summary>
    /// The schema of every table this store reads, saves and purges, the inbox table included. Set once, when the store is built.
    /// Default <c>outbox</c>. The registrations set it from <c>AddOutboxSchema</c> or the EF Core model.
    /// </summary>
    /// <exception cref="ArgumentException">The name cannot be the schema of the library's tables (<c>AddOutboxSchema</c> has the rules).</exception>
    public string Schema { get => _sql.Schema; init => _sql = OutboxLayoutSql.For(Layout, value); }

    /// <summary>
    /// Partition maintenance for tables made partitioned by <see cref="OutboxPartitioning.EnableSql"/>; null (the default) for
    /// plain tables. When set, the save batch asks for custom plans (so the outcome statements prune partitions) and
    /// <see cref="PurgeAsync(DateTime, DateTime, DateTime, int, CancellationToken)"/> creates and drops partitions. Set once,
    /// when the store is built; it must match the schema, or PurgeAsync throws.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Its DetachTimeout is not positive or exceeds what Npgsql takes as a command timeout.</exception>
    public OutboxPartitioning? Partitioning
    {
        get => _partitioning;
        init => _partitioning = value is not null && OutboxPartitioning.DetachTimeoutProblem(value.DetachTimeout) is { } problem
            ? ThrowHelper.ThrowArgumentOutOfRangeException<OutboxPartitioning>(nameof(Partitioning), value, problem)
            : value;
    }

    /// <summary>The clock partition maintenance creates partitions by, and the fresh claim's lower id bound runs on. Default
    /// <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get => _timeProvider; init => _timeProvider = value; }

    /// <summary>How old a dead letter may be for <see cref="ReplayAsync"/> and <see cref="ReplayManyAsync"/>
    /// (<c>OutboxOptions.ReplayWindow</c>). Default: 30 days.</summary>
    public TimeSpan ReplayWindow { get => _replayWindow; init => _replayWindow = value; }

    /// <summary>Partition maintenance and a claim cut short by the size of its rows log here. Default: nothing is logged.</summary>
    public ILogger? Logger { get => _logger; init => _logger = value; }
#pragma warning restore S2292

    private OutboxCompletion _completion = OutboxCompletion.MarkProcessed;
    private OutboxLayoutSql _sql = OutboxLayoutSql.Single;
    private OutboxPartitioning? _partitioning;
    private TimeProvider _timeProvider = TimeProvider.System;
    private ILogger? _logger;
    private TimeSpan _replayWindow = new OutboxOptions().EffectiveReplayWindow;
    // Null in a store built by hand, which has no options.
    private int? _maxAttempts;

    /// <summary>Whether read batches give their messages strict content leases (<see cref="OutboxOptions.StrictContentLeases"/>).</summary>
    internal bool StrictContentLeases { get; private set; }

    /// <summary>The registrations' one place that sets what the initializers set, before the store is first used.</summary>
    internal NpgsqlOutboxStore Configure(OutboxCompletion completion, OutboxLayoutSql sql, OutboxPartitioning? partitioning,
        TimeProvider timeProvider, ILogger? logger, bool strictContentLeases, TimeSpan replayWindow, int maxAttempts)
    {
        _replayWindow = replayWindow;
        _maxAttempts = maxAttempts;
        StrictContentLeases = strictContentLeases;
        _completion = completion;
        _sql = sql;
        _partitioning = partitioning;
        _timeProvider = timeProvider;
        _logger = logger;
        return this;
    }

    // Whether the tables are partitioned, detected once (OutboxPartitioning.Mode).
    private int _mode;
    private int _defaultsLogged;
    private int _cutClaimLogged;

    /// <summary>The statements of this store's layout and schema.</summary>
    internal OutboxLayoutSql Sql => _sql;

    // Set by GetBacklogAsync, cleared by ReplayAsync, read by every fresh claim of every lane.
    private readonly FreshClaimBound _freshBound = new();

    /// <summary>The lower id bound of a fresh claim that starts now; null reads everything.</summary>
    internal Guid? FreshBound => _freshBound.At(TimeProvider.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>Tests: the bound ignores the statistics' share of pending rows, which autovacuum may change at any moment.</summary>
    internal bool IgnorePendingShare { get; init; }

    /// <summary>A save command in this store's layout and completion mode.</summary>
    private protected NpgsqlOutboxSaveCommand NewSave(bool keepConnection = false)
    {
        OutboxLayoutSql.Validate(Completion);
        return new(Sql, Completion, customPlans: Partitioning is not null, keepConnection: keepConnection);
    }

    /// <summary>An open connection for one batch and the session that lends its commands and takes it back.</summary>
    private protected abstract ValueTask<(NpgsqlConnection Connection, IOutboxDispatchSession Session)> AcquireAsync(CancellationToken ct);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        if (lane is not (OutboxReadLane.Fresh or OutboxReadLane.Due)) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(lane));
        var (connection, session) = await AcquireAsync(ct);
        NpgsqlTransaction? transaction = null;
        OutboxMessageBatch? messages = null;
        bool[]? external = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var read = session.RentRead();
            try
            {
                var command = read.Bind(connection, transaction, Sql, lane, batchSize, lane == OutboxReadLane.Fresh ? FreshBound : null);
                await command.EnsurePreparedAsync(ct);
                await using var reader = await command.ExecuteReaderAsync(ReadBehavior, ct);
                if (await reader.ReadAsync(ct))
                {
                    // Buffers are rented only once a row arrives, so an empty read rents none.
                    messages = _batches.Get();
                    messages.Lease(batchSize, StrictContentLeases, MaxBatchPayload);
                    if (Completion == OutboxCompletion.DeleteInline) external = ArrayPool<bool>.Shared.Rent(batchSize);
                    await ReadMessagesAsync(reader, messages, ct, onRow: true, external);
                }
            }
            finally { session.ReturnRead(read); }
        }
        catch (Exception ex)
        {
            var fits = RowsThatFit(ex, messages);
            // The read may have stopped mid-statement, so the connection is not reused.
            try { await NpgsqlOutboxReadBatch.EndAsync(connection, transaction, session, reusable: false); }
            finally
            {
                if (messages is not null) _batches.Return(messages);
                if (external is not null) ArrayPool<bool>.Shared.Return(external);
            }
            if (fits > 0)
            {
                LogCutClaim(batchSize, fits);
                var cut = await ReadBatchAsync(fits, lane, ct);
                if (cut is NpgsqlOutboxReadBatch batch) batch.CutShort = true;
                return cut;
            }
            throw;
        }
        if (messages is not null) return new NpgsqlOutboxReadBatch(connection, transaction, messages, external, session, this, lane);
        // Nothing to publish, so the caller need not wait for the rollback (as the inbox ends a duplicate), and every empty read
        // shares one batch.
#pragma warning disable CA2025 // The background task owns the connection and the transaction from here, and ends them itself.
        if (EndsEmptyReadsInBackground) _ = NpgsqlOutboxReadBatch.EndInBackgroundAsync(connection, transaction, session);
#pragma warning restore CA2025
        else await NpgsqlOutboxReadBatch.EndAsync(connection, transaction, session, reusable: true);
        return EmptyOutboxReadBatch.Instance;
    }

    /// <summary>
    /// How many rows to claim instead after a claim whose payloads did not fit in one array; 0 when it failed for another
    /// reason. Without it, every later claim would take the same rows and fail again. The failed claim's transaction ends
    /// first, so the rows left out are free for another dispatcher. Each claim is smaller than the one before, and one row
    /// always fits: PostgreSQL sends no row above 1 GB.
    /// </summary>
    private static int RowsThatFit(Exception ex, OutboxMessageBatch? messages) => ex is OutboxBatchFullException ? messages?.Count ?? 0 : 0;

    private void LogCutClaim(int asked, int fitted)
    {
        if (Interlocked.Exchange(ref _cutClaimLogged, 1) == 0) OutboxLogger.LogClaimCutShort(Log, asked, fitted);
    }

    // The planner prices an ordered walk over many rows above a scan and sort of the whole table, which would read all of it for
    // one row. Without sorting only the lane index gives the order. Back to the default before the second step.
    private const string NoSortSql = "SET LOCAL enable_sort = off", SortSql = "SET LOCAL enable_sort TO DEFAULT";

    /// <inheritdoc/>
    /// <remarks>Rare, so its commands are neither kept nor prepared.</remarks>
    public async ValueTask<OutboxEarlyClaim> ClaimEarlyAsync(int limit, string? mark, IReadOnlyCollection<string> exceptMarks,
        OutboxEarlyPosition? after, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentNullException.ThrowIfNull(exceptMarks);
        var except = exceptMarks.ToArray();
        var marked = new List<Guid>();
        OutboxEarlyPosition? reached = null;
        var (connection, session) = await AcquireAsync(ct);
        NpgsqlTransaction? transaction = null;
        OutboxMessageBatch? messages = null;
        bool[]? external = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using (var walk = new NpgsqlBatch(connection, transaction)
            {
                BatchCommands =
                {
                    new NpgsqlBatchCommand(NoSortSql),
                    new NpgsqlBatchCommand(Sql.EarlyWalk)
                    {
                        Parameters =
                        {
                            new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = limit },
                            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)after?.RetryAt ?? DBNull.Value },
                            new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = after?.Id ?? default },
                            Text(mark), Texts(except),
                        },
                    },
                    new NpgsqlBatchCommand(SortSql),
                },
            })
            await using (var reader = await walk.ExecuteReaderAsync(ct))
            {
                var rows = 0;
                var last = false;
                while (await reader.ReadAsync(ct))
                {
                    var row = new OutboxEarlyPosition(reader.GetDateTime(1), reader.GetGuid(0));
                    if (reader.GetBoolean(2)) marked.Add(row.Id);
                    last = reader.GetInt64(3) == OutboxLayoutSql.EarlyWalkRows;
                    reached = row;
                    rows++;
                }
                // Fewer rows than asked for, and not the last one it may look at: there is nothing behind them.
                if (rows < limit && !last) reached = null;
            }
            if (marked.Count > 0)
            {
                await using var command = new NpgsqlCommand(Sql.EarlyRead, connection, transaction)
                {
                    Parameters =
                    {
                        new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = limit },
                        new NpgsqlParameter<List<Guid>> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = marked },
                        Text(mark), Texts(except),
                    },
                };
                await using var reader = await command.ExecuteReaderAsync(ReadBehavior, ct);
                if (await reader.ReadAsync(ct))
                {
                    messages = _batches.Get();
                    messages.Lease(limit, StrictContentLeases, MaxBatchPayload);
                    if (Completion == OutboxCompletion.DeleteInline) external = ArrayPool<bool>.Shared.Rent(limit);
                    await ReadMessagesAsync(reader, messages, ct, onRow: true, external);
                }
            }
        }
        catch (Exception ex)
        {
            // As in ReadBatchAsync.
            var fits = RowsThatFit(ex, messages);
            try { await NpgsqlOutboxReadBatch.EndAsync(connection, transaction, session, reusable: false); }
            finally
            {
                if (messages is not null) _batches.Return(messages);
                if (external is not null) ArrayPool<bool>.Shared.Return(external);
            }
            if (fits > 0)
            {
                // Its caller walks on from the last row reached, so this batch need not say that it was cut short.
                LogCutClaim(limit, fits);
                return await ClaimEarlyAsync(fits, mark, exceptMarks, after, ct);
            }
            throw;
        }
        if (messages is not null)
            return new(new NpgsqlOutboxReadBatch(connection, transaction, messages, external, session, this, OutboxReadLane.Due), reached, Found: true);
        await NpgsqlOutboxReadBatch.EndAsync(connection, transaction, session, reusable: true);
        return new(EmptyOutboxReadBatch.Instance, reached, Found: marked.Count > 0);

        static NpgsqlParameter Text(string? value) => new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };
        static NpgsqlParameter Texts(string[] values) => new NpgsqlParameter<string[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = values };
    }

    /// <summary>
    /// Reads id, type id, retry count, content length, content, content format, content encoding, traceparent and correlation
    /// id, in that order, then, with <paramref name="external"/> (DeleteInline), the stored size. <paramref name="onRow"/> says
    /// the reader is already on the first row. Both content and traceparent are read into the same slab.
    /// </summary>
    /// <remarks><paramref name="external"/> is set per row read, at the row's index in <paramref name="batch"/>: whether its
    /// content is stored out of line (above <see cref="InlineLimit"/>).</remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask ReadMessagesAsync(NpgsqlDataReader reader, OutboxMessageBatch batch, CancellationToken ct, bool onRow = false,
        bool[]? external = null)
    {
        const int TraceParentColumn = 7, StoredSizeColumn = 9, MetadataColumn = 10;
        for (var more = onRow || await reader.ReadAsync(ct); more; more = await reader.ReadAsync(ct))
        {
            var id = reader.GetGuid(0);
            var typeId = reader.GetInt32(1);
            var retryCount = reader.GetInt32(2);
            var size = reader.GetInt32(3);
            // Straight into the batch's payload slab: no per-message buffer.
#pragma warning disable CA1849, VSTHRD103 // GetStream only opens the column; ReadExactlyAsync reads its bytes.
            await using (var stream = reader.GetStream(4))
#pragma warning restore CA1849, VSTHRD103
                await stream.ReadExactlyAsync(batch.ReservePayload(checked(size + TraceParentUtf8.Version00Length))[..size], ct);
            var format = (OutboxContentFormat)reader.GetInt16(5);
            var encoding = (OutboxContentEncoding)reader.GetInt16(6);
            var traceParentLength = 0;
            if (!await reader.IsDBNullAsync(TraceParentColumn, ct))
            {
#pragma warning disable CA1849, VSTHRD103 // GetStream only opens the column; ReadExactlyAsync reads its bytes.
                await using var traceParent = reader.GetStream(TraceParentColumn);
#pragma warning restore CA1849, VSTHRD103
                traceParentLength = checked((int)traceParent.Length);
                await traceParent.ReadExactlyAsync(batch.ReserveAfter(size, traceParentLength), ct);
            }
            Guid? correlationId = await reader.IsDBNullAsync(8, ct) ? null : reader.GetGuid(8);
            if (external is not null) external[batch.Count] = reader.GetInt32(StoredSizeColumn) > InlineLimit;
            var metadataLength = 0;
            if (!await reader.IsDBNullAsync(MetadataColumn, ct))
            {
#pragma warning disable CA1849, VSTHRD103 // GetStream only opens the column; ReadExactlyAsync reads its bytes.
                await using var metadata = reader.GetStream(MetadataColumn);
#pragma warning restore CA1849, VSTHRD103
                metadataLength = checked((int)metadata.Length);
                await metadata.ReadExactlyAsync(batch.ReserveAfter(size + traceParentLength, metadataLength), ct);
            }
            batch.Add(id, typeId, size, retryCount, format, encoding, traceParentLength, correlationId, metadataLength);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = Sql.DeadLetters;
        command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = limit });
        // Presized: grown by doubling, the 40-byte value rows would allocate more than the 8-byte references they replace.
        // ponytail: capped at 256, so a large limit over few rows does not reserve its whole size.
        var items = new List<OutboxDeadLetter>(Math.Min(limit, 256));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            const int RetryCountColumn = 2, ErrorColumn = 3, FailedOnColumn = 4;
#pragma warning disable CA1849, VSTHRD103 // The row is buffered (no sequential access), so IsDBNull never waits.
            items.Add(new OutboxDeadLetter(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(RetryCountColumn),
                reader.IsDBNull(ErrorColumn) ? null : reader.GetString(ErrorColumn), reader.GetDateTime(FailedOnColumn)));
#pragma warning restore CA1849, VSTHRD103
        }

        return items;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await WaitForDiskAsync(connection, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = Sql.Replay;
        command.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { NpgsqlDbType = NpgsqlDbType.Interval, TypedValue = ReplayWindow });
        var replayed = await command.ExecuteNonQueryAsync(ct);
        if (replayed == 0)
        {
            command.CommandText = Sql.IsDeadLetter;
            command.Parameters.RemoveAt(1);
            if (await command.ExecuteScalarAsync(ct) is true) throw new OutboxReplayTooOldException(id, ReplayWindow);
        }
        await transaction.CommitAsync(ct);
        // The replayed row's id may be below the fresh claim's bound.
        if (replayed > 0) _freshBound.Clear(TimeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        return replayed;
    }

    // Unlike a forgotten completion, which only publishes again, a forgotten replay silently dead-letters the message again.
    private static async ValueTask WaitForDiskAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var durable = connection.CreateCommand();
        durable.CommandText = "SET LOCAL synchronous_commit = on";
        await durable.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async ValueTask<OutboxDeadLetterCount> CountDeadLettersAsync(OutboxDeadLetterFilter filter, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(filter);
        await using var connection = await OpenAsync(ct);
        await using var command = FilterCommand(connection, Sql.CountDeadLetters, filter);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        // One attempt is spent, but a due row is sent before its count is looked at, so there is always one left.
        return new OutboxDeadLetterCount(reader.GetInt64(0), reader.GetInt64(1), _maxAttempts is { } attempts ? Math.Max(1, attempts - 1) : null,
            reader.GetBoolean(2));
    }

    /// <inheritdoc/>
    public async ValueTask<int> ReplayManyAsync(OutboxDeadLetterFilter filter, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.FailedBefore > TimeProvider.GetUtcNow().UtcDateTime)
        {
            ThrowHelper.ThrowArgumentOutOfRangeException(nameof(filter), filter.FailedBefore,
                "FailedBefore must be a UTC time that is not in the future: a message that fails again before it would be sent again without end.");
        }
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await WaitForDiskAsync(connection, ct);
        await using var command = FilterCommand(connection, Sql.ReplayMany, filter);
        var replayed = await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return replayed;
    }

    private NpgsqlCommand FilterCommand(NpgsqlConnection connection, string sql, OutboxDeadLetterFilter filter) => new(sql, connection)
    {
        Parameters =
        {
            new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = filter.FailedBefore },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)filter.FailedFrom ?? DBNull.Value },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)filter.TypeId ?? DBNull.Value },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)filter.ErrorContains ?? DBNull.Value },
            new NpgsqlParameter<TimeSpan> { NpgsqlDbType = NpgsqlDbType.Interval, TypedValue = ReplayWindow },
        },
    };

    /// <inheritdoc/>
    public async ValueTask<int> CountPausedAsync(int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await OpenAsync(ct);
        // Only for SET LOCAL.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var batch = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand(NoSortSql),
                new NpgsqlBatchCommand(Sql.CountPaused)
                {
                    Parameters = { new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = limit } },
                },
            },
        };
        // ! count(*) always gives a row.
        return (int)(await batch.ExecuteScalarAsync(ct))!;
    }

    /// <summary>
    /// The oldest dispatchable message and the dead-letter count, in one query over the lane and dead-letter indexes. The
    /// oldest fresh row it sees also sets the fresh claim's lower id bound (<see cref="FreshClaimBound"/>), while the
    /// statistics' share of pending rows allows one.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        // Taken before the query is sent, so the bound's lag counts from no later than the query's snapshot.
        var started = TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // The fresh lane's oldest row and the retry due longest; retries still waiting do not count.
        command.CommandText = Sql.OldestPending;
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        DateTime? fresh = await reader.IsDBNullAsync(0, ct) ? null : reader.GetDateTime(0);
        DateTime? due = await reader.IsDBNullAsync(1, ct) ? null : reader.GetDateTime(1);
        float? pendingShare = IgnorePendingShare || await reader.IsDBNullAsync(3, ct) ? null : reader.GetFloat(3);
        _freshBound.Observed(started, fresh is { } time ? (time - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMillisecond : null, pendingShare);
        return new OutboxBacklog(fresh is null || due < fresh ? due : fresh, reader.GetInt64(2));
    }

    /// <inheritdoc/>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore,
        int batchSize, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        OutboxLayoutSql.Validate(Completion);
        await using var connection = await OpenAsync(ct);
        var sql = Sql;
        // Plain tables: the row purge has no upper id bound.
        var bound = AllOnes;
        int created = 0, dropped = 0;
        if (await ModeAsync(connection, ct) == OutboxPartitioning.Mode.Partitioned)
        {
            var maintained = await OutboxPartitioning.MaintainAsync(connection, sql, Maintenance(), TimeProvider.GetUtcNow().UtcDateTime,
                processedBefore, failedBefore, Log, ct);
            (created, dropped, bound) = (maintained.Created, maintained.Dropped, maintained.PurgeBound);
        }
        var processed = await PurgeAsync(connection, sql.PurgeProcessed, processedBefore, batchSize, bound,
            new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = Guid.Empty }, ct);
        var failed = await PurgeAsync(connection, sql.PurgeFailed, failedBefore, batchSize, bound,
            new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = Guid.Empty }, ct);
        // Kind Utc: with Npgsql.DisableDateTimeInfinityConversions set, Npgsql rejects an Unspecified DateTime.MinValue.
        var inbox = await PurgeAsync(connection, sql.InboxPurge, inboxBefore, batchSize, null,
            new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = new DateTime(0, DateTimeKind.Utc) }, ct);
        return new OutboxPurged(processed, failed, inbox, created, dropped);
    }

    private static readonly Guid AllOnes = Guid.AllBitsSet;

    private ILogger Log => Logger ?? NullLogger.Instance;

    // A partitioned schema with no Partitioning configured keeps working (producers would otherwise run out of partitions),
    // with the defaults and a warning.
    private OutboxPartitioning Maintenance()
    {
        if (Partitioning is { } configured) return configured;
        if (Interlocked.Exchange(ref _defaultsLogged, 1) == 0)
            OutboxLogger.LogPartitioningDefaultsUsed(Log, OutboxPartitioning.Default.Interval, OutboxPartitioning.Default.Ahead);
        return OutboxPartitioning.Default;
    }

    /// <summary>Detects once whether the tables are partitioned, and fails on a schema that does not match the configuration.</summary>
    internal async ValueTask<OutboxPartitioning.Mode> ModeAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var mode = (OutboxPartitioning.Mode)Volatile.Read(ref _mode);
        if (mode != OutboxPartitioning.Mode.Unknown) return mode;
        var found = await OutboxPartitioning.DetectAsync(connection, Sql, ct);
        if (found.Half)
            ThrowHelper.ThrowInvalidOperationException($"Only some of the outbox tables ({string.Join(", ", Sql.Tables)}) are partitioned.");
        if (!found.Partitioned && Partitioning is not null)
        {
            ThrowHelper.ThrowInvalidOperationException(
                "The store is configured for partitioned tables but the outbox tables are not partitioned; run OutboxPartitioning.EnableSql on a new database.");
        }

        mode = found.Partitioned ? OutboxPartitioning.Mode.Partitioned : OutboxPartitioning.Mode.Plain;
        Volatile.Write(ref _mode, (int)mode);
        return mode;
    }

    /// <summary>
    /// The startup check (<see cref="OutboxSchemaCheck"/>): throws on a missing table, a half-partitioned Split schema, a DEFAULT partition,
    /// a Split schema without its fresh index or with EF's linking foreign key, or partitioning configured on plain tables; logs Critical when partitioned tables are maintained by nobody, or when the
    /// newest partition is less than one Interval ahead. With <paramref name="schedules"/> the table of the scheduled messages must exist
    /// too. False when the database could not be reached, so nothing was checked.
    /// </summary>
    internal async Task<bool> CheckSchemaAsync(bool maintainedOrDeclared, ILogger logger, CancellationToken ct, bool logUnreachable = true, bool schedules = false)
    {
        NpgsqlConnection connection;
        OutboxPartitioning.Detection found;
        try
        {
            connection = await OpenAsync(ct);
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException)
        {
            if (logUnreachable) OutboxLogger.LogSchemaCheckSkipped(logger, e);
            return false;
        }
        await using (connection)
        {
            await CheckTablesAsync(connection, ct);
            if (schedules) await CheckScheduleTableAsync(connection, ct);
            found = await OutboxPartitioning.DetectAsync(connection, Sql, ct);
            if (found.Half)
                ThrowHelper.ThrowInvalidOperationException($"Only some of the outbox tables ({string.Join(", ", Sql.Tables)}) are partitioned.");
            if (found.HasDefault)
                ThrowHelper.ThrowInvalidOperationException("An outbox table has a DEFAULT partition, which partition maintenance does not support; drop it.");
            if (Layout == OutboxStorageLayout.Split) await CheckSplitSchemaAsync(connection, Sql, ct);
            if (!found.Partitioned)
            {
                if (Partitioning is not null)
                {
                    ThrowHelper.ThrowInvalidOperationException(
                        "AddOutboxPartitioning is configured but the outbox tables are not partitioned; run OutboxPartitioning.EnableSql on a new database.");
                }

                return true;
            }
            var newest = await OutboxPartitioning.NewestBoundAsync(connection, Sql, ct);
            if (!maintainedOrDeclared) OutboxLogger.LogPartitionsNotMaintained(logger, newest);
            var interval = (Partitioning ?? OutboxPartitioning.Default).Interval;
            var headroom = (newest ?? DateTime.MinValue) - TimeProvider.GetUtcNow().UtcDateTime;
            if (newest is null || headroom < interval) OutboxLogger.LogPartitionHeadroomCritical(logger, newest is null ? TimeSpan.Zero : headroom, interval, newest);
            return true;
        }
    }

    /// <summary>
    /// Fails the start when a table of the layout or its metadata column is missing, instead of failing every read later, and names what creates it. The
    /// other layout's tables on the same database usually mean that the layout was not configured, so the error says so.
    /// </summary>
    private async ValueTask CheckTablesAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var split = Layout == OutboxStorageLayout.Split;
        var otherLayout = split ? OutboxStorageLayout.SingleTable : OutboxStorageLayout.Split;
        await using var command = new NpgsqlCommand(Sql.In("""
            SELECT (SELECT string_agg('outbox.' || t, ', ' ORDER BY n) FROM unnest($1::text[]) WITH ORDINALITY AS own(t, n)
                    WHERE to_regclass('outbox.' || t) IS NULL),
                   (SELECT bool_and(to_regclass('outbox.' || t) IS NOT NULL) FROM unnest($2::text[]) AS other(t)),
                   EXISTS (SELECT 1 FROM pg_catalog.pg_attribute WHERE attrelid = to_regclass('outbox.' || ($1::text[])[1])
                       AND attname = 'metadata' AND NOT attisdropped)
            """), connection)
        {
            Parameters =
            {
                new NpgsqlParameter<string[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = Sql.Tables },
                new NpgsqlParameter<string[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = OutboxLayoutSql.For(otherLayout).Tables },
            },
        };
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        if (await reader.IsDBNullAsync(0, ct))
        {
            if (reader.GetBoolean(2)) return;
            ThrowHelper.ThrowInvalidOperationException(
                $"The table {Sql.Prefix}{Sql.Tables[0]} has no metadata column, which this version reads. Update the schema before the host starts: " +
                $"{Script} or the EF " +
                $"Core migrations. An application with its own DbContext runs {nameof(OutboxSchema)}.{nameof(OutboxSchema.MetadataColumnSql)} in a migration of its own.");
        }
        ThrowHelper.ThrowInvalidOperationException(
            $"The outbox is configured for the {Layout} layout, but its database has tables missing: {reader.GetString(0)}. " +
            (reader.GetBoolean(1)
                ? $"It has the tables of the {otherLayout} layout: if that is the one you use, register it with AddOutboxStorageLayout(OutboxStorageLayout.{otherLayout}). Otherwise create"
                : "Create") +
            $" the schema before the host starts: {Script} or the EF Core migrations.");
    }

    /// <summary>Only a host that moves scheduled messages needs the table, so an update of the library alone stops no other.</summary>
    private async ValueTask CheckScheduleTableAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT to_regclass('{Sql.Schedule.Table}') IS NULL", connection);
        if (await command.ExecuteScalarAsync(ct) is not true) return;
        ThrowHelper.ThrowInvalidOperationException(
            $"{nameof(NpgsqlOutboxServiceCollectionExtensions.AddOutboxScheduleService)} needs the table {Sql.Schedule.Table}, which is missing. Create it before "
            + $"the host starts: {Script} or the EF Core migrations. An application with its own DbContext runs "
            + $"{nameof(OutboxSchema)}.{nameof(OutboxSchema.ScheduledMessagesSql)} in a migration of its own.");
    }

    // What creates the tables, for the messages of the start check.
    private string Script => Schema == OutboxSchemaName.Default
        ? $"run {(Layout == OutboxStorageLayout.Split ? "outbox-split.sql" : "outbox.sql")} (in the folder sql of the package Princz.Outbox.Persistence.Npgsql)"
        : $"run the script that {nameof(OutboxSchema)}.{nameof(OutboxSchema.CreateSql)} returns for the schema {Schema}";

    /// <summary>
    /// Split needs <see cref="OutboxSchema.PostCreateSql"/>: without it the fresh claim walks the state primary key through all
    /// history (no fresh index), and EF's linking foreign key stays. Both fail startup instead of degrading silently.
    /// The key is matched by its two tables as well: constraint names are unique per table only.
    /// </summary>
    private static async ValueTask CheckSplitSchemaAsync(NpgsqlConnection connection, OutboxLayoutSql sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql.In("""
            SELECT to_regclass('outbox."IX_outbox_message_state_fresh"') IS NULL,
                   EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'FK_outbox_message_state_outbox_message_records_id'
                       AND contype = 'f' AND conrelid = to_regclass('outbox.outbox_message_state')
                       AND confrelid = to_regclass('outbox.outbox_message_records'))
            """), connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        bool missingIndex = reader.GetBoolean(0), foreignKey = reader.GetBoolean(1);
        if (missingIndex || foreignKey)
        {
            ThrowHelper.ThrowInvalidOperationException(
                $"The Split outbox schema is incomplete ({(missingIndex ? "IX_outbox_message_state_fresh is missing" : "")}{(missingIndex && foreignKey ? ", " : "")}" +
                $"{(foreignKey ? "FK_outbox_message_state_outbox_message_records_id is present" : "")}). Run OutboxSchema.PostCreateSql(OutboxStorageLayout.Split" +
                $"{(sql.Schema == OutboxSchemaName.Default ? "" : $", schema: \"{sql.Schema}\"")}) " +
                "after EnsureCreated or your own migrations; the shipped migrations run it.");
        }
    }

    /// <summary>
    /// Repeats one LIMIT-bounded DELETE until a batch comes back short, so a large backlog goes in small, lock-friendly chunks.
    /// Every purge is a keyset walk: a batch returns the keys it deleted, and the largest is the next batch's
    /// <paramref name="position"/>, the last parameter. The position ends with the pass, so the next pass finds the rows that
    /// were locked, or that committed behind it. <paramref name="bound"/> is the exclusive upper id bound ($3) of the outbox
    /// purges; the inbox purge has none.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> PurgeAsync<TKey>(NpgsqlConnection connection, string sql, DateTime cutoff, int batchSize, Guid? bound,
        NpgsqlParameter<TKey> position, CancellationToken ct) where TKey : struct, IComparable<TKey>
    {
        await using var command = new NpgsqlCommand(sql, connection)
        {
            Parameters =
            {
                new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = cutoff },
                new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = batchSize },
            },
        };
        if (bound is { } upper)
            command.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = upper });
        command.Parameters.Add(position);
        // One DELETE re-executed per batch: prepare once per call.
        await command.PrepareAsync(ct);
        int total = 0, deleted;
        do
        {
            deleted = 0;
            var last = position.TypedValue;
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    deleted++;
                    // RETURNING has no order. Guid.CompareTo compares the fields unsigned, matching PostgreSQL's UUID byte order.
#pragma warning disable CA1849, VSTHRD103 // The row is buffered (no sequential access), so GetFieldValue never waits.
                    var key = reader.GetFieldValue<TKey>(0);
#pragma warning restore CA1849, VSTHRD103
                    if (key.CompareTo(last) > 0) last = key;
                }
            }

            position.TypedValue = last;
            total += deleted;
        }
        while (deleted == batchSize && !ct.IsCancellationRequested);
        return total;
    }

    /// <summary>Disposes the retained message batches and whatever the mode retains. Ones rented by running batches are disposed when they come back.</summary>
#pragma warning disable CA1063 // See the class: there is no Dispose(bool) to call.
    public void Dispose()
#pragma warning restore CA1063
    {
        GC.SuppressFinalize(this);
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
        GC.SuppressFinalize(this);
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
