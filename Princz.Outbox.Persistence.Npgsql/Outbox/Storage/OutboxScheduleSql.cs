namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>The statements of the scheduled messages, whose table is the same in both layouts. Only the move knows the outbox tables.</summary>
internal sealed class OutboxScheduleSql(OutboxLayoutSql sql)
{
    internal const string TableName = "scheduled_messages";

    // Every column that goes into the outbox unchanged.
    private const string Carried = "type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content";

    internal string Table { get; } = sql.Prefix + TableName;

    /// <summary>$1 id, $2 due_at, $3 type_id, $4 content_format, $5 content_encoding, $6 correlation_id, $7 traceparent, $8 content, $9 metadata.</summary>
    internal string Insert => field ??= $"INSERT INTO {Table} (id, due_at, type_id, content_format, content_encoding, correlation_id, traceparent, content, metadata) " +
        "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)";

    /// <summary>$1 id. It waits for a move that has locked the row: skipping it would answer "too late" for a move that then rolls back.</summary>
    internal string Cancel => field ??= $"DELETE FROM {Table} WHERE id = $1";

    /// <summary>The seconds until the first message is due, 0 when it is, at most $1 interval. No row without a message.</summary>
    // greatest and least take the infinite times, which PostgreSQL 14 to 16 cannot subtract.
    // ponytail: while a long transaction keeps the vacuum off, this walks the index entries of the messages that have left.
    internal string NextDue => field ??= $"""
        SELECT extract(epoch FROM greatest(least(due_at, statement_timestamp() + $1), statement_timestamp()) - statement_timestamp())::float8
        FROM {Table} ORDER BY due_at, id LIMIT 1
        """;

    /// <summary>
    /// Takes the lock $1 until the transaction ends and counts the fresh messages of the outbox, at most $2; -1 when another
    /// process has the lock. The order makes the count use the index of the claims.
    /// </summary>
    internal string Enter => field ??= EnterSql("");

    /// <summary>Enter from the lower id bound $3, as <see cref="OutboxLayoutSql.FreshReadFrom"/>.</summary>
    internal string EnterFrom => field ??= EnterSql(" AND id >= (SELECT $3::uuid)");

    private string EnterSql(string bound) => $"""
        SELECT CASE WHEN pg_try_advisory_xact_lock($1) THEN (SELECT count(*)::int FROM (
            SELECT FROM {sql.Prefix}{sql.Tables[^1]} WHERE {OutboxSchema.FreshFilter}{bound} ORDER BY id LIMIT $2) pending) ELSE -1 END
        """;

    /// <summary>
    /// Moves at most $1 due messages into the outbox, the first due first. $2 holds at least $1 new ids in ascending order: a row
    /// id carries its time, and claims skip ids that are too old (<see cref="FreshClaimBound"/>). The message id stays in the
    /// metadata. The rows are deleted by ctid, which a locked row keeps, so the plan never joins the whole table.
    /// </summary>
    internal string Move => field ??= $"""
        WITH picked AS MATERIALIZED (
            SELECT ctid FROM {Table} WHERE due_at <= statement_timestamp()
            ORDER BY due_at, id LIMIT $1 FOR UPDATE SKIP LOCKED),
        moved AS (
            DELETE FROM {Table} WHERE ctid = ANY (ARRAY(SELECT ctid FROM picked))
            RETURNING id, due_at, {Carried})
        """ + (sql.Layout == OutboxStorageLayout.Split
        ? $"""
        ,
        records AS (
            INSERT INTO {sql.Prefix}{sql.Tables[0]} (id, {Carried})
            SELECT ($2::uuid[])[row_number() OVER (ORDER BY due_at, id)], {Carried} FROM moved
            RETURNING id)
        INSERT INTO {sql.Prefix}{sql.Tables[^1]} (id) SELECT id FROM records
        """
        : $"""

        INSERT INTO {sql.Prefix}{sql.Tables[0]} (id, {Carried})
        SELECT ($2::uuid[])[row_number() OVER (ORDER BY due_at, id)], {Carried} FROM moved
        """);
}
