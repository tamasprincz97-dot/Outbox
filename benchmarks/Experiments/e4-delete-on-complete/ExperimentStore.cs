using Princz.Outbox.Serialization;
using System.Data;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Storage;

namespace E4;

/// <summary>
/// Harness-only prototype of the row-lock store, used by BOTH arms so the only difference is the completion statement:
/// <c>update</c> sets processed_on_utc (the library's CompleteSql, copied verbatim), <c>delete</c> removes the row.
/// Read SQL, retry SQL, the one-round-trip "outcome; COMMIT" save and the count guard are copied from
/// Princz.Outbox/Outbox/Storage (NpgsqlOutboxStore.ReadSql, NpgsqlOutboxSaveCommand). The library's command and buffer
/// pooling is not reproduced: statements are auto-prepared per physical connection (MaxAutoPrepare) and payloads are
/// copied into byte[]; both arms pay the same.
/// </summary>
internal sealed class ExperimentStore(NpgsqlDataSource dataSource, bool deleteOnComplete) : IOutboxStore
{
    private const string ReadSql = """
        SELECT id, type_id, retry_count, content
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY id LIMIT $1 FOR UPDATE SKIP LOCKED
        """;

    private const string UpdateCompleteSql = """
        WITH updated AS (
            UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp()
            WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
            RETURNING id
        )
        SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM updated
        """;

    // The prototype: same guard, same predicate, but the row is gone instead of waiting for cleanup.
    private const string DeleteCompleteSql = """
        WITH deleted AS (
            DELETE FROM outbox.outbox_messages
            WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
            RETURNING id
        )
        SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM deleted
        """;

    private const string RetrySql = """
        WITH updated AS (
            UPDATE outbox.outbox_messages m
            SET retry_count = r.count + 1, error = r.error,
                next_retry_at = CASE WHEN r.count + 1 >= @max_retries THEN NULL ELSE clock_timestamp() + r.delay END,
                failed_permanently_on_utc = CASE WHEN r.count + 1 >= @max_retries THEN clock_timestamp() ELSE NULL END
            FROM unnest(@retry_ids::uuid[], @retry_counts::integer[], @retry_errors::text[], @retry_delays::interval[]) AS r(id, count, error, delay)
            WHERE m.id = r.id AND m.processed_on_utc IS NULL
            RETURNING m.id
        )
        SELECT 1 / CASE WHEN count(*) = cardinality(@retry_ids::uuid[]) THEN 1 ELSE 0 END FROM updated
        """;

    private readonly string _completeSql = deleteOnComplete ? DeleteCompleteSql : UpdateCompleteSql;

    // ReadSql predates the two claim lanes and claims fresh and due rows alike, so both lanes run it (SKIP LOCKED keeps them apart).
    public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
    {
        var connection = await dataSource.OpenConnectionAsync(ct);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var messages = new List<OutboxStoredMessage>(batchSize);
            await using (var command = new NpgsqlCommand(ReadSql, connection, transaction))
            {
                command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = batchSize });
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    messages.Add(new OutboxStoredMessage(reader.GetGuid(0), reader.GetInt32(1), reader.GetFieldValue<byte[]>(3), reader.GetInt32(2), OutboxContentFormat.Raw, OutboxContentEncoding.None));
            }
            return new Batch(_completeSql, connection, transaction, messages);
        }
        catch
        {
            if (transaction is not null) await transaction.DisposeAsync();
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask<DateTime?> GetOldestPendingAsync(CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT min(id) FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
            """);
        return await command.ExecuteScalarAsync(ct) is Guid oldest ? Princz.Outbox.Utils.OutboxMessageIds.GetTimestamp(oldest).UtcDateTime : null;
    }

    public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) =>
        throw new NotSupportedException("Not part of experiment E4.");

    public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) =>
        throw new NotSupportedException("Not part of experiment E4.");

    private sealed class Batch(string completeSql, NpgsqlConnection connection, NpgsqlTransaction transaction,
        List<OutboxStoredMessage> messages) : IOutboxReadBatch
    {
        private int _saved, _disposed;

        public IReadOnlyList<OutboxStoredMessage> Messages => messages;

        public async ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
            TimeSpan[] retryIntervals, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _saved, 1) != 0) throw new InvalidOperationException("Batch already saved.");
            bool complete = !confirmed.IsEmpty, retry = !failures.IsEmpty;
            var statements = new List<string>(3);
            await using var command = new NpgsqlCommand { Connection = connection, Transaction = transaction };
            if (complete)
            {
                statements.Add(completeSql);
                command.Parameters.Add(new NpgsqlParameter<Guid[]>("completed", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = confirmed.ToArray() });
            }
            if (retry)
            {
                statements.Add(RetrySql);
                var f = failures.Span;
                var ids = new Guid[f.Length];
                var counts = new int[f.Length];
                var errors = new string[f.Length];
                var delays = new TimeSpan[f.Length];
                for (var i = 0; i < f.Length; i++)
                {
                    ids[i] = f[i].Id;
                    counts[i] = f[i].RetryCount;
                    errors[i] = f[i].Error.Length > 2000 ? f[i].Error[..2000] : f[i].Error;
                    delays[i] = retryIntervals[Math.Min(f[i].RetryCount, retryIntervals.Length - 1)];
                }
                command.Parameters.Add(new NpgsqlParameter<Guid[]>("retry_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = ids });
                command.Parameters.Add(new NpgsqlParameter<int[]>("retry_counts", NpgsqlDbType.Array | NpgsqlDbType.Integer) { TypedValue = counts });
                command.Parameters.Add(new NpgsqlParameter<string[]>("retry_errors", NpgsqlDbType.Array | NpgsqlDbType.Text) { TypedValue = errors });
                command.Parameters.Add(new NpgsqlParameter<TimeSpan[]>("retry_delays", NpgsqlDbType.Array | NpgsqlDbType.Interval) { TypedValue = delays });
                command.Parameters.Add(new NpgsqlParameter<int>("max_retries", NpgsqlDbType.Integer) { TypedValue = retryIntervals.Length });
            }
            if (!complete && !retry) statements.Add("SELECT 1");
            statements.Add("COMMIT");
            command.CommandText = string.Join(";\n", statements);
            try
            {
                await command.ExecuteNonQueryAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DivisionByZero)
            {
                throw new InvalidOperationException("An outbox outcome did not update its row, so the batch was rolled back.", ex);
            }
            return new OutboxSavedOutcomes(confirmed.Length, failures.Length, messages.Count - confirmed.Length - failures.Length);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { await transaction.DisposeAsync(); } // rolls back unless the COMMIT above ended it
            finally { await connection.DisposeAsync(); }
        }
    }
}
