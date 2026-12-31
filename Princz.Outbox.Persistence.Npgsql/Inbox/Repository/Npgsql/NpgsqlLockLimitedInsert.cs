using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// A marker insert under a lock-wait limit, as one pooled batch and so one round trip: tighten lock_timeout, insert, put the
/// transaction's own value back. The limit covers the claim only, and the handler's SQL runs with the caller's setting.
/// </summary>
/// <remarks>
/// The previous value waits in a transaction-local custom setting on the server, so nothing has to come back to the client
/// before the insert. If the insert fails, the restore does not run: the failed transaction, or the savepoint rolled back to,
/// takes both settings with it. lock_timeout is read when a wait begins, so the limit holds for the next statement of the batch.
/// <para>The batch is never prepared. Preparing parses the insert in a round trip before the limit is set, and parsing takes the
/// table's lock: on a connection without the statement, a claim would wait for a CREATE INDEX or a migration without a limit.
/// Without explicit preparation, Npgsql itself notices when the batch moves to another connection, so it needs no reset
/// (NpgsqlPreparation), also when the application turned automatic preparation on.</para>
/// </remarks>
internal sealed class NpgsqlLockLimitedInsert<TKey> : IPooledResettable
{
    // Each step takes the result of the one before it, which fixes their order. The setting shows its unit ("3s", "2min"), and
    // interval reads every unit lock_timeout can show. Zero means no limit, so any limit is tighter.
    internal const string LimitSql = """
        SELECT set_config('lock_timeout',
            CASE WHEN previous::interval = interval '0' OR previous::interval > $1 * interval '1 millisecond' THEN $1::text ELSE previous END,
            true)
        FROM (SELECT set_config('outbox.claim_previous_lock_timeout', current_setting('lock_timeout'), true) AS previous) AS saved
        """;

    internal const string RestoreSql =
        "SELECT set_config('lock_timeout', current_setting('outbox.claim_previous_lock_timeout'), true)";

    private readonly NpgsqlParameter<int> _limit = new() { NpgsqlDbType = NpgsqlDbType.Integer };
    private readonly NpgsqlParameter<TKey> _key;
    private readonly NpgsqlParameter<int> _consumerId = new() { NpgsqlDbType = NpgsqlDbType.Integer };
    private readonly NpgsqlBatch _batch;
    // A send or read that fails during automatic preparation can leave the commands marked as being prepared (Npgsql 10.0.3:
    // a failed NextResult clears the mark, a failed Read does not), and nothing public clears it: the batch would then fail on
    // healthy connections. So only a batch whose whole answer was read is kept.
    private bool _answerRead;

    /// <summary>Builds the batch around an insert whose $1 is the key, of the given type, and $2 the consumer id.</summary>
    internal NpgsqlLockLimitedInsert(string insertSql, NpgsqlDbType keyType)
    {
        _key = new() { NpgsqlDbType = keyType };
        _batch = new()
        {
            BatchCommands =
            {
                new(LimitSql) { Parameters = { _limit } },
                new(insertSql) { Parameters = { _key, _consumerId } },
                new(RestoreSql),
            },
        };
    }

    /// <summary>Sends the batch. The reader stands on the limit's result; the insert's comes next. Read to the last result, so
    /// that a failed insert or restore is thrown, call <see cref="AnswerRead"/>, and dispose the reader before this object goes
    /// back to its pool.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<NpgsqlDataReader> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        TKey key, int consumerId, int lockWaitMilliseconds, CancellationToken ct)
    {
        _limit.TypedValue = lockWaitMilliseconds;
        _key.TypedValue = key;
        _consumerId.TypedValue = consumerId;
        _answerRead = false;
        return await _batch.Bind(connection, transaction).ExecuteReaderAsync(ct);
    }

    /// <summary>The last result was read: the pool may keep this batch. A caller that does not call it only loses pooling.</summary>
    internal void AnswerRead() => _answerRead = true;

    public bool TryReset()
    {
        _batch.Unbind();
        // A group's array belongs to the caller.
        _key.TypedValue = default;
        return _answerRead;
    }

    public void Dispose() => _batch.Dispose();
}
