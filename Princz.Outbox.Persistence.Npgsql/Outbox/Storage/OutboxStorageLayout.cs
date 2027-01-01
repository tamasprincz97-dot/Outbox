using System.Collections.Concurrent;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>Physical table layout of the PostgreSQL outbox. Must match the schema (outbox.sql or outbox-split.sql).</summary>
public enum OutboxStorageLayout
{
    /// <summary>outbox.outbox_messages: state and payload in one row. Default.</summary>
    SingleTable = 0,
    /// <summary>outbox.outbox_message_records (written once: id, type_id, content_format, content_encoding, correlation_id,
    /// traceparent, metadata, content) +
    /// outbox.outbox_message_state (what dispatch updates).</summary>
    Split = 1,
}

/// <summary>What the dispatcher does with a published message. Registration: <c>AddOutboxCompletion</c>.</summary>
public enum OutboxCompletion
{
    /// <summary>Set processed_on_utc; rows stay until retention (<c>OutboxOptions.ProcessedRetentionDuration</c>), so published
    /// messages keep a history. Both layouts. Default since 0.1.1: at 4-8 KB payloads its save is faster than DeleteMessage's
    /// (1.765 vs 2.635 ms per batch of 100 at 8 KB, docs/performance/experiments-2026-11-12-pr10.md, A1), and it keeps the
    /// history.</summary>
    MarkProcessed = 0,
    /// <summary>Delete the whole message (both tables under Split). No processed history. Faster for small payloads (about
    /// 1.7x at 512 B) and less WAL below 64 KiB. Choose it with <c>AddOutboxCompletion(OutboxCompletion.DeleteMessage)</c>.</summary>
    DeleteMessage = 1,
    /// <summary>
    /// Delete published rows with a PostgreSQL stored payload size of at most 2,000 bytes. Mark larger rows as processed and
    /// keep them until retention. This approximates inline storage under the default TOAST settings and applies to both layouts.
    /// </summary>
    DeleteInline = 2,
}

/// <summary>
/// Every statement whose text depends on the layout. Contract every instance keeps:
/// <list type="bullet">
/// <item>FreshRead/FreshReadFrom/DueRead: $1 = limit; FreshReadFrom also $2 = lower id bound uuid, inclusive (see
/// <see cref="FreshClaimBound"/>); columns (id uuid, type_id int, retry_count int, octet_length int, content bytea,
/// content_format smallint, content_encoding smallint, UTF-8 traceparent bytea NULL, correlation_id uuid NULL, pg_column_size int:
/// the content's stored size, which DeleteInline reads, UTF-8 metadata bytea NULL), all but traceparent, correlation_id and
/// metadata never NULL; only state rows
/// are locked, FOR NO KEY UPDATE SKIP LOCKED.</item>
/// <item>Complete/DeleteMessage/Retry: one statement each, positional, so the save sends each as a batch command:
/// Complete/DeleteMessage $1 ids uuid[]; Retry $1 ids uuid[], $2 counts integer[], $3 errors text[], $4 delays interval[]
/// (a NULL delay dead-letters the row); one row out; 1/CASE count guard -> SQLSTATE 22012 on mismatch.</item>
/// <item>Insert (one batch command per message, one text for every row): $1 id uuid, $2 type_id int, $3 content_format
/// smallint, $4 content_encoding smallint, $5 correlation_id uuid NULL, $6 traceparent text NULL, $7 content bytea, $8 metadata
/// text NULL. InsertUnnest: @ids @types @encodings @traceparents @correlations @contents @metadata, and the scalar @format.</item>
/// <item>Ordering: ids are time-ordered (ULID or UUIDv7, checked by every writer), so the fresh lane claims ORDER BY id and
/// the due lane ORDER BY next_retry_at, id. No time column is stored: the enqueue time is <see cref="MessageTimeSql"/>.</item>
/// <item>PurgeProcessed/PurgeFailed: $1 cutoff timestamptz, $2 limit int, $3 exclusive upper id bound uuid (all
/// ones when the tables are not partitioned; see <see cref="OutboxPartitioning"/>), $4 resume-after id uuid (the zero uuid
/// first). They walk the primary key by id range (below <see cref="OutboxSchema.IdUpperBoundSql"/> of the cutoff: a message
/// is processed or dead-lettered after its id time) in id order, and return one row (the id) per message deleted; the caller
/// passes the largest as the next $4, so a purge run walks the rows it keeps once, not once per batch.</item>
/// <item>InboxPurge (both layouts): $1 cutoff timestamptz (exclusive), $2 limit int, $3 resume-from time timestamptz
/// (inclusive, because times are not unique; the earliest time first). It walks processed_on_utc in order and returns one row
/// (the time) per marker deleted; the caller passes the largest as the next $3, so a batch does not walk the index entries
/// that earlier batches of the pass deleted. An unchanged largest time does not end the pass; a short batch does.</item>
/// <item>Retry and the Split DeleteMessage carry a redundant <c>id = ANY(...)</c> qual, so a custom plan prunes partitions.</item>
/// <item>No foreign keys: every statement that removes a message deletes both tables explicitly, state, then records. A record
/// row is deleted only by a statement that first deleted or holds its state row.</item>
/// </list>
/// </summary>
internal sealed class OutboxLayoutSql
{
    internal required OutboxStorageLayout Layout { get; init; }
    /// <summary>The schema of every table in the statements. This instance is so the one value for layout and schema.</summary>
    internal string Schema { get; private init; } = OutboxSchemaName.Default;
    /// <summary>The statements of the scheduled messages.</summary>
    internal OutboxScheduleSql Schedule => field ??= new(this);
    /// <summary>What stands before a table name.</summary>
    internal string Prefix => field ??= Schema + ".";
    /// <summary>A text written for the default schema, in this instance's (<see cref="OutboxSchemaName.In"/>).</summary>
    internal string In(string sql) => OutboxSchemaName.In(sql, Schema);
    internal required string FreshRead { get; init; }
    /// <summary>
    /// FreshRead that starts at the lower id bound $2, after the dead index entries that completed rows leave. The bound sits
    /// in a sub-select so that the planner does not see its value: a small row estimate for a high bound would move the claim
    /// from the fresh index to the primary key. Statistics taken while most rows were pending move it there anyway, so the
    /// store sends this text only while they say otherwise (<see cref="FreshClaimBound.MaxPendingShare"/>).
    /// </summary>
    internal string FreshReadFrom => field ??= Once(FreshRead, "next_retry_at IS NULL", "next_retry_at IS NULL AND id >= (SELECT $2::uuid)");
    internal required string DueRead { get; init; }
    /// <summary>
    /// The first step of an early claim: up to $1 waiting rows whose retry time is in the future and that carry the mark
    /// (<see cref="MarkSql"/>, $4 and $5), behind the place $2 timestamptz NULL and $3 uuid. Columns: id, next_retry_at, whether the row
    /// carries the mark, its number. It stops after <see cref="EarlyWalkRows"/> rows and then returns the last one, whatever its
    /// text, so the caller knows where to go on. One comparison bounds the start: with a second condition on the time the index
    /// scan could start at the first waiting row each time and skip the rest by a filter. Locks nothing.
    /// </summary>
    internal string EarlyWalk => field ??= $"""
        SELECT id, next_retry_at, marked, n FROM (
            SELECT id, next_retry_at, coalesce({MarkSql("$4", "$5")}, false) AS marked, row_number() OVER (ORDER BY next_retry_at, id) AS n
            FROM (
                SELECT id, next_retry_at, error FROM {Prefix}{Tables[^1]}
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL
                  AND (next_retry_at, id) > (greatest($2, statement_timestamp()),
                      CASE WHEN $2 > statement_timestamp() THEN $3 ELSE 'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid END)
                ORDER BY next_retry_at, id LIMIT {EarlyWalkRows}) waiting) numbered
        WHERE marked OR n = {EarlyWalkRows}
        ORDER BY next_retry_at, id LIMIT $1
        """;
    /// <summary>
    /// The second step: DueRead for the rows $2 uuid[] of the first, with their time still in the future and their mark ($3, $4)
    /// checked again, because another process can have released one in between.
    /// </summary>
    internal string EarlyRead => field ??= Once(DueRead, "next_retry_at <= statement_timestamp()",
        $"next_retry_at > statement_timestamp() AND id = ANY($2::uuid[]) AND {MarkSql("$3", "$4")}");
    /// <summary>How many of the first <see cref="EarlyWalkRows"/> waiting rows carry a mark, at most $1.</summary>
    internal string CountPaused => field ??= $"""
        SELECT count(*)::int FROM (
            SELECT FROM (
                SELECT error FROM {Prefix}{Tables[^1]}
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL
                ORDER BY next_retry_at, id LIMIT {EarlyWalkRows}) waiting
            WHERE starts_with(error, '{IOutboxEarlyClaimStore.MarkPrefix}') LIMIT $1) marked
        """;
    /// <summary>The most waiting rows that one early claim looks at.</summary>
    internal const int EarlyWalkRows = 100_000;
    // A mark is one text, or, when that is NULL, every text that starts as marks do but for the given ones.
    private static string MarkSql(string mark, string except) =>
        $"({mark}::text IS NOT NULL AND error = {mark}::text OR {mark}::text IS NULL AND starts_with(error, '{IOutboxEarlyClaimStore.MarkPrefix}') AND error <> ALL({except}::text[]))";
    internal required string Complete { get; init; }
    internal required string DeleteMessage { get; init; }
    internal required string Retry { get; init; }
    internal required string DeadLetters { get; init; }
    internal required string Replay { get; init; }
    /// <summary>Whether $1 is a dead letter, whatever its age.</summary>
    internal required string IsDeadLetter { get; init; }
    /// <summary>The dead letters of a filter that may be replayed, those too old for it, and whether any retry is due. Parameters:
    /// <see cref="FilterSql"/>.</summary>
    internal required string CountDeadLetters { get; init; }
    /// <summary>One run of a replay of many. Parameters: <see cref="FilterSql"/>.</summary>
    internal required string ReplayMany { get; init; }
    internal required string OldestPending { get; init; }
    internal required string Insert { get; init; }
    internal required string InsertUnnest { get; init; }
    /// <summary>InsertUnnest with positional parameters ($1 ids, $2 types, $3 encodings, $4 format, $5 traceparents,
    /// $6 correlations, $7 contents, $8 metadata), so a pooled command that moves to another connection is not re-parsed. One statement
    /// only: positional parameters cannot span two.</summary>
    internal required string InsertUnnestPositional { get; init; }
    /// <summary>InsertUnnest with a format per row (<c>@formats smallint[]</c>, unnested last) in place of the scalar
    /// <c>@format</c>: for a commit whose rows were written by serializers of different formats.</summary>
    internal string InsertUnnestFormats => field ??= PerRowFormat(InsertUnnest, "@format::smallint", "@contents::bytea[]", "@formats::smallint[]");
    /// <summary>InsertUnnestPositional with a format per row: <c>$4</c> becomes a <c>smallint[]</c>, unnested last.</summary>
    internal string InsertUnnestFormatsPositional => field ??= PerRowFormat(InsertUnnestPositional, "$4::smallint", "$7::bytea[]", "$4::smallint[]");

    /// <summary>
    /// InsertUnnestPositional that does nothing for an id that is stored, for the one-line call; its row count says which. Under
    /// Split the state row follows the record that was inserted.
    /// </summary>
    internal string InsertIfAbsent => field ??= Layout == OutboxStorageLayout.Split
        ? Once(Once(InsertUnnestPositional, "correlation_id, content))", "correlation_id, content)\n    ON CONFLICT (id) DO NOTHING RETURNING id)"),
            "SELECT * FROM unnest($1::uuid[])", "SELECT id FROM r")
        : InsertUnnestPositional + "\nON CONFLICT (id) DO NOTHING";

    /// <summary>What the one-line call compares with a message whose id is stored. $1 = id; type_id int, content_format smallint,
    /// content_encoding smallint, content bytea, metadata text NULL.</summary>
    internal string StoredMessage => field ??= $"SELECT type_id, content_format, content_encoding, content, metadata FROM {Prefix}{Tables[0]} WHERE id = $1";

    private static string PerRowFormat(string sql, string scalar, string lastArray, string formats) =>
        Once(Once(Once(sql, scalar + ",", "u.format,"), lastArray + ")", $"{lastArray}, {formats})"),
            "correlation_id, content)", "correlation_id, content, format)");

    private static string Once(string text, string old, string replacement)
    {
        var at = text.IndexOf(old, StringComparison.Ordinal);
        if (at < 0 || text.IndexOf(old, at + 1, StringComparison.Ordinal) >= 0)
            ThrowHelper.ThrowInvalidOperationException($"The SQL must contain '{old}' exactly once.");
        return string.Concat(text.AsSpan(0, at), replacement, text.AsSpan(at + old.Length));
    }
    /// <summary>Executed in order inside the unit's transaction.</summary>
    internal required CopyTarget[] Copy { get; init; }
    internal required string PurgeProcessed { get; init; }
    internal required string PurgeFailed { get; init; }
    /// <summary>Outbox-owned tables in insert order (tests, harness, TRUNCATE).</summary>
    internal required string[] Tables { get; init; }

    // Each purge statement locks the rows it picks and skips locked ones, so cleanup on several instances takes different
    // rows instead of queuing on the same oldest ones. MATERIALIZED runs the pick once: inlined, the LIMIT could be evaluated
    // again and delete rows it never locked.
    private const string InboxPurgeSql =
        "WITH picked AS MATERIALIZED (SELECT ctid FROM outbox.inbox_messages " +
        "WHERE processed_on_utc < $1 AND processed_on_utc >= $3 " +
        "ORDER BY processed_on_utc LIMIT $2 FOR UPDATE SKIP LOCKED) " +
        "DELETE FROM outbox.inbox_messages i USING picked WHERE i.ctid = picked.ctid RETURNING i.processed_on_utc";
    internal string InboxPurge => field ??= In(InboxPurgeSql);

    // One claim per lane, each over its own partial index (IX_outbox_messages_fresh, IX_outbox_messages_due). NO KEY UPDATE
    // is enough for the UPDATE outcomes, which never change the key. With DeleteMessage the save's DELETE upgrades the
    // lock to FOR UPDATE, which conflicts only with FOR KEY SHARE (foreign keys; the outbox tables have none). statement_timestamp(), unlike clock_timestamp(), is stable within the statement, so the planner can bound the
    // due scan instead of filtering every waiting row. Dividing by zero in the save statements raises an error inside the
    // transaction, so the COMMIT later in the same batch never runs.
    /// <summary>The dead-letter gauge counts at most this many rows, so its query stays bounded; the gauge saturates here.</summary>
    internal const int DeadLetterCountCap = 10001;

    // The fourth column of OldestPending: the highest share of NULL processed_on_utc that the statistics of any outbox table
    // or partition with at least 1,000 rows hold, NULL before the first ANALYZE. It gates FreshReadFrom
    // (FreshClaimBound.MaxPendingShare). Smaller ones are skipped: a claim on their primary key filters few rows, and a
    // purged partition that keeps only a dead letter would otherwise hold the gate shut until it expires. A partitioned parent
    // is skipped too: autovacuum never analyzes it, so a share from a manual ANALYZE would stay, and each partition plans
    // from its own statistics. pg_stats hides a table the role may not read (a role with rights on the parent only), so such
    // a table counts as all pending (the second part). inbox_messages is always processed, so its share of 0 never matters.
    // Two parts instead of one join: a join to the pg_stats view ran the view once per table.
    private const string PendingShareSql = """
        greatest(
                (SELECT max(s.null_frac) FROM pg_catalog.pg_stats s
                   JOIN pg_catalog.pg_class c ON c.relname = s.tablename AND c.relnamespace = 'outbox'::regnamespace
                  WHERE s.schemaname = 'outbox' AND s.attname = 'processed_on_utc' AND NOT s.inherited AND c.reltuples >= 1000),
                (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attname = 'processed_on_utc'
                  WHERE c.relnamespace = 'outbox'::regnamespace AND c.relkind = 'r' AND c.reltuples >= 1000 AND c.relname <> 'inbox_messages'
                    AND NOT has_column_privilege(c.oid, a.attnum, 'SELECT') LIMIT 1))
        """;

    internal static readonly OutboxLayoutSql Single = new()
    {
        Layout = OutboxStorageLayout.SingleTable,
        FreshRead = """
            SELECT id, type_id, retry_count, octet_length(content), content, content_format, content_encoding, convert_to(traceparent, 'UTF8'), correlation_id, pg_column_size(content), convert_to(metadata, 'UTF8')
            FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
            ORDER BY id LIMIT $1 FOR NO KEY UPDATE SKIP LOCKED
            """,
        DueRead = """
            SELECT id, type_id, retry_count, octet_length(content), content, content_format, content_encoding, convert_to(traceparent, 'UTF8'), correlation_id, pg_column_size(content), convert_to(metadata, 'UTF8')
            FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
              AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
            ORDER BY next_retry_at, id LIMIT $1 FOR NO KEY UPDATE SKIP LOCKED
            """,
        Complete = """
            WITH updated AS (
                UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp()
                WHERE id = ANY($1::uuid[]) AND processed_on_utc IS NULL
                RETURNING id
            )
            SELECT 1 / CASE WHEN count(*) = cardinality($1::uuid[]) THEN 1 ELSE 0 END FROM updated
            """,
        // OutboxCompletion.DeleteMessage: same guard, but the row is gone instead of waiting for cleanup.
        DeleteMessage = """
            WITH deleted AS (
                DELETE FROM outbox.outbox_messages
                WHERE id = ANY($1::uuid[]) AND processed_on_utc IS NULL
                RETURNING id
            )
            SELECT 1 / CASE WHEN count(*) = cardinality($1::uuid[]) THEN 1 ELSE 0 END FROM deleted
            """,
        Retry = """
            WITH updated AS (
                UPDATE outbox.outbox_messages m
                SET retry_count = r.count + 1, error = r.error,
                    next_retry_at = clock_timestamp() + r.delay,
                    failed_permanently_on_utc = CASE WHEN r.delay IS NULL THEN clock_timestamp() END
                FROM unnest($1::uuid[], $2::integer[], $3::text[], $4::interval[]) AS r(id, count, error, delay)
                WHERE m.id = r.id AND m.id = ANY($1::uuid[]) AND m.processed_on_utc IS NULL
                RETURNING m.id
            )
            SELECT 1 / CASE WHEN count(*) = cardinality($1::uuid[]) THEN 1 ELSE 0 END FROM updated
            """,
        DeadLetters = """
            SELECT id, type_id, retry_count, error, failed_permanently_on_utc
            FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL
            ORDER BY failed_permanently_on_utc, id LIMIT $1
            """,
        IsDeadLetter = "SELECT EXISTS (SELECT FROM outbox.outbox_messages WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL)",
        Replay = $"""
            UPDATE outbox.outbox_messages SET retry_count = 0, error = NULL, next_retry_at = NULL,
                failed_permanently_on_utc = NULL
            WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL
                AND id >= {OutboxSchema.IdUpperBoundSql("(statement_timestamp() - $2)")}
            """,
        CountDeadLetters = CountDeadLettersSql("outbox.outbox_messages", "m.type_id"),
        ReplayMany = ReplayManySql("outbox.outbox_messages", "m.type_id"),
        // Two index probes, one column each (the store takes the earlier; the fresh one also sets the fresh claim's bound).
        // Fresh: the first entry of IX_outbox_messages_fresh. Due: the first entry of IX_outbox_messages_due, the retry due
        // longest, in claim order. Retries still waiting are not dispatchable, so they do not count.
        // Ids are time-ordered, so the time of the lowest fresh id is the oldest fresh row.
        // ponytail: the due column is the retry due longest, not the oldest due id; min() over the due range would scan the
        // whole due backlog on every refresh. The third column is the dead-letter count (the outbox.dead_letters gauge), an
        // index-only count over IX_outbox_messages_dead_letters, capped at DeadLetterCountCap rows so each refresh stays bounded.
        // The fourth is PendingShareSql.
        OldestPending = $"""
            SELECT
                (SELECT {MessageTimeSql("id")} FROM outbox.outbox_messages
                 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
                 ORDER BY id LIMIT 1),
                (SELECT {MessageTimeSql("id")} FROM outbox.outbox_messages
                 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                   AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
                 ORDER BY next_retry_at, id LIMIT 1),
                (SELECT count(*) FROM (SELECT 1 FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL LIMIT {DeadLetterCountCap}) d),
                {PendingShareSql}
            """,
        Insert = "INSERT INTO outbox.outbox_messages " +
            "(id, type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $8, $7)",
        InsertUnnest = """
            INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content)
            SELECT u.id, u.type_id, @format::smallint, u.encoding, u.correlation_id, u.traceparent, u.metadata, u.content
            FROM unnest(@ids::uuid[], @types::integer[], @encodings::smallint[], @traceparents::text[], @metadata::text[], @correlations::uuid[],
                @contents::bytea[]) AS u(id, type_id, encoding, traceparent, metadata, correlation_id, content)
            """,
        InsertUnnestPositional = """
            INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content)
            SELECT u.id, u.type_id, $4::smallint, u.encoding, u.correlation_id, u.traceparent, u.metadata, u.content
            FROM unnest($1::uuid[], $2::integer[], $3::smallint[], $5::text[], $8::text[], $6::uuid[],
                $7::bytea[]) AS u(id, type_id, encoding, traceparent, metadata, correlation_id, content)
            """,
        Copy =
        [
            new("COPY outbox.outbox_messages (id, type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content) " +
                "FROM STDIN (FORMAT BINARY)", CopyColumns.Record),
        ],
        PurgeProcessed = Purge("outbox.outbox_messages", "processed_on_utc"),
        PurgeFailed = Purge("outbox.outbox_messages", "failed_permanently_on_utc"),
        Tables = ["outbox_messages"],
    };

    // The claims read the record through CROSS JOIN LATERAL (... LIMIT 1): the LIMIT keeps the planner from pulling the
    // subquery up into a join, so it is always a parameterized nested loop on the records PK (with run-time pruning when the
    // tables are partitioned), never a hash or merge join over every records row at large batch sizes.
    // Split by mutability. Records (id, type_id, content) is written once and never updated; state holds
    // what dispatch changes and carries the lane indexes. There is no foreign key between them: the writers insert both rows
    // in one statement or transaction, so every state row has its record and the claim's join never drops one. Claims lock
    // only state rows (inside a MATERIALIZED CTE, so the LIMIT and the lock run once over the lane index) and read records
    // unlocked. Writes go records first. Deletes go state, then records, explicitly.
    internal static readonly OutboxLayoutSql Split = new()
    {
        Layout = OutboxStorageLayout.Split,
        FreshRead = """
            WITH c AS MATERIALIZED (
                SELECT id, retry_count FROM outbox.outbox_message_state
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
                ORDER BY id LIMIT $1
                FOR NO KEY UPDATE SKIP LOCKED)
            SELECT c.id, r.type_id, c.retry_count, octet_length(r.content), r.content, r.content_format, r.content_encoding, convert_to(r.traceparent, 'UTF8'), r.correlation_id, pg_column_size(r.content), convert_to(r.metadata, 'UTF8')
            FROM c CROSS JOIN LATERAL (
                SELECT r.type_id, r.content, r.content_format, r.content_encoding, r.traceparent, r.correlation_id, r.metadata
                FROM outbox.outbox_message_records r WHERE r.id = c.id LIMIT 1) r
            """,
        DueRead = """
            WITH c AS MATERIALIZED (
                SELECT id, retry_count FROM outbox.outbox_message_state
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                  AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
                ORDER BY next_retry_at, id LIMIT $1
                FOR NO KEY UPDATE SKIP LOCKED)
            SELECT c.id, r.type_id, c.retry_count, octet_length(r.content), r.content, r.content_format, r.content_encoding, convert_to(r.traceparent, 'UTF8'), r.correlation_id, pg_column_size(r.content), convert_to(r.metadata, 'UTF8')
            FROM c CROSS JOIN LATERAL (
                SELECT r.type_id, r.content, r.content_format, r.content_encoding, r.traceparent, r.correlation_id, r.metadata
                FROM outbox.outbox_message_records r WHERE r.id = c.id LIMIT 1) r
            """,
        Complete = """
            WITH updated AS (
                UPDATE outbox.outbox_message_state SET processed_on_utc = clock_timestamp()
                WHERE id = ANY($1::uuid[]) AND processed_on_utc IS NULL
                RETURNING id)
            SELECT 1 / CASE WHEN count(*) = cardinality($1::uuid[]) THEN 1 ELSE 0 END FROM updated
            """,
        DeleteMessage = """
            WITH deleted AS (
                DELETE FROM outbox.outbox_message_state
                WHERE id = ANY($1::uuid[]) AND processed_on_utc IS NULL
                RETURNING id
            ), records AS (
                DELETE FROM outbox.outbox_message_records r USING deleted WHERE r.id = deleted.id AND r.id = ANY($1::uuid[]))
            SELECT 1 / CASE WHEN count(*) = cardinality($1::uuid[]) THEN 1 ELSE 0 END FROM deleted
            """,
        // The record is untouched, and on exhaustion it stays for replay.
        Retry = """
            WITH updated AS (
                UPDATE outbox.outbox_message_state m
                SET retry_count = r.count + 1, error = r.error,
                    next_retry_at = clock_timestamp() + r.delay,
                    failed_permanently_on_utc = CASE WHEN r.delay IS NULL THEN clock_timestamp() END
                FROM unnest($1::uuid[], $2::integer[], $3::text[], $4::interval[]) AS r(id, count, error, delay)
                WHERE m.id = r.id AND m.id = ANY($1::uuid[]) AND m.processed_on_utc IS NULL
                RETURNING m.id)
            SELECT 1 / CASE WHEN count(*) = cardinality($1::uuid[]) THEN 1 ELSE 0 END FROM updated
            """,
        DeadLetters = """
            SELECT s.id, r.type_id, s.retry_count, s.error, s.failed_permanently_on_utc
            FROM outbox.outbox_message_state s JOIN outbox.outbox_message_records r ON r.id = s.id
            WHERE s.failed_permanently_on_utc IS NOT NULL
            ORDER BY s.failed_permanently_on_utc, s.id LIMIT $1
            """,
        IsDeadLetter = "SELECT EXISTS (SELECT FROM outbox.outbox_message_state WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL)",
        Replay = $"""
            UPDATE outbox.outbox_message_state SET retry_count = 0, error = NULL, next_retry_at = NULL, failed_permanently_on_utc = NULL
            WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL
                AND id >= {OutboxSchema.IdUpperBoundSql("(statement_timestamp() - $2)")}
            """,
        CountDeadLetters = CountDeadLettersSql("outbox.outbox_message_state", SplitTypeId),
        ReplayMany = ReplayManySql("outbox.outbox_message_state", SplitTypeId),
        // The time of the first entry of each lane index, one column each: no join, no column read (the same shape as
        // SingleTable's). The third column counts dead letters over IX_outbox_message_state_dead_letters, capped like
        // SingleTable's; the fourth is PendingShareSql (records has no processed_on_utc).
        OldestPending = $"""
            SELECT
                (SELECT {MessageTimeSql("id")} FROM outbox.outbox_message_state
                 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
                 ORDER BY id LIMIT 1),
                (SELECT {MessageTimeSql("id")} FROM outbox.outbox_message_state
                 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                   AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
                 ORDER BY next_retry_at, id LIMIT 1),
                (SELECT count(*) FROM (SELECT 1 FROM outbox.outbox_message_state WHERE failed_permanently_on_utc IS NOT NULL LIMIT {DeadLetterCountCap}) d),
                {PendingShareSql}
            """,
        Insert = """
            WITH r AS (INSERT INTO outbox.outbox_message_records
                    (id, type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content)
                VALUES ($1, $2, $3, $4, $5, $6, $8, $7))
            INSERT INTO outbox.outbox_message_state (id) VALUES ($1)
            """,
        InsertUnnest = """
            WITH r AS (
                INSERT INTO outbox.outbox_message_records
                    (id, type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content)
                SELECT u.id, u.type_id, @format::smallint, u.encoding, u.correlation_id, u.traceparent, u.metadata, u.content
                FROM unnest(@ids::uuid[], @types::integer[], @encodings::smallint[], @traceparents::text[], @metadata::text[], @correlations::uuid[],
                    @contents::bytea[]) AS u(id, type_id, encoding, traceparent, metadata, correlation_id, content))
            INSERT INTO outbox.outbox_message_state (id) SELECT * FROM unnest(@ids::uuid[])
            """,
        InsertUnnestPositional = """
            WITH r AS (
                INSERT INTO outbox.outbox_message_records
                    (id, type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content)
                SELECT u.id, u.type_id, $4::smallint, u.encoding, u.correlation_id, u.traceparent, u.metadata, u.content
                FROM unnest($1::uuid[], $2::integer[], $3::smallint[], $5::text[], $8::text[], $6::uuid[],
                    $7::bytea[]) AS u(id, type_id, encoding, traceparent, metadata, correlation_id, content))
            INSERT INTO outbox.outbox_message_state (id) SELECT * FROM unnest($1::uuid[])
            """,
        Copy =
        [
            new("COPY outbox.outbox_message_records (id, type_id, content_format, content_encoding, correlation_id, traceparent, metadata, content) " +
                "FROM STDIN (FORMAT BINARY)", CopyColumns.Record),
            new("COPY outbox.outbox_message_state (id) FROM STDIN (FORMAT BINARY)", CopyColumns.Id),
        ],
        // State first, then the records of the state rows actually deleted; the ids come from state, so a missing record
        // cannot shorten the batch and end the keyset walk early.
        PurgeProcessed = SplitPurge("processed_on_utc"),
        PurgeFailed = SplitPurge("failed_permanently_on_utc"),
        Tables = ["outbox_message_records", "outbox_message_state"],
    };

    // A scalar subquery, which the planner never turns into a join: one primary key probe for each dead letter that is left.
    private const string SplitTypeId = "(SELECT r.type_id FROM outbox.outbox_message_records r WHERE r.id = m.id)";

    /// <summary>The dead letters m of an <see cref="OutboxDeadLetterFilter"/>: $1 FailedBefore, $2 FailedFrom, $3 TypeId, $4 ErrorContains
    /// (null: no condition). $5 is the replay window (<see cref="ReplayableSql"/>). The time range is that of the dead-letter index.</summary>
    private static string FilterSql(string typeId) =>
        "m.failed_permanently_on_utc < $1 AND m.processed_on_utc IS NULL AND ($2 IS NULL OR m.failed_permanently_on_utc >= $2) " +
        $"AND ($4 IS NULL OR strpos(m.error, $4) > 0) AND ($3 IS NULL OR {typeId} = $3)";

    // A property: a static field below Single would still be null when Single is built.
    private static string ReplayableSql => $"m.id >= {OutboxSchema.IdUpperBoundSql("(statement_timestamp() - $5)")}";

    private static string CountDeadLettersSql(string table, string typeId) => $"""
        SELECT count(*) FILTER (WHERE {ReplayableSql}), count(*) FILTER (WHERE NOT {ReplayableSql}),
            EXISTS (SELECT FROM {table} WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp())
        FROM {table} m WHERE {FilterSql(typeId)}
        """;

    // SKIP LOCKED: neither cleanup nor a second operator is waited for. retry_count = 1, because a row never charged whose
    // destination is still missing would be deferred again and again and never become a dead letter.
    private static string ReplayManySql(string table, string typeId) => $"""
        WITH picked AS MATERIALIZED (
            SELECT m.id FROM {table} m
            WHERE {FilterSql(typeId)} AND {ReplayableSql}
            ORDER BY m.failed_permanently_on_utc, m.id LIMIT 1000
            FOR NO KEY UPDATE SKIP LOCKED)
        UPDATE {table} m SET retry_count = 1, error = NULL, next_retry_at = clock_timestamp(), failed_permanently_on_utc = NULL
        FROM picked WHERE m.id = picked.id
        """;

    // Keyset over the primary key: the id range bounds the scan, and only rows the time column says are past the cutoff go.
    private static string Purge(string table, string column) => $"""
        WITH picked AS MATERIALIZED (
            SELECT id FROM {table}
            WHERE id > $4 AND id < LEAST({OutboxSchema.IdUpperBoundSql("$1")}, $3)
              AND {column} IS NOT NULL AND {column} < $1
            ORDER BY id LIMIT $2 FOR UPDATE SKIP LOCKED)
        DELETE FROM {table} m USING picked WHERE m.id = picked.id RETURNING m.id
        """;

    private static string SplitPurge(string column) => $"""
        WITH picked AS MATERIALIZED (
            SELECT id FROM outbox.outbox_message_state
            WHERE id > $4 AND id < LEAST({OutboxSchema.IdUpperBoundSql("$1")}, $3)
              AND {column} IS NOT NULL AND {column} < $1
            ORDER BY id LIMIT $2 FOR UPDATE SKIP LOCKED
        ), gone AS (
            DELETE FROM outbox.outbox_message_state m USING picked WHERE m.id = picked.id RETURNING m.id
        ), records AS (
            DELETE FROM outbox.outbox_message_records r USING gone WHERE r.id = gone.id AND r.id > $4 AND r.id < $3)
        SELECT id FROM gone
        """;

    /// <summary>The save statement of one completion mode; DeleteInline's (it also marks rows stored out of line with Complete).</summary>
    internal string CompleteSql(OutboxCompletion completion) => completion switch
    {
        OutboxCompletion.MarkProcessed => Complete,
        OutboxCompletion.DeleteMessage or OutboxCompletion.DeleteInline => DeleteMessage,
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<string>(nameof(completion)),
    };

    /// <summary>Throws on a completion mode that is not defined.</summary>
    internal static void Validate(OutboxCompletion completion)
    {
        if (!Enum.IsDefined(completion)) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(completion));
    }

    /// <summary>
    /// The SQL time (timestamptz, ms precision) of a time-ordered uuid expression: the same instant as
    /// <see cref="OutboxMessageIds.GetTimestamp"/>, and the body of the migrations' <c>outbox.message_time(id)</c>.
    /// Runtime statements inline it, so a schema made by EnsureCreated (which has no function) works too.
    /// </summary>
    internal static string MessageTimeSql(string id) =>
        $"to_timestamp(('x' || left(encode(uuid_send({id}), 'hex'), 12))::bit(48)::bigint / 1000.0)";

    /// <summary>CREATE OR REPLACE of <c>outbox.message_time(id uuid)</c>, which both migration sets run.</summary>
    internal static readonly string MessageTimeFunctionSql =
        "CREATE OR REPLACE FUNCTION outbox.message_time(id uuid) RETURNS timestamptz LANGUAGE sql IMMUTABLE PARALLEL SAFE " +
        $"RETURN {MessageTimeSql("id")};";

    internal static OutboxLayoutSql For(OutboxStorageLayout layout) => layout switch
    {
        OutboxStorageLayout.SingleTable => Single,
        OutboxStorageLayout.Split => Split,
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<OutboxLayoutSql>(nameof(layout)),
    };

    private static readonly ConcurrentDictionary<(OutboxStorageLayout Layout, string Schema), OutboxLayoutSql> OtherSchemas = new();

    /// <summary>One instance per layout and schema, so its text identifies a prepared statement. Refuses a name that cannot be a schema.</summary>
    internal static OutboxLayoutSql For(OutboxStorageLayout layout, string schema)
    {
        var standard = For(layout);
        return schema == OutboxSchemaName.Default ? standard
            : OtherSchemas.GetOrAdd((layout, OutboxSchemaName.Validate(schema)), static (key, standard) => standard.InSchema(key.Schema), standard);
    }

    private OutboxLayoutSql InSchema(string schema)
    {
        return new()
        {
            Layout = Layout,
            Schema = schema,
            FreshRead = To(FreshRead),
            DueRead = To(DueRead),
            Complete = To(Complete),
            DeleteMessage = To(DeleteMessage),
            Retry = To(Retry),
            DeadLetters = To(DeadLetters),
            Replay = To(Replay),
            IsDeadLetter = To(IsDeadLetter),
            CountDeadLetters = To(CountDeadLetters),
            ReplayMany = To(ReplayMany),
            OldestPending = To(OldestPending),
            Insert = To(Insert),
            InsertUnnest = To(InsertUnnest),
            InsertUnnestPositional = To(InsertUnnestPositional),
            PurgeProcessed = To(PurgeProcessed),
            PurgeFailed = To(PurgeFailed),
            Copy = Array.ConvertAll(Copy, target => target with { Sql = To(target.Sql) }),
            Tables = Tables,
        };

        string To(string sql) => OutboxSchemaName.In(sql, schema);
    }

    internal string ReadSql(OutboxReadLane lane) => lane == OutboxReadLane.Due ? DueRead : FreshRead;
}

/// <summary>The columns one COPY target writes.</summary>
internal enum CopyColumns : byte
{
    /// <summary>The id alone: the Split state row.</summary>
    Id,
    /// <summary>Every immutable column, in this order: id, type_id, content_format, content_encoding, correlation_id,
    /// traceparent, metadata, content. The whole single-table row, or the Split record.</summary>
    Record,
}

/// <summary>One binary COPY statement of a layout's writer and the columns it takes.</summary>
internal readonly record struct CopyTarget(string Sql, CopyColumns Columns);
