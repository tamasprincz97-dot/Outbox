using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The pooled, prepared inbox commands of one schema. Commands hold no connection while pooled, so one instance for each schema
/// serves every data source of the process.
/// </summary>
internal sealed class NpgsqlInboxCommands
{
    private static readonly NpgsqlInboxCommands Standard = new(OutboxSchemaName.Default);
    private static readonly ConcurrentDictionary<string, NpgsqlInboxCommands> OtherSchemas = new(StringComparer.Ordinal);

    internal static NpgsqlInboxCommands For(string schema) => schema == OutboxSchemaName.Default ? Standard
        : OtherSchemas.GetOrAdd(OutboxSchemaName.Validate(schema), static name => new(name));

    private NpgsqlInboxCommands(string schema)
    {
        var one = OutboxSchemaName.In(NpgsqlInboxInsert.Sql, schema);
        var many = OutboxSchemaName.In(NpgsqlInboxInsertMany.Sql, schema);
        One = NpgsqlCommandPool.Create(() => new NpgsqlInboxInsert(one));
        LimitedOne = NpgsqlCommandPool.Create(() => new NpgsqlLockLimitedInsert<Guid>(one, NpgsqlDbType.Uuid));
        Many = NpgsqlCommandPool.Create(() => new NpgsqlInboxInsertMany(many));
        LimitedMany = NpgsqlCommandPool.Create(() => new NpgsqlLockLimitedInsert<Guid[]>(many, NpgsqlDbType.Array | NpgsqlDbType.Uuid));
    }

    internal ObjectPool<NpgsqlInboxInsert> One { get; }
    internal ObjectPool<NpgsqlLockLimitedInsert<Guid>> LimitedOne { get; }
    internal ObjectPool<NpgsqlInboxInsertMany> Many { get; }
    internal ObjectPool<NpgsqlLockLimitedInsert<Guid[]>> LimitedMany { get; }
}

/// <summary>
/// The dedup-marker insert both repositories run: one pooled, prepared command with typed parameters, bound to the
/// caller's connection and transaction like the dispatch path's commands. processed_on_utc is the column default.
/// </summary>
internal sealed class NpgsqlInboxInsert : IPooledResettable
{
    /// <summary>Written for the default schema.</summary>
    internal const string Sql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_id)
        VALUES ($1, $2)
        ON CONFLICT (message_id, consumer_id) DO NOTHING
        """;

    private readonly NpgsqlCommand _command;
    private readonly NpgsqlParameter<Guid> _messageId = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
    private readonly NpgsqlParameter<int> _consumerId = new() { NpgsqlDbType = NpgsqlDbType.Integer };

    internal NpgsqlInboxInsert(string sql)
    {
        _command = new(sql);
        _command.Parameters.Add(_messageId);
        _command.Parameters.Add(_consumerId);
    }

    /// <summary>True when the marker was inserted; false when it already exists, committed or inserted earlier in this
    /// transaction. Await it once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> TryInsertAsync(NpgsqlInboxCommands commands, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid messageId, int consumerId, CancellationToken ct)
    {
        var insert = commands.One.Get();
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
        finally { commands.One.Return(insert); }
    }

    internal static ValueTask<bool> TryInsertAsync(NpgsqlInboxCommands commands, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid messageId, int consumerId, int? lockWaitMilliseconds, CancellationToken ct) =>
        lockWaitMilliseconds is { } limit
            ? TryInsertLimitedAsync(commands, connection, transaction, messageId, consumerId, limit, ct)
            : TryInsertAsync(commands, connection, transaction, messageId, consumerId, ct);

    internal static int? ValidateLockWaitTimeout(TimeSpan? lockWaitTimeout)
    {
        if (lockWaitTimeout is not { } timeout) return null;
        if (timeout.TotalMilliseconds is < 1 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(lockWaitTimeout), "Use a lock-wait timeout between 1 ms and 2,147,483,647 ms.");
        return (int)Math.Ceiling(timeout.TotalMilliseconds);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> TryInsertLimitedAsync(NpgsqlInboxCommands commands, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid messageId, int consumerId, int lockWaitMilliseconds, CancellationToken ct)
    {
        var insert = commands.LimitedOne.Get();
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
        finally { commands.LimitedOne.Return(insert); }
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
    /// <summary>Written for the default schema.</summary>
    internal const string Sql = """
        INSERT INTO outbox.inbox_messages (message_id, consumer_id)
        SELECT id, $2 FROM unnest($1) AS claimed(id) ORDER BY id
        ON CONFLICT (message_id, consumer_id) DO NOTHING
        RETURNING message_id
        """;

    private readonly NpgsqlCommand _command;
    private readonly NpgsqlParameter<Guid[]> _messageIds = new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };
    private readonly NpgsqlParameter<int> _consumerId = new() { NpgsqlDbType = NpgsqlDbType.Integer };

    internal NpgsqlInboxInsertMany(string sql)
    {
        _command = new(sql);
        _command.Parameters.Add(_messageIds);
        _command.Parameters.Add(_consumerId);
    }

    internal static ValueTask<IReadOnlySet<Guid>> InsertAsync(NpgsqlInboxCommands commands, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] messageIds, int consumerId, int? lockWaitMilliseconds, CancellationToken ct) =>
        lockWaitMilliseconds is { } limit
            ? InsertLimitedAsync(commands, connection, transaction, messageIds, consumerId, limit, ct)
            : InsertAsync(commands, connection, transaction, messageIds, consumerId, ct);

    /// <summary>The ids whose marker this call inserted. An id whose marker already exists, committed or inserted earlier in
    /// this transaction, is left out; one repeated in the group is returned once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<IReadOnlySet<Guid>> InsertAsync(NpgsqlInboxCommands commands, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] messageIds, int consumerId, CancellationToken ct)
    {
        var insert = commands.Many.Get();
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
            commands.Many.Return(insert);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<IReadOnlySet<Guid>> InsertLimitedAsync(NpgsqlInboxCommands commands, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] messageIds, int consumerId, int lockWaitMilliseconds, CancellationToken ct)
    {
        var insert = commands.LimitedMany.Get();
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
        finally { commands.LimitedMany.Return(insert); }
    }

    public bool TryReset()
    {
        _command.Unbind();
        return true;
    }

    public void Dispose() => _command.Dispose();
}
