using System.Runtime.CompilerServices;
using Npgsql;
using Princz.Outbox.Threading;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The first round trip of a transactional handler: the marker insert under a lock-wait limit, and a limit for how long the transaction may
/// then be idle. For one worker, which uses it for every message.
/// </summary>
/// <remarks>The second limit is for a handler that never returns: nobody else can end its transaction, which holds the marker and its row
/// locks, and PostgreSQL then does. Both hold for this transaction only.</remarks>
internal sealed class NpgsqlTransactionClaim : IDisposable
{
    private const string IdleSql = "SELECT set_config('idle_in_transaction_session_timeout', $1::int::text, true)";

    private readonly string _insertSql;
    private readonly int _consumerId, _lockWait;
    private readonly int? _idle;
    private readonly NpgsqlParameter<Guid> _messageId = new();
    private NpgsqlBatch? _batch;

    /// <param name="schema">The schema of the inbox table.</param>
    /// <param name="consumerId">The consumer half of the marker.</param>
    /// <param name="lockWaitMilliseconds">How long a marker in another open transaction is waited for.</param>
    /// <param name="idleMilliseconds">How long the transaction may wait for its next statement. Null for no limit of its own.</param>
    internal NpgsqlTransactionClaim(string schema, int consumerId, int lockWaitMilliseconds, int? idleMilliseconds)
    {
        _insertSql = OutboxSchemaName.In(NpgsqlInboxInsert.Sql, schema);
        (_consumerId, _lockWait, _idle) = (consumerId, lockWaitMilliseconds, idleMilliseconds);
    }

    /// <summary>False when the message is done already.</summary>
    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    internal async ValueTask<bool> TryClaimAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid messageId, CancellationToken ct)
    {
        _messageId.TypedValue = messageId;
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
        batch.BatchCommands.Add(new(_insertSql) { Parameters = { _messageId, new NpgsqlParameter<int> { TypedValue = _consumerId } } });
        batch.BatchCommands.Add(new(NpgsqlLockLimitedInsert<Guid>.RestoreSql));
        return batch;
    }

    public void Dispose() => _batch?.Dispose();
}
