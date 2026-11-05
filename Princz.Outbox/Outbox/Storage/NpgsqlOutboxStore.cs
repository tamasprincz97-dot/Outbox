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
    private int _disposed;

    public NpgsqlOutboxStore(NpgsqlDataSource dataSource) =>
        _dataSource = dataSource ?? ThrowHelper.ThrowArgumentNullException<NpgsqlDataSource>(nameof(dataSource));

    // Factory-created EF contexts retain their provider/data-source configuration. Each operation
    // closes what it opens; the dispatcher never holds this connection across broker waits.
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
            return new ConnectionLease(await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false), true, true);
        var connection = _scopedConnection!;
        var opened = connection.State != ConnectionState.Open;
        if (opened) await connection.OpenAsync(ct).ConfigureAwait(false);
        return new ConnectionLease(connection, false, opened);
    }
    internal const string ClaimSql = """
        WITH claimed AS (
            UPDATE outbox.outbox_messages SET locked_by = $1, leased_until = clock_timestamp() + $2
            WHERE id IN (
                SELECT id FROM outbox.outbox_messages
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                  AND (leased_until IS NULL OR leased_until < clock_timestamp())
                  AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
                ORDER BY occurred_on_utc, id LIMIT $3 FOR UPDATE SKIP LOCKED
            )
            RETURNING id, type_id, content, retry_count, occurred_on_utc
        )
        SELECT id, type_id, octet_length(content), content, retry_count
        FROM claimed ORDER BY occurred_on_utc, id
        """;
    internal const string CompleteSql = """
        UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp(), locked_by = NULL, leased_until = NULL
        WHERE id = ANY($1) AND locked_by = $2 AND processed_on_utc IS NULL
        """;
    internal const string RetrySql = """
        UPDATE outbox.outbox_messages m
        SET retry_count = r.count + 1, error = r.error,
            next_retry_at = CASE WHEN r.count + 1 >= $6 THEN NULL ELSE clock_timestamp() + r.delay END,
            failed_permanently_on_utc = CASE WHEN r.count + 1 >= $6 THEN clock_timestamp() ELSE NULL END,
            locked_by = NULL, leased_until = NULL
        FROM unnest($1::uuid[], $2::integer[], $3::text[], $4::interval[]) AS r(id, count, error, delay)
        WHERE m.id = r.id AND m.locked_by = $5 AND m.processed_on_utc IS NULL
        """;
    internal const string RenewSql = """
        UPDATE outbox.outbox_messages SET leased_until = clock_timestamp() + $2
        WHERE locked_by = $1 AND processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND leased_until > clock_timestamp()
        """;
    internal const string RenewByIdSql = """
        UPDATE outbox.outbox_messages SET leased_until = clock_timestamp() + $3
        WHERE id = ANY($1) AND locked_by = $2 AND processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND leased_until > clock_timestamp()
        """;
    private readonly NpgsqlCommandPool _renewById = new(() => Command(RenewByIdSql, GuidList(), Text(), Interval()));
    private readonly NpgsqlCommandPool _claim = new(() => Command(ClaimSql, Text(), Interval(), Integer()));
    private readonly NpgsqlCommandPool _complete = new(() => Command(CompleteSql, GuidList(), Text()));
    private readonly NpgsqlCommandPool _retry = new(() => Command(RetrySql, GuidList(), IntList(), StringList(), IntervalList(), Text(), Integer()));
    private readonly NpgsqlCommandPool _renew = new(() => Command(RenewSql, Text(), Interval()));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ValidateLease(claimToken, leaseDuration);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var command = _claim.Rent(connection.Connection);
        var batch = new OutboxMessageBatch(batchSize);
        try
        {
            ((NpgsqlParameter<string>)command.Parameters[0]).TypedValue = claimToken;
            ((NpgsqlParameter<TimeSpan>)command.Parameters[1]).TypedValue = leaseDuration;
            ((NpgsqlParameter<int>)command.Parameters[2]).TypedValue = batchSize;
            await command.PrepareAsync(ct).ConfigureAwait(false);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
            await ReadBatchAsync(reader, batch, ct).ConfigureAwait(false);
            return batch;
        }
        catch { batch.Dispose(); throw; }
        finally { _claim.Return(command); }
    }

    /// <summary>Reads id, type id, content length, content and retry count, in that order.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask ReadBatchAsync(NpgsqlDataReader reader, OutboxMessageBatch batch, CancellationToken ct)
    {
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var typeId = reader.GetInt32(1);
            var size = reader.GetInt32(2);
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                await using (var stream = reader.GetStream(3))
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
                var retryCount = reader.GetInt32(4);
                batch.Add(id, typeId, buffer, size, retryCount);
            }
            catch { ArrayPool<byte>.Shared.Return(buffer); throw; }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (messageIds.IsEmpty) return 0;
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var command = _complete.Rent(connection.Connection);
        try
        {
            var ids = ((NpgsqlParameter<List<Guid>>)command.Parameters[0]).TypedValue!;
            foreach (var id in messageIds.Span) ids.Add(id);
            ((NpgsqlParameter<string>)command.Parameters[1]).TypedValue = claimToken;
            await command.PrepareAsync(ct).ConfigureAwait(false);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _complete.Return(command); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string claimToken, TimeSpan[] retryIntervals, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (failures.IsEmpty) return 0;
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        ArgumentNullException.ThrowIfNull(retryIntervals);
        ArgumentOutOfRangeException.ThrowIfZero(retryIntervals.Length);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var command = _retry.Rent(connection.Connection);
        try
        {
            AddRetries(command, failures, retryIntervals);
            ((NpgsqlParameter<string>)command.Parameters[4]).TypedValue = claimToken;
            ((NpgsqlParameter<int>)command.Parameters[5]).TypedValue = retryIntervals.Length;
            await command.PrepareAsync(ct).ConfigureAwait(false);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _retry.Return(command); }
    }

    /// <summary>Fills a retry command's first four parameters: ids, counts, errors and delays.</summary>
    internal static void AddRetries(NpgsqlCommand command, ReadOnlyMemory<OutboxRetry> failures, TimeSpan[] retryIntervals)
    {
        var ids = ((NpgsqlParameter<List<Guid>>)command.Parameters[0]).TypedValue!;
        var counts = ((NpgsqlParameter<List<int>>)command.Parameters[1]).TypedValue!;
        var errors = ((NpgsqlParameter<List<string>>)command.Parameters[2]).TypedValue!;
        var delays = ((NpgsqlParameter<List<TimeSpan>>)command.Parameters[3]).TypedValue!;
        foreach (var failure in failures.Span)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(failure.RetryCount);
            ArgumentNullException.ThrowIfNull(failure.Error);
            ids.Add(failure.Id);
            counts.Add(failure.RetryCount);
            errors.Add(OutboxErrorText.ForStorage(failure.Error));
            delays.Add(retryIntervals[Math.Min(failure.RetryCount, retryIntervals.Length - 1)]);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> RenewAsync(string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateLease(claimToken, leaseDuration);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var command = _renew.Rent(connection.Connection);
        try
        {
            ((NpgsqlParameter<string>)command.Parameters[0]).TypedValue = claimToken;
            ((NpgsqlParameter<TimeSpan>)command.Parameters[1]).TypedValue = leaseDuration;
            await command.PrepareAsync(ct).ConfigureAwait(false);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _renew.Return(command); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> RenewAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateLease(claimToken, leaseDuration);
        if (messageIds.IsEmpty) return 0;
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var command = _renewById.Rent(connection.Connection);
        try
        {
            var ids = ((NpgsqlParameter<List<Guid>>)command.Parameters[0]).TypedValue!;
            foreach (var id in messageIds.Span) ids.Add(id);
            ((NpgsqlParameter<string>)command.Parameters[1]).TypedValue = claimToken;
            ((NpgsqlParameter<TimeSpan>)command.Parameters[2]).TypedValue = leaseDuration;
            await command.PrepareAsync(ct).ConfigureAwait(false);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally { _renewById.Return(command); }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    public async ValueTask<int> ReleaseAsync(ReadOnlyMemory<Guid> messageIds, string claimToken, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (messageIds.IsEmpty) return 0;
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Connection.CreateCommand();
        command.CommandText = """
            UPDATE outbox.outbox_messages SET locked_by = NULL, leased_until = NULL
            WHERE id = ANY($1) AND locked_by = $2 AND processed_on_utc IS NULL
            """;
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = messageIds.ToArray() });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = claimToken });
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    public async ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Connection.CreateCommand();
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
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    public async ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.Connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Unlike a forgotten completion, which only publishes again, a forgotten replay silently dead-letters the message again.
        await using (var durable = connection.Connection.CreateCommand())
        {
            durable.CommandText = "SET LOCAL synchronous_commit = on";
            await durable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using var command = connection.Connection.CreateCommand();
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

    private static void ValidateLease(string token, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (duration <= TimeSpan.Zero) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(duration));
    }

    internal static NpgsqlCommand Command(string sql, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql);
        command.Parameters.AddRange(parameters);
        return command;
    }
    private static NpgsqlParameter<string> Text() => new() { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = string.Empty };
    internal static NpgsqlParameter<int> Integer() => new() { NpgsqlDbType = NpgsqlDbType.Integer };
    private static NpgsqlParameter<TimeSpan> Interval() => new() { NpgsqlDbType = NpgsqlDbType.Interval };
    internal static NpgsqlParameter<List<Guid>> GuidList() => new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, TypedValue = new List<Guid>(128) };
    internal static NpgsqlParameter<List<int>> IntList() => new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, TypedValue = new List<int>(128) };
    internal static NpgsqlParameter<List<string>> StringList() => new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = new List<string>(128) };
    internal static NpgsqlParameter<List<TimeSpan>> IntervalList() => new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Interval, TypedValue = new List<TimeSpan>(128) };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _claim.Dispose(); _complete.Dispose(); _retry.Dispose(); _renew.Dispose(); _renewById.Dispose();
        _contextOwner?.Dispose();
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _claim.Dispose(); _complete.Dispose(); _retry.Dispose(); _renew.Dispose(); _renewById.Dispose();
        if (_contextOwner is IAsyncDisposable owner) await owner.DisposeAsync().ConfigureAwait(false);
        else _contextOwner?.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}

