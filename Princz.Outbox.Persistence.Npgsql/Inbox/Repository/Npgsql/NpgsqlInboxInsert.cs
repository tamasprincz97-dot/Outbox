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

    private readonly NpgsqlCommand _command = new(Sql);
    private readonly NpgsqlParameter<Guid> _messageId = new() { NpgsqlDbType = NpgsqlDbType.Uuid };
    private readonly NpgsqlParameter<int> _consumerId = new() { NpgsqlDbType = NpgsqlDbType.Integer };

    private NpgsqlInboxInsert()
    {
        _command.Parameters.Add(_messageId);
        _command.Parameters.Add(_consumerId);
    }

    /// <summary>True when the marker was inserted; false when a committed marker already exists. Await it once.</summary>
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
            ? TryInsertWithLockWaitAsync(connection, transaction, messageId, consumerId, limit, ct)
            : TryInsertAsync(connection, transaction, messageId, consumerId, ct);

    internal static int? ValidateLockWaitTimeout(TimeSpan? lockWaitTimeout)
    {
        if (lockWaitTimeout is not { } timeout) return null;
        if (timeout.TotalMilliseconds is < 1 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(lockWaitTimeout), "Use a lock-wait timeout between 1 ms and 2,147,483,647 ms.");
        return (int)Math.Ceiling(timeout.TotalMilliseconds);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> TryInsertWithLockWaitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid messageId, int consumerId, int lockWaitMilliseconds, CancellationToken ct)
    {
        await using var read = new NpgsqlCommand("SELECT setting::integer FROM pg_settings WHERE name = 'lock_timeout'", connection, transaction);
        var previous = (int)(await read.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("PostgreSQL did not report lock_timeout."));
        var changed = previous == 0 || previous > lockWaitMilliseconds;
        if (changed) await SetLockWaitAsync(connection, transaction, lockWaitMilliseconds, ct);

        bool inserted;
        try
        {
            inserted = await TryInsertAsync(connection, transaction, messageId, consumerId, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new InboxClaimTimeoutException("Timed out waiting to claim the inbox marker. Roll back the transaction and allow redelivery.", ex);
        }

        // Keep the timeout local to claiming; handler SQL should use the caller's original setting.
        if (changed) await SetLockWaitAsync(connection, transaction, previous, ct);
        return inserted;
    }

    private static async Task SetLockWaitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int milliseconds, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('lock_timeout', $1::text, true)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = milliseconds, NpgsqlDbType = NpgsqlDbType.Integer });
        await command.ExecuteNonQueryAsync(ct);
    }

    public bool TryReset()
    {
        _command.Unbind();
        return true;
    }

    public void Dispose() => _command.Dispose();
}
