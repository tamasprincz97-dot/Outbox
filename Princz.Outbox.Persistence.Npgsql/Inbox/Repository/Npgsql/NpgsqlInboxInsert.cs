using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The dedup-marker insert both repositories run: one pooled, prepared command with typed parameters, bound to the
/// caller's connection and transaction like the dispatch path's commands. processed_on_utc is the column default.
/// </summary>
internal sealed class NpgsqlInboxInsert : IPooledResettable
{
    private const string Sql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_id)
        VALUES ($1, $2)
        ON CONFLICT (message_id, consumer_id) DO NOTHING
        """;

    // Commands hold no connection while pooled, so one process-wide pool serves every data source.
    private static readonly ObjectPool<NpgsqlInboxInsert> Pool = NpgsqlCommandPool.Create(static () => new NpgsqlInboxInsert());
    internal static readonly ObjectPool<NpgsqlLockLimitedInsert<Guid>> LimitedPool =
        NpgsqlCommandPool.Create(static () => new NpgsqlLockLimitedInsert<Guid>(Sql, NpgsqlDbType.Uuid));

    private readonly NpgsqlCommand _command = new(Sql);
    private readonly NpgsqlParameter<Guid> _messageId = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
    private readonly NpgsqlParameter<int> _consumerId = new() { NpgsqlDbType = NpgsqlDbType.Integer };

    private NpgsqlInboxInsert()
    {
        _command.Parameters.Add(_messageId);
        _command.Parameters.Add(_consumerId);
    }

    /// <summary>True when the marker was inserted; false when it already exists, committed or inserted earlier in this
    /// transaction. Await it once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<bool> TryInsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid messageId, int consumerId, CancellationToken ct)
    {
        var insert = Pool.Get();
        try
        {
            insert._messageId.TypedValue = messageId;
            insert._consumerId.TypedValue = consumerId;
            var command = insert._command.Bind(connection, transaction);
            await command.EnsurePreparedAsync(ct);
            // ExecuteNonQuery wraps this reader in one more Task. The count is complete once the reader is disposed.
            var reader = await command.ExecuteReaderAsync(ct);
            await reader.DisposeAsync();
            return reader.RecordsAffected > 0;
        }
        // Runs only after the round trip finished, so no value is cleared while Npgsql still writes it.
        finally { Pool.Return(insert); }
    }

    internal static ValueTask<bool> TryInsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid messageId, int consumerId, int? lockWaitMilliseconds, CancellationToken ct) =>
        lockWaitMilliseconds is { } limit
            ? TryInsertLimitedAsync(connection, transaction, messageId, consumerId, limit, ct)
            : TryInsertAsync(connection, transaction, messageId, consumerId, ct);

    internal static int? ValidateLockWaitTimeout(TimeSpan? lockWaitTimeout)
    {
        if (lockWaitTimeout is not { } timeout) return null;
        if (timeout.TotalMilliseconds is < 1 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(lockWaitTimeout), "Use a lock-wait timeout between 1 ms and 2,147,483,647 ms.");
        return (int)Math.Ceiling(timeout.TotalMilliseconds);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> TryInsertLimitedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid messageId, int consumerId, int lockWaitMilliseconds, CancellationToken ct)
    {
        var insert = LimitedPool.Get();
        try
        {
            await using var reader = await insert.ExecuteAsync(connection, transaction, messageId, consumerId, lockWaitMilliseconds, ct);
            // The insert returns no rows, so the restore's result is the next one.
            while (await reader.NextResultAsync(ct)) { }
            insert.AnswerRead();
            // Counts the insert only: a SELECT affects no rows.
            return reader.RecordsAffected > 0;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw ClaimTimedOut(ex);
        }
        // Runs only after the round trip finished, so no value is cleared while Npgsql still writes it.
        finally { LimitedPool.Return(insert); }
    }

    internal static InboxClaimTimeoutException ClaimTimedOut(PostgresException exception) =>
        new("Timed out waiting to claim the inbox marker. Roll back the transaction and allow redelivery.", exception);

    public bool TryReset()
    {
        _command.Unbind();
        return true;
    }

    public void Dispose() => _command.Dispose();
}

/// <summary>
/// The dedup-marker insert for a group of deliveries: one statement instead of one per message. The rows go in id order, so
/// two transactions that claim overlapping groups wait for each other instead of deadlocking.
/// </summary>
internal sealed class NpgsqlInboxInsertMany : IPooledResettable
{
    private const string Sql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_id)
        SELECT id, $2 FROM unnest($1) AS claimed(id) ORDER BY id
        ON CONFLICT (message_id, consumer_id) DO NOTHING
        RETURNING message_id
        """;

    private static readonly ObjectPool<NpgsqlInboxInsertMany> Pool = NpgsqlCommandPool.Create(static () => new NpgsqlInboxInsertMany());
    internal static readonly ObjectPool<NpgsqlLockLimitedInsert<Guid[]>> LimitedPool =
        NpgsqlCommandPool.Create(static () => new NpgsqlLockLimitedInsert<Guid[]>(Sql, NpgsqlDbType.Array | NpgsqlDbType.Uuid));

    private readonly NpgsqlCommand _command = new(Sql);
    private readonly NpgsqlParameter<Guid[]> _messageIds = new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };
    private readonly NpgsqlParameter<int> _consumerId = new() { NpgsqlDbType = NpgsqlDbType.Integer };

    private NpgsqlInboxInsertMany()
    {
        _command.Parameters.Add(_messageIds);
        _command.Parameters.Add(_consumerId);
    }

    internal static ValueTask<IReadOnlySet<Guid>> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] messageIds, int consumerId, int? lockWaitMilliseconds, CancellationToken ct) =>
        lockWaitMilliseconds is { } limit
            ? InsertLimitedAsync(connection, transaction, messageIds, consumerId, limit, ct)
            : InsertAsync(connection, transaction, messageIds, consumerId, ct);

    /// <summary>The ids whose marker this call inserted. An id whose marker already exists, committed or inserted earlier in
    /// this transaction, is left out; one repeated in the group is returned once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<IReadOnlySet<Guid>> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] messageIds, int consumerId, CancellationToken ct)
    {
        var insert = Pool.Get();
        try
        {
            insert._messageIds.TypedValue = messageIds;
            insert._consumerId.TypedValue = consumerId;
            var command = insert._command.Bind(connection, transaction);
            await command.EnsurePreparedAsync(ct);
            var claimed = new HashSet<Guid>(messageIds.Length);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                claimed.Add(reader.GetGuid(0));
            return claimed;
        }
        finally
        {
            // The caller's array is not kept while the command waits in the pool.
            insert._messageIds.TypedValue = null;
            Pool.Return(insert);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<IReadOnlySet<Guid>> InsertLimitedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] messageIds, int consumerId, int lockWaitMilliseconds, CancellationToken ct)
    {
        var insert = LimitedPool.Get();
        try
        {
            var claimed = new HashSet<Guid>(messageIds.Length);
            await using var reader = await insert.ExecuteAsync(connection, transaction, messageIds, consumerId, lockWaitMilliseconds, ct);
            await reader.NextResultAsync(ct);
            while (await reader.ReadAsync(ct))
                claimed.Add(reader.GetGuid(0));
            // To the end, so that the restore's failure, or a connection lost in the last bytes, is thrown here.
            while (await reader.NextResultAsync(ct)) { }
            insert.AnswerRead();
            return claimed;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw NpgsqlInboxInsert.ClaimTimedOut(ex);
        }
        finally { LimitedPool.Return(insert); }
    }

    public bool TryReset()
    {
        _command.Unbind();
        return true;
    }

    public void Dispose() => _command.Dispose();
}
