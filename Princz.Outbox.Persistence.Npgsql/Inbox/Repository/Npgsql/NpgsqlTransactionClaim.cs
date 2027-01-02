using System.Runtime.CompilerServices;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The first round trip of a transactional handler: the lock of the key, if the handler has one, and the marker insert under a lock-wait limit,
/// and a limit for how long the transaction may then be idle. For one worker, which uses it for every message.
/// </summary>
/// <remarks>The second limit is for a handler that never returns: nobody else can end its transaction, which holds the marker and its row
/// locks, and PostgreSQL then does. Both hold for this transaction only.</remarks>
internal sealed class NpgsqlTransactionClaim : IDisposable
{
    private const string IdleSql = "SELECT set_config('idle_in_transaction_session_timeout', $1::int::text, true)";

    // A finished message does not wait for its key. The function is strict, so a null key takes no lock. Its form with two integers cannot meet
    // the locks of the library on one bigint. The text is written for the default schema.
    private const string KeySql = """
        SELECT pg_advisory_xact_lock($1, $2)
        WHERE NOT EXISTS (SELECT FROM outbox.inbox_messages WHERE message_id = $3 AND consumer_id = $1)
        """;

    private readonly string _insertSql;
    private readonly string? _keySql;
    private readonly int _consumerId, _lockWait;
    private readonly int? _idle;
    private readonly NpgsqlParameter<Guid> _messageId = new();
    private readonly NpgsqlParameter<int?> _key = new();
    // A parameter belongs to one command.
    private readonly NpgsqlParameter<Guid> _messageIdOfKey = new();
    private NpgsqlBatch? _batch;

    /// <param name="schema">The schema of the inbox table.</param>
    /// <param name="consumerId">The consumer half of the marker.</param>
    /// <param name="lockWaitMilliseconds">How long a key or a marker in another open transaction is waited for.</param>
    /// <param name="idleMilliseconds">How long the transaction may wait for its next statement. Null for no limit of its own.</param>
    /// <param name="hasKey">Whether the messages of the handler have keys.</param>
    internal NpgsqlTransactionClaim(string schema, int consumerId, int lockWaitMilliseconds, int? idleMilliseconds, bool hasKey)
    {
        _insertSql = OutboxSchemaName.In(NpgsqlInboxInsert.Sql, schema);
        if (hasKey) _keySql = OutboxSchemaName.In(KeySql, schema);
        (_consumerId, _lockWait, _idle) = (consumerId, lockWaitMilliseconds, idleMilliseconds);
    }

    /// <summary>False when the message is done already.</summary>
    /// <param name="connection">The open connection.</param>
    /// <param name="transaction">Its transaction, at READ COMMITTED when there is a key: a stricter level would read what was there before the wait.</param>
    /// <param name="messageId">The message half of the marker.</param>
    /// <param name="key">No two transactions of this consumer have the same one at a time. Null for a message that waits for no other.</param>
    /// <param name="ct">Cancels the round trip.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<bool> TryClaimAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid messageId, int? key, CancellationToken ct)
    {
        _messageId.TypedValue = messageId;
        (_key.TypedValue, _messageIdOfKey.TypedValue) = (key, messageId);
        var batch = _batch ?? Create();
        // An error can leave the commands marked as being prepared (see NpgsqlLockLimitedInsert), so only a batch whose answer was read is kept.
        _batch = null;
        (batch.Connection, batch.Transaction) = (connection, transaction);
        try
        {
            int inserted;
            await using (var reader = await batch.ExecuteReaderAsync(ct))
            {
                while (await reader.NextResultAsync(ct)) { }
                // Counts the insert only: a SELECT affects no rows.
                inserted = reader.RecordsAffected;
            }
            (batch.Connection, batch.Transaction) = (null, null);
            _batch = batch;
            return inserted > 0;
        }
        finally
        {
            if (_batch is null)
            {
                foreach (var command in batch.BatchCommands) command.Parameters.Clear();
                batch.Dispose();
            }
        }
    }

    private NpgsqlBatch Create()
    {
        var batch = new NpgsqlBatch();
        if (_idle is { } idle) batch.BatchCommands.Add(new(IdleSql) { Parameters = { new NpgsqlParameter<int> { TypedValue = idle } } });
        batch.BatchCommands.Add(new(NpgsqlLockLimitedInsert<Guid>.LimitSql) { Parameters = { new NpgsqlParameter<int> { TypedValue = _lockWait } } });
        // First the key, then the marker. This never changes: two releases with different orders would deadlock over a message that is delivered twice.
        if (_keySql is not null) batch.BatchCommands.Add(new(_keySql) { Parameters = { new NpgsqlParameter<int> { TypedValue = _consumerId }, _key, _messageIdOfKey } });
        batch.BatchCommands.Add(new(_insertSql) { Parameters = { _messageId, new NpgsqlParameter<int> { TypedValue = _consumerId } } });
        batch.BatchCommands.Add(new(NpgsqlLockLimitedInsert<Guid>.RestoreSql));
        return batch;
    }

    public void Dispose() => _batch?.Dispose();
}
