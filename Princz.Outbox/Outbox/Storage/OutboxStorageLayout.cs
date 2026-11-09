using System.Collections.Concurrent;
using System.Globalization;
using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Serialization;

namespace Princz.Outbox.Outbox.Storage;

/// <summary>Physical table layout of the PostgreSQL outbox. Must match the schema (outbox.sql or outbox-split.sql).</summary>
public enum OutboxStorageLayout
{
    /// <summary>outbox.outbox_messages: state and payload in one row. Default.</summary>
    SingleTable = 0,
    /// <summary>outbox.outbox_message_records (written once: id, type_id, content_format, content_encoding, correlation_id,
    /// traceparent, content) +
    /// outbox.outbox_message_state (what dispatch updates).</summary>
    Split = 1,
}

/// <summary>What the dispatcher does with a published message. Registration: <c>AddOutboxCompletion</c>.</summary>
public enum OutboxCompletion
{
    /// <summary>Set processed_on_utc; rows stay until retention. Both layouts. Default.</summary>
    MarkProcessed = 0,
    /// <summary>Delete the whole message (both tables under Split). No processed history.</summary>
    DeleteMessage = 1,
    /// <summary>Split only: delete the state row and keep the immutable record as processed history until retention.
    /// "Processed" means a record without a state row. No processed time is stored (the id gives the creation time), so
    /// retention keeps a record until its id time is older than <c>ProcessedRetentionDuration</c>.</summary>
    DeleteState = 2,
}

/// <summary>
/// Every statement whose text depends on the layout. Contract every instance keeps:
/// <list type="bullet">
/// <item>FreshRead/DueRead: $1 = limit; columns (id uuid, type_id int, retry_count int, octet_length int, content bytea,
/// content_format smallint, content_encoding smallint, traceparent text NULL, correlation_id uuid NULL), the first seven never
/// NULL; only state rows are locked, FOR NO KEY UPDATE SKIP LOCKED.</item>
/// <item>Complete/DeleteMessage/DeleteState/Retry: parameter names completed, retry_ids, retry_counts, retry_errors, retry_delays,
/// max_retries (max_retries last); one row out; 1/CASE count guard -> SQLSTATE 22012 on mismatch.</item>
/// <item>Insert: $1 id, $2 type_id, $3 content, with {0} content_format and {1} content_encoding as literals, and {2}
/// traceparent and {3} correlation_id each either NULL or the next parameter ($4, then $5) (one batch command per message;
/// render it with <see cref="InsertFor"/>, so an untraced, uncorrelated row binds three parameters). InsertUnnest: @ids @types
/// @encodings @traceparents @correlations @contents, and the scalar @format.</item>
/// <item>Ordering: ids are time-ordered (ULID or UUIDv7, checked by every writer), so the fresh lane claims ORDER BY id and
/// the due lane ORDER BY next_retry_at, id. No time column is stored: the enqueue time is <see cref="MessageTimeSql"/>.</item>
/// <item>PurgeProcessed/PurgeFailed/PurgeHistory: $1 cutoff timestamptz, $2 limit int, $3 exclusive upper id bound uuid (all
/// ones when the tables are not partitioned; see <see cref="OutboxPartitioning"/>), $4 resume-after id uuid (the zero uuid
/// first). They walk the primary key by id range (below <see cref="OutboxSchema.IdUpperBoundSql"/> of the cutoff: a message
/// is processed or dead-lettered after its id time) in id order, and return one row (the id) per message deleted; the caller
/// passes the largest as the next $4, so a purge run walks the rows it keeps once, not once per batch.</item>
/// <item>Retry and the Split DeleteMessage carry a redundant <c>id = ANY(...)</c> qual, so a custom plan prunes partitions.</item>
/// <item>No foreign keys: every statement that removes a message deletes both tables explicitly, state, then records. A record
/// row is deleted only by a statement that first deleted or holds its state row, or (PurgeHistory) once it has none.</item>
/// </list>
/// </summary>
internal sealed class OutboxLayoutSql
{
    internal required OutboxStorageLayout Layout { get; init; }
    internal required string FreshRead { get; init; }
    internal required string DueRead { get; init; }
    internal required string Complete { get; init; }
    internal required string DeleteMessage { get; init; }
    /// <summary>Split only (<see cref="OutboxCompletion.DeleteState"/>); null under SingleTable.</summary>
    internal string? DeleteState { get; init; }
    internal required string Retry { get; init; }
    internal required string DeadLetters { get; init; }
    internal required string Replay { get; init; }
    internal required string OldestPending { get; init; }
    internal required string Insert { get; init; }
    internal required string InsertUnnest { get; init; }
    /// <summary>Executed in order inside the unit's transaction.</summary>
    internal required CopyTarget[] Copy { get; init; }
    internal required string PurgeProcessed { get; init; }
    internal required string PurgeFailed { get; init; }
    /// <summary>Split only: retention of <see cref="OutboxCompletion.DeleteState"/>'s history (records without a state row).</summary>
    internal string? PurgeHistory { get; init; }
    /// <summary>Outbox-owned tables in insert order (tests, harness, TRUNCATE).</summary>
    internal required string[] Tables { get; init; }

    // Each purge statement locks the rows it picks and skips locked ones, so cleanup on several instances takes different
    // rows instead of queuing on the same oldest ones. MATERIALIZED runs the pick once: inlined, the LIMIT could be evaluated
    // again and delete rows it never locked.
    internal const string InboxPurgeSql =
        "WITH picked AS MATERIALIZED (SELECT ctid FROM outbox.inbox_messages " +
        "WHERE processed_on_utc < $1 LIMIT $2 FOR UPDATE SKIP LOCKED) " +
        "DELETE FROM outbox.inbox_messages i USING picked WHERE i.ctid = picked.ctid";

    // One claim per lane, each over its own partial index (IX_outbox_messages_fresh, IX_outbox_messages_due). NO KEY UPDATE
    // is enough for the UPDATE outcomes, which never change the key. With DeleteMessage the save's DELETE upgrades the
    // lock to FOR UPDATE, which conflicts only with FOR KEY SHARE (foreign keys; the outbox tables have none). statement_timestamp(), unlike clock_timestamp(), is stable within the statement, so the planner can bound the
    // due scan instead of filtering every waiting row. Dividing by zero in the save statements raises an error inside the
    // transaction, so the COMMIT later in the same command never runs.
    internal static readonly OutboxLayoutSql Single = new()
    {
        Layout = OutboxStorageLayout.SingleTable,
        FreshRead = """
            SELECT id, type_id, retry_count, octet_length(content), content, content_format, content_encoding, traceparent, correlation_id
            FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
            ORDER BY id LIMIT $1 FOR NO KEY UPDATE SKIP LOCKED
            """,
        DueRead = """
            SELECT id, type_id, retry_count, octet_length(content), content, content_format, content_encoding, traceparent, correlation_id
            FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
              AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
            ORDER BY next_retry_at, id LIMIT $1 FOR NO KEY UPDATE SKIP LOCKED
            """,
        Complete = """
            WITH updated AS (
                UPDATE outbox.outbox_messages SET processed_on_utc = clock_timestamp()
                WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
                RETURNING id
            )
            SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM updated
            """,
        // OutboxCompletion.DeleteMessage: same guard, but the row is gone instead of waiting for cleanup.
        DeleteMessage = """
            WITH deleted AS (
                DELETE FROM outbox.outbox_messages
                WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
                RETURNING id
            )
            SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM deleted
            """,
        Retry = """
            WITH updated AS (
                UPDATE outbox.outbox_messages m
                SET retry_count = r.count + 1, error = r.error,
                    next_retry_at = CASE WHEN r.count + 1 >= @max_retries THEN NULL ELSE clock_timestamp() + r.delay END,
                    failed_permanently_on_utc = CASE WHEN r.count + 1 >= @max_retries THEN clock_timestamp() ELSE NULL END
                FROM unnest(@retry_ids::uuid[], @retry_counts::integer[], @retry_errors::text[], @retry_delays::interval[]) AS r(id, count, error, delay)
                WHERE m.id = r.id AND m.id = ANY(@retry_ids::uuid[]) AND m.processed_on_utc IS NULL
                RETURNING m.id
            )
            SELECT 1 / CASE WHEN count(*) = cardinality(@retry_ids::uuid[]) THEN 1 ELSE 0 END FROM updated
            """,
        DeadLetters = """
            SELECT id, type_id, retry_count, error, failed_permanently_on_utc
            FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL
            ORDER BY failed_permanently_on_utc, id LIMIT $1
            """,
        Replay = """
            UPDATE outbox.outbox_messages SET retry_count = 0, error = NULL, next_retry_at = NULL,
                failed_permanently_on_utc = NULL
            WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL
            """,
        // Two index probes. Fresh: the first entry of IX_outbox_messages_fresh. Due: the first entry of IX_outbox_messages_due,
        // the retry due longest, in claim order. Retries still waiting are not dispatchable, so they do not count.
        // Ids are time-ordered, so the time of the lowest fresh id is the oldest fresh row.
        // ponytail: the due half is the retry due longest, not the oldest due id; min() over the due range would scan the
        // whole due backlog on every refresh. The second column is the dead-letter count (the outbox.dead_letters gauge), an
        // index-only count over IX_outbox_messages_dead_letters that grows only with the dead letters retention keeps.
        OldestPending = $"""
            SELECT LEAST(
                (SELECT {MessageTimeSql("id")} FROM outbox.outbox_messages
                 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
                 ORDER BY id LIMIT 1),
                (SELECT {MessageTimeSql("id")} FROM outbox.outbox_messages
                 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                   AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
                 ORDER BY next_retry_at, id LIMIT 1)),
                (SELECT count(*) FROM outbox.outbox_messages WHERE failed_permanently_on_utc IS NOT NULL)
            """,
        Insert = "INSERT INTO outbox.outbox_messages " +
            "(id, type_id, content_format, content_encoding, correlation_id, traceparent, content) " +
            "VALUES($1, $2, {0}, {1}, {3}, {2}, $3);",
        InsertUnnest = """
            INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, correlation_id, traceparent, content)
            SELECT u.id, u.type_id, @format::smallint, u.encoding, u.correlation_id, u.traceparent, u.content
            FROM unnest(@ids::uuid[], @types::integer[], @encodings::smallint[], @traceparents::text[], @correlations::uuid[],
                @contents::bytea[]) AS u(id, type_id, encoding, traceparent, correlation_id, content)
            """,
        Copy =
        [
            new("COPY outbox.outbox_messages (id, type_id, content_format, content_encoding, correlation_id, traceparent, content) " +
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
            SELECT c.id, r.type_id, c.retry_count, octet_length(r.content), r.content, r.content_format, r.content_encoding, r.traceparent, r.correlation_id
            FROM c CROSS JOIN LATERAL (
                SELECT r.type_id, r.content, r.content_format, r.content_encoding, r.traceparent, r.correlation_id
                FROM outbox.outbox_message_records r WHERE r.id = c.id LIMIT 1) r
            """,
        DueRead = """
            WITH c AS MATERIALIZED (
                SELECT id, retry_count FROM outbox.outbox_message_state
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                  AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
                ORDER BY next_retry_at, id LIMIT $1
                FOR NO KEY UPDATE SKIP LOCKED)
            SELECT c.id, r.type_id, c.retry_count, octet_length(r.content), r.content, r.content_format, r.content_encoding, r.traceparent, r.correlation_id
            FROM c CROSS JOIN LATERAL (
                SELECT r.type_id, r.content, r.content_format, r.content_encoding, r.traceparent, r.correlation_id
                FROM outbox.outbox_message_records r WHERE r.id = c.id LIMIT 1) r
            """,
        Complete = """
            WITH updated AS (
                UPDATE outbox.outbox_message_state SET processed_on_utc = clock_timestamp()
                WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
                RETURNING id)
            SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM updated
            """,
        DeleteMessage = """
            WITH deleted AS (
                DELETE FROM outbox.outbox_message_state
                WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
                RETURNING id
            ), records AS (
                DELETE FROM outbox.outbox_message_records r USING deleted WHERE r.id = deleted.id AND r.id = ANY(@completed::uuid[]))
            SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM deleted
            """,
        // OutboxCompletion.DeleteState: the record stays as processed history; processed_on_utc is never set.
        DeleteState = """
            WITH deleted AS (
                DELETE FROM outbox.outbox_message_state
                WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
                RETURNING id)
            SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM deleted
            """,
        // The record is untouched, and on exhaustion it stays for replay.
        Retry = """
            WITH updated AS (
                UPDATE outbox.outbox_message_state m
                SET retry_count = r.count + 1, error = r.error,
                    next_retry_at = CASE WHEN r.count + 1 >= @max_retries THEN NULL ELSE clock_timestamp() + r.delay END,
                    failed_permanently_on_utc = CASE WHEN r.count + 1 >= @max_retries THEN clock_timestamp() ELSE NULL END
                FROM unnest(@retry_ids::uuid[], @retry_counts::integer[], @retry_errors::text[], @retry_delays::interval[]) AS r(id, count, error, delay)
                WHERE m.id = r.id AND m.id = ANY(@retry_ids::uuid[]) AND m.processed_on_utc IS NULL
                RETURNING m.id)
            SELECT 1 / CASE WHEN count(*) = cardinality(@retry_ids::uuid[]) THEN 1 ELSE 0 END FROM updated
            """,
        DeadLetters = """
            SELECT s.id, r.type_id, s.retry_count, s.error, s.failed_permanently_on_utc
            FROM outbox.outbox_message_state s JOIN outbox.outbox_message_records r ON r.id = s.id
            WHERE s.failed_permanently_on_utc IS NOT NULL
            ORDER BY s.failed_permanently_on_utc, s.id LIMIT $1
            """,
        Replay = """
            UPDATE outbox.outbox_message_state SET retry_count = 0, error = NULL, next_retry_at = NULL, failed_permanently_on_utc = NULL
            WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL
            """,
        // The time of the first entry of each lane index: no join, no column (the same shape as SingleTable's).
        // The second column counts dead letters over IX_outbox_message_state_dead_letters.
        OldestPending = $"""
            SELECT LEAST(
                (SELECT {MessageTimeSql("id")} FROM outbox.outbox_message_state
                 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
                 ORDER BY id LIMIT 1),
                (SELECT {MessageTimeSql("id")} FROM outbox.outbox_message_state
                 WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                   AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
                 ORDER BY next_retry_at, id LIMIT 1)),
                (SELECT count(*) FROM outbox.outbox_message_state WHERE failed_permanently_on_utc IS NOT NULL)
            """,
        Insert = """
            WITH r AS (INSERT INTO outbox.outbox_message_records
                    (id, type_id, content_format, content_encoding, correlation_id, traceparent, content)
                VALUES ($1, $2, {0}, {1}, {3}, {2}, $3))
            INSERT INTO outbox.outbox_message_state (id) VALUES ($1)
            """,
        InsertUnnest = """
            WITH r AS (
                INSERT INTO outbox.outbox_message_records
                    (id, type_id, content_format, content_encoding, correlation_id, traceparent, content)
                SELECT u.id, u.type_id, @format::smallint, u.encoding, u.correlation_id, u.traceparent, u.content
                FROM unnest(@ids::uuid[], @types::integer[], @encodings::smallint[], @traceparents::text[], @correlations::uuid[],
                    @contents::bytea[]) AS u(id, type_id, encoding, traceparent, correlation_id, content))
            INSERT INTO outbox.outbox_message_state (id) SELECT * FROM unnest(@ids::uuid[])
            """,
        Copy =
        [
            new("COPY outbox.outbox_message_records (id, type_id, content_format, content_encoding, correlation_id, traceparent, content) " +
                "FROM STDIN (FORMAT BINARY)", CopyColumns.Record),
            new("COPY outbox.outbox_message_state (id) FROM STDIN (FORMAT BINARY)", CopyColumns.Id),
        ],
        // State first, then the records of the state rows actually deleted; the ids come from state, so a missing record
        // cannot shorten the batch and end the keyset walk early.
        PurgeProcessed = SplitPurge("processed_on_utc"),
        PurgeFailed = SplitPurge("failed_permanently_on_utc"),
        // DeleteState's history: records without a state row, by id time. FOR UPDATE OF r keeps two cleanups apart.
        PurgeHistory = $"""
            WITH picked AS MATERIALIZED (
                SELECT r.id FROM outbox.outbox_message_records r
                WHERE r.id > $4 AND r.id < LEAST({OutboxSchema.IdUpperBoundSql("$1")}, $3)
                  AND NOT EXISTS (SELECT 1 FROM outbox.outbox_message_state s WHERE s.id = r.id)
                ORDER BY r.id LIMIT $2 FOR UPDATE OF r SKIP LOCKED)
            DELETE FROM outbox.outbox_message_records r USING picked WHERE r.id = picked.id RETURNING r.id
            """,
        Tables = ["outbox_message_records", "outbox_message_state"],
    };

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

    /// <summary>The save statement of one completion mode.</summary>
    internal string CompleteSql(OutboxCompletion completion) => completion switch
    {
        OutboxCompletion.MarkProcessed => Complete,
        OutboxCompletion.DeleteMessage => DeleteMessage,
        OutboxCompletion.DeleteState => DeleteState ?? ThrowHelper.ThrowArgumentException<string>(nameof(completion), DeleteStateError),
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<string>(nameof(completion)),
    };

    /// <summary>The retention statement of processed messages in one completion mode.</summary>
    internal string PurgeProcessedSql(OutboxCompletion completion) =>
        completion == OutboxCompletion.DeleteState
            ? PurgeHistory ?? ThrowHelper.ThrowArgumentException<string>(nameof(completion), DeleteStateError)
            : PurgeProcessed;

    internal const string DeleteStateError = "OutboxCompletion.DeleteState requires OutboxStorageLayout.Split.";

    /// <summary>Throws on a layout and completion mode that do not go together (DeleteState needs Split).</summary>
    internal static void Validate(OutboxStorageLayout layout, OutboxCompletion completion)
    {
        if (!Enum.IsDefined(completion)) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(completion));
        if (completion == OutboxCompletion.DeleteState && layout != OutboxStorageLayout.Split)
            ThrowHelper.ThrowArgumentException(nameof(completion), DeleteStateError);
    }

    /// <summary>
    /// The SQL time (timestamptz, ms precision) of a time-ordered uuid expression: the same instant as
    /// <see cref="Utils.OutboxMessageIds.GetTimestamp"/>, and the body of the migrations' <c>outbox.message_time(id)</c>.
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

    internal string ReadSql(OutboxReadLane lane) => lane == OutboxReadLane.Due ? DueRead : FreshRead;

    // Rendered inserts by (format, encoding, traced, correlated). Literals rather than parameters, so the batch writer adds no
    // parameter objects per message for the constant columns, and an untraced, uncorrelated row binds NULL literals; a writer
    // uses one format and a few encodings, so a connection prepares only a few statements.
    private readonly ConcurrentDictionary<long, string> _inserts = new();

    /// <summary>
    /// <see cref="Insert"/> with the content format and encoding as literals, and traceparent ($4) and correlation_id ($4 or $5)
    /// as parameters only when the row has them; cached, so a warm call allocates nothing.
    /// </summary>
    internal string InsertFor(OutboxContentFormat format, OutboxContentEncoding encoding, bool traced = false, bool correlated = false) =>
        _inserts.GetOrAdd(((long)(ushort)format << 32) | ((long)(ushort)encoding << 2) | (traced ? 1L : 0) | (correlated ? 2L : 0),
            static (key, template) =>
            {
                bool traced = (key & 1) != 0, correlated = (key & 2) != 0;
                return string.Format(CultureInfo.InvariantCulture, template, (short)(key >> 32), (short)(ushort)(key >> 2),
                    traced ? "$4" : "NULL", correlated ? (traced ? "$5" : "$4") : "NULL");
            }, Insert);

    /// <summary>
    /// Which layout an EF model maps: the main table of <see cref="OutboxMessageEntity"/> (records under Split). Throws for any
    /// other mapping, for example a context derived from <see cref="OutboxDbContext"/> whose <c>OnModelCreating</c> skips the
    /// base call and so falls back to EF's conventions: the store's SQL would read tables EF never writes.
    /// </summary>
    internal static OutboxStorageLayout LayoutOf(IModel model)
    {
        var entity = model.FindEntityType(typeof(OutboxMessageEntity));
        var (schema, table) = (entity?.GetSchema(), entity?.GetTableName());
        if (schema == "outbox" && table == "outbox_messages") return OutboxStorageLayout.SingleTable;
        if (schema == "outbox" && table == "outbox_message_records") return OutboxStorageLayout.Split;
        return ThrowHelper.ThrowInvalidOperationException<OutboxStorageLayout>(entity is null
            ? $"The model does not map {nameof(OutboxMessageEntity)}; call modelBuilder.AddOutboxEntities(layout)."
            : $"{nameof(OutboxMessageEntity)} is mapped to {schema ?? "(default schema)"}.{table}, not to the outbox tables. Call "
              + "modelBuilder.AddOutboxEntities(layout), or base.OnModelCreating in a context derived from OutboxDbContext.");
    }
}

/// <summary>The columns one COPY target writes, always in this order: id, type_id, content_format, content_encoding,
/// correlation_id, traceparent, content.</summary>
[Flags]
internal enum CopyColumns : byte
{
    Id = 1, TypeId = 4, Content = 8, Format = 16, Encoding = 32, CorrelationId = 64, TraceParent = 128,
    /// <summary>Every immutable column: the whole single-table row, or the Split record.</summary>
    Record = Id | TypeId | Format | Encoding | CorrelationId | TraceParent | Content,
}

/// <summary>One binary COPY statement of a layout's writer and the columns it takes.</summary>
internal readonly record struct CopyTarget(string Sql, CopyColumns Columns);
