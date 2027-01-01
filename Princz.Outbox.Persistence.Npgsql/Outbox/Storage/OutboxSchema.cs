using CommunityToolkit.Diagnostics;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The part of the outbox schema EF cannot express in the model: the SQL functions, primary-key fillfactor 100, lz4 for the
/// payload column, the table of the scheduled messages, and under Split the fresh index on <c>(id)</c>, the state table's autovacuum parameters and the removal of
/// EF's linking foreign key. <see cref="MetadataColumnSql"/> is apart from it: a column that EF maps, added to a schema that is in
/// use. Each migration set runs it in a hand-written migration. A database made by
/// <c>EnsureCreated</c> must run <see cref="PostCreateSql"/> once afterwards, or it keeps EF's foreign key and lacks the
/// Split fresh index. Idempotent.
/// </summary>
public static class OutboxSchema
{
    /// <summary>The fresh lane's partial-index predicate (both layouts).</summary>
    public const string FreshFilter = "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL";

    /// <summary>
    /// Storage parameters of the churn table (outbox_messages, or outbox_message_state under Split): no truncation stall
    /// (vacuum_truncate off) and autovacuum by row count instead of table fraction. Defaults; tune with ALTER TABLE ... SET.
    /// </summary>
    public static readonly IReadOnlyList<(string Name, object Value)> ChurnStorageParameters =
    [
        ("vacuum_truncate", false),
        ("autovacuum_vacuum_scale_factor", 0),
        ("autovacuum_vacuum_threshold", 1000),
        ("autovacuum_vacuum_insert_scale_factor", 0),
        ("autovacuum_vacuum_insert_threshold", 1000),
        ("autovacuum_vacuum_cost_delay", 0),
        ("autovacuum_analyze_scale_factor", 0),
        ("autovacuum_analyze_threshold", 1000),
    ];

    /// <summary><see cref="ChurnStorageParameters"/> as the body of <c>SET (...)</c>.</summary>
    internal static readonly string ChurnStorageSql = string.Join(", ",
        ChurnStorageParameters.Select(static p => $"{p.Name} = {(p.Value is false ? "off" : p.Value)}"));

    /// <summary>The Split records table is written once: only the truncation stall matters.</summary>
    internal const string RecordsStorageSql = "vacuum_truncate = off";

    /// <summary>The <c>SET (...)</c> body of one outbox table (partition maintenance applies it to every new partition).</summary>
    internal static string StorageSqlOf(string table) => table == "outbox_message_records" ? RecordsStorageSql : ChurnStorageSql;

    /// <summary>
    /// The smallest uuid whose 48-bit ms time prefix is at or after <paramref name="t"/> (a timestamptz expression), other bits
    /// zero: <c>id &lt; IdUpperBoundSql(t)</c> holds exactly for time-ordered ids created before <paramref name="t"/>. The body
    /// of <c>outbox.id_upper_bound(t)</c>; runtime statements inline it, like <see cref="OutboxLayoutSql.MessageTimeSql"/>.
    /// </summary>
    internal static string IdUpperBoundSql(string t) =>
        $"(lpad(to_hex(ceil(extract(epoch FROM {t}) * 1000)::bigint), 12, '0') || repeat('0', 20))::uuid";

    /// <summary>CREATE OR REPLACE of <c>outbox.message_time(id)</c> and <c>outbox.id_upper_bound(t)</c>.</summary>
    internal static readonly string FunctionsSql =
        "CREATE SCHEMA IF NOT EXISTS outbox;\n" + OutboxLayoutSql.MessageTimeFunctionSql + "\n" +
        "CREATE OR REPLACE FUNCTION outbox.id_upper_bound(t timestamptz) RETURNS uuid LANGUAGE sql IMMUTABLE PARALLEL SAFE " +
        $"RETURN {IdUpperBoundSql("t")};\n";

    // Rows are inserted and deleted, never updated, so the pages need no free space. The checks are those of the outbox tables: a
    // row that one of them refused would stop every move. Created before the statements below use it.
    private static readonly string ScheduledSql = $"""
        CREATE TABLE IF NOT EXISTS outbox.scheduled_messages (
            id uuid NOT NULL,
            due_at timestamptz NOT NULL,
            type_id integer NOT NULL,
            content_format smallint NOT NULL,
            content_encoding smallint NOT NULL,
            correlation_id uuid,
            traceparent text,
            content bytea NOT NULL,
            metadata text,
            CONSTRAINT "PK_scheduled_messages" PRIMARY KEY (id) WITH (fillfactor = 100),
            CONSTRAINT "CK_scheduled_messages_id_not_empty" CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            CONSTRAINT "CK_scheduled_messages_traceparent" CHECK (traceparent IS NULL OR octet_length(traceparent) = 55)
        ) WITH ({ChurnStorageSql});
        CREATE INDEX IF NOT EXISTS "IX_scheduled_messages_due" ON outbox.scheduled_messages (due_at, id);

        """ + PayloadCompressionOf("scheduled_messages");

    private static readonly string SingleSql = FunctionsSql +
        "ALTER INDEX outbox.\"PK_outbox_messages\" SET (fillfactor = 100);\n" + PayloadCompressionOf("outbox_messages");

    private static readonly string SplitSql = FunctionsSql + $"""
        ALTER TABLE outbox.outbox_message_state DROP CONSTRAINT IF EXISTS "FK_outbox_message_state_outbox_message_records_id";
        CREATE INDEX IF NOT EXISTS "IX_outbox_message_state_fresh" ON outbox.outbox_message_state (id) WHERE {FreshFilter};
        ALTER TABLE outbox.outbox_message_state SET ({ChurnStorageSql});
        ALTER INDEX outbox."PK_outbox_message_records" SET (fillfactor = 100);
        ALTER INDEX outbox."PK_outbox_message_state" SET (fillfactor = 100);

        """ + PayloadCompressionOf("outbox_message_records");

    /// <summary>
    /// Opt-in and not part of <see cref="PostCreateSql"/>: sets the heap fillfactor of the churn table (outbox_messages, or
    /// outbox_message_state under Split), which leaves room on each page for the row version a completing UPDATE writes. It
    /// applies to pages filled afterwards. It helps only rows that the save UPDATEs: <c>MarkProcessed</c>, the rows above
    /// 2,000 stored payload bytes that <c>DeleteInline</c> marks, and retries. A row that <c>DeleteMessage</c> completes is
    /// deleted, so it gains nothing. It is untested on a partitioned parent. Measured 2026-11-12 on a quiet KVM
    /// host (2 vCPU AMD EPYC 9645, Linux 6.12), 1 KiB rows, MarkProcessed (docs/performance/experiments-2026-11-12-pr10.md): with 30-second checkpoints,
    /// 4% (70) and 6% (50) less WAL per message, three reps; with 5-minute checkpoints and retention purges in a 660 s window,
    /// one rep, 19.5% less with a heap 1.23 times larger (70) and 27% less with a heap 1.70 times larger (50). Measure it on
    /// your own checkpoint interval before using it (docs/storage-layouts.md).
    /// </summary>
    /// <remarks>ponytail: partitions made by partition maintenance do not get it; add it to <see cref="StorageSqlOf"/> if it ships.</remarks>
    /// <param name="layout">The table layout of the outbox schema.</param>
    /// <param name="fillFactor">10 to 100.</param>
    /// <param name="schema">The schema of the tables (<c>AddOutboxSchema</c>).</param>
    public static string ChurnFillFactorSql(OutboxStorageLayout layout, int fillFactor, string schema = "outbox")
    {
        OutboxSchemaName.Validate(schema);
        // PostgreSQL's own limits for a table's fillfactor.
        const int MinFillFactor = 10, MaxFillFactor = 100;
        ArgumentOutOfRangeException.ThrowIfLessThan(fillFactor, MinFillFactor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fillFactor, MaxFillFactor);
        var table = layout switch
        {
            OutboxStorageLayout.SingleTable => "outbox_messages",
            OutboxStorageLayout.Split => "outbox_message_state",
            _ => ThrowHelper.ThrowArgumentOutOfRangeException<string>(nameof(layout)),
        };
        return $"ALTER TABLE {schema}.{table} SET (fillfactor = {fillFactor});\n";
    }

    /// <summary>
    /// Puts the payload column (<c>content</c> of outbox_messages, or outbox_message_records under Split) and every partition of
    /// it on lz4 TOAST compression. It affects rows written afterwards; stored rows keep their bytes, and rows below about 2 KB
    /// are not compressed at all. A no-op, taking no lock, on a server built without lz4 and on a column already on lz4. The
    /// ALTERs take ACCESS EXCLUSIVE locks, the parent's held until commit, and wait behind open transactions at most 5 s in
    /// all, parent and partitions together, or the caller's lock_timeout when that is shorter (restored afterwards); after
    /// that it fails with 55P03 and changes nothing. The limit is per run: a retrying execution strategy runs it again.
    /// Part of <see cref="PostCreateSql"/>. Contains no '{' or '}'.
    /// </summary>
    /// <param name="layout">The table layout of the outbox schema.</param>
    /// <param name="schema">The schema of the tables (<c>AddOutboxSchema</c>).</param>
    public static string PayloadCompressionSql(OutboxStorageLayout layout, string schema = "outbox") => OutboxSchemaName.In(layout switch
    {
        OutboxStorageLayout.SingleTable => PayloadCompressionOf("outbox_messages"),
        OutboxStorageLayout.Split => PayloadCompressionOf("outbox_message_records"),
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<string>(nameof(layout)),
    }, OutboxSchemaName.Validate(schema));

    // SET COMPRESSION on a partitioned parent does not reach its existing partitions (PostgreSQL 14 to 18); partitions made
    // later copy it (LIKE ... INCLUDING COMPRESSION), and ATTACH does not. So the parent goes first, which also blocks
    // partition maintenance until commit, and then every attached partition. Catalog reads only: no lock on the tables.
    private static string PayloadCompressionOf(string table) => $"""
        DO $lz4$
        DECLARE
            v_table regclass := 'outbox.{table}'::regclass;
            v_lock_timeout text := current_setting('lock_timeout');
            -- One limit for the whole block, as the parent stays locked while each partition waits: 5 s, or the caller's
            -- lock_timeout when that is shorter.
            v_limit_ms int := (SELECT CASE WHEN setting::int BETWEEN 1 AND 5000 THEN setting::int ELSE 5000 END
                FROM pg_catalog.pg_settings WHERE name = 'lock_timeout');
            v_start timestamptz := clock_timestamp();
            v_part regclass;
        BEGIN
            IF NOT (SELECT 'lz4' = ANY (enumvals) FROM pg_catalog.pg_settings WHERE name = 'default_toast_compression')
               OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attname = 'content' AND a.attcompression <> 'l'
                   AND (a.attrelid = v_table
                        OR a.attrelid IN (SELECT inhrelid FROM pg_catalog.pg_inherits WHERE inhparent = v_table))) THEN
                RETURN;
            END IF;
            PERFORM set_config('lock_timeout', v_limit_ms::text, true);
            ALTER TABLE outbox.{table} ALTER COLUMN content SET COMPRESSION lz4;
            FOR v_part IN SELECT inhrelid FROM pg_catalog.pg_inherits WHERE inhparent = v_table LOOP
                PERFORM set_config('lock_timeout',
                    greatest(1, v_limit_ms - (extract(epoch FROM clock_timestamp() - v_start) * 1000)::int)::text, true);
                EXECUTE format('ALTER TABLE %s ALTER COLUMN content SET COMPRESSION lz4', v_part);
            END LOOP;
            PERFORM set_config('lock_timeout', v_lock_timeout, true);
        END
        $lz4$;

        """;

    /// <summary>
    /// Adds the nullable <c>metadata text</c> column to outbox_messages, or outbox_message_records under Split, and to every
    /// partition, also one that is detached and waits for cleanup, which <c>ALTER TABLE ... ADD COLUMN</c> on the table alone
    /// misses. The library's migrations run it; an application with its own <c>DbContext</c> puts it in its migration in place
    /// of the generated <c>AddColumn</c>. Safe to run again: with nothing to add it takes no lock.
    /// </summary>
    /// <remarks>
    /// <para>It takes ACCESS EXCLUSIVE locks, held until commit, and waits behind open transactions at most 5 s in all, table
    /// and partitions together, or the caller's lock_timeout when that is shorter (restored afterwards). After that it fails
    /// with 55P03. While the detach of a partition is not finished it fails with 55000. Both change nothing, so run it again.
    /// The limit is per run: a retrying execution strategy runs it again.</para>
    /// <para>No table is rewritten, and rows keep NULL. Contains no curly brackets, so <c>ExecuteSqlRaw</c> takes it as it is.</para>
    /// </remarks>
    /// <param name="layout">The table layout of the outbox schema.</param>
    /// <param name="schema">The schema of the outbox tables: a lowercase identifier.</param>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not an identifier of lowercase letters, digits and
    /// underscores of at most 63 characters, or starts with <c>pg_</c>.</exception>
    public static string MetadataColumnSql(OutboxStorageLayout layout, string schema = "outbox")
    {
        ArgumentNullException.ThrowIfNull(schema);
        // The name goes into the text, so only what needs no escaping passes; format('%I') below quotes a reserved word.
        if (schema.Length is 0 or > 63 || schema[0] is >= '0' and <= '9' || schema.StartsWith("pg_", StringComparison.Ordinal)
            || schema.AsSpan().ContainsAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789_"))
        {
            ThrowHelper.ThrowArgumentException(nameof(schema), $"'{schema}' is not a lowercase identifier of at most 63 characters "
                + "(letters, digits, underscore; not a digit first, not pg_ first).");
        }
        var table = layout switch
        {
            OutboxStorageLayout.SingleTable => "outbox_messages",
            OutboxStorageLayout.Split => "outbox_message_records",
            _ => ThrowHelper.ThrowArgumentOutOfRangeException<string>(nameof(layout)),
        };
        // statement_timeout cannot be the limit: set inside a DO block it does not count for that block. So the block counts
        // down one limit over all its locks. The table is locked first, which also stops partition maintenance, and the
        // partitions in the order in which ALTER TABLE would lock them.
        return $"""
            DO $metadata$
            DECLARE
                v_table regclass := format('%I.%I', '{schema}', '{table}')::regclass;
                v_lock_timeout text := current_setting('lock_timeout');
                v_limit_ms int := (SELECT CASE WHEN setting::int BETWEEN 1 AND 5000 THEN setting::int ELSE 5000 END
                    FROM pg_catalog.pg_settings WHERE name = 'lock_timeout');
                v_start timestamptz := clock_timestamp();
                v_left_ms int;
                v_part regclass;
                v_pending text;
                v_detached regclass[];
            BEGIN
                -- A detached partition is a table of its own that carries the bounds of its time in the name and in a CHECK.
                v_detached := ARRAY(SELECT c.oid::regclass FROM pg_catalog.pg_class c
                    WHERE c.relnamespace = '{schema}'::regnamespace AND c.relkind = 'r' AND NOT c.relispartition
                      AND c.relname ~ ('^{table}_p' || repeat('[0-9]', 14) || '$')
                      AND EXISTS (SELECT 1 FROM pg_catalog.pg_constraint k
                          WHERE k.conrelid = c.oid AND k.contype = 'c' AND k.conname = c.relname || '_bounds')
                    ORDER BY c.oid);
                IF NOT EXISTS (SELECT 1 FROM unnest(v_detached || v_table) AS t(oid) WHERE NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attrelid = t.oid AND a.attname = 'metadata' AND NOT a.attisdropped)) THEN
                    RETURN;
                END IF;

                PERFORM set_config('lock_timeout', v_limit_ms::text, true);
                EXECUTE format('LOCK TABLE ONLY %s IN ACCESS EXCLUSIVE MODE', v_table);
                -- ADD COLUMN skips such a partition, and its detach could then not be finished on PostgreSQL 18.
                SELECT string_agg(inhrelid::regclass::text, ', ') INTO v_pending
                    FROM pg_catalog.pg_inherits WHERE inhparent = v_table AND inhdetachpending;
                IF v_pending IS NOT NULL THEN
                    RAISE EXCEPTION 'outbox: the detach of % is not finished, so the metadata column was not added', v_pending
                        USING ERRCODE = '55000', HINT = 'Finish it with ALTER TABLE ... DETACH PARTITION ... FINALIZE, or let the '
                            'cleanup of a running dispatcher do it, and run this again.';
                END IF;
                -- Read again under the lock: a detach may have finished, or cleanup dropped a table, while this waited.
                FOR v_part IN
                    SELECT c.oid::regclass FROM pg_catalog.pg_class c LEFT JOIN pg_catalog.pg_inherits i ON i.inhrelid = c.oid
                    WHERE i.inhparent = v_table
                       OR (c.relnamespace = '{schema}'::regnamespace AND c.relkind = 'r' AND NOT c.relispartition
                           AND c.relname ~ ('^{table}_p' || repeat('[0-9]', 14) || '$')
                           AND EXISTS (SELECT 1 FROM pg_catalog.pg_constraint k
                               WHERE k.conrelid = c.oid AND k.contype = 'c' AND k.conname = c.relname || '_bounds'))
                    ORDER BY c.oid
                LOOP
                    v_left_ms := v_limit_ms - (extract(epoch FROM clock_timestamp() - v_start) * 1000)::int;
                    IF v_left_ms < 1 THEN
                        RAISE EXCEPTION 'outbox: the metadata column was not added, because its locks took longer than % ms', v_limit_ms
                            USING ERRCODE = '55P03';
                    END IF;
                    PERFORM set_config('lock_timeout', v_left_ms::text, true);
                    EXECUTE format('LOCK TABLE ONLY %s IN ACCESS EXCLUSIVE MODE', v_part);
                    IF NOT (SELECT relispartition FROM pg_catalog.pg_class WHERE oid = v_part) THEN
                        EXECUTE format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS metadata text', v_part);
                    END IF;
                END LOOP;
                EXECUTE format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS metadata text', v_table);
                PERFORM set_config('lock_timeout', v_lock_timeout, true);
            END
            $metadata$;

            """;
    }

    /// <summary>
    /// Creates the table of the scheduled messages, <c>scheduled_messages</c>, with its index, the same in both layouts. A
    /// migration of the library and <see cref="PostCreateSql"/> run it. An application whose own <c>DbContext</c> created its tables
    /// before puts it in a migration, because the EF model does not map the table. Safe to run again. It locks no other table.
    /// Contains no curly brackets, so <c>ExecuteSqlRaw</c> takes it as it is.
    /// </summary>
    /// <param name="schema">The schema of the library's tables (<c>AddOutboxSchema</c>). It must exist.</param>
    public static string ScheduledMessagesSql(string schema = "outbox") => OutboxSchemaName.In(ScheduledSql, OutboxSchemaName.Validate(schema));

    /// <summary>The statements that complete a schema EF created (migrations run it; run it after EnsureCreated). Idempotent.</summary>
    /// <param name="layout">The table layout of the outbox schema.</param>
    /// <param name="schema">The schema of the tables (<c>AddOutboxSchema</c>).</param>
    public static string PostCreateSql(OutboxStorageLayout layout, string schema = "outbox") =>
        OutboxSchemaName.In(FirstPostCreateSql(layout) + ScheduledSql, OutboxSchemaName.Validate(schema));

    /// <summary><see cref="PostCreateSql"/> as the first version had it, for the migrations of that version: what a released migration
    /// does must not change. A later migration creates the rest.</summary>
    internal static string FirstPostCreateSql(OutboxStorageLayout layout) => layout switch
    {
        OutboxStorageLayout.SingleTable => SingleSql,
        OutboxStorageLayout.Split => SplitSql,
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<string>(nameof(layout)),
    };

    /// <summary>
    /// The deployment script of the package (<c>sql/outbox.sql</c>, or <c>sql/outbox-split.sql</c> under Split) for
    /// <paramref name="schema"/>, to write to a file and run with psql. It creates the schema and every library table in it, and
    /// can run again. For the default schema it is the packed file itself, with its migration history in
    /// <c>"__EFMigrationsHistory"</c>. Every other schema has a history table of that name of its own, inside the schema.
    /// </summary>
    /// <param name="layout">The table layout to create.</param>
    /// <param name="schema">The schema of the tables (<c>AddOutboxSchema</c>).</param>
    public static string CreateSql(OutboxStorageLayout layout, string schema = "outbox")
    {
        OutboxSchemaName.Validate(schema);
        var name = layout switch
        {
            OutboxStorageLayout.SingleTable => "outbox.sql",
            OutboxStorageLayout.Split => "outbox-split.sql",
            _ => ThrowHelper.ThrowArgumentOutOfRangeException<string>(nameof(layout)),
        };
        // ! The project embeds both files.
        using var reader = new StreamReader(typeof(OutboxSchema).Assembly.GetManifestResourceStream(name)!);
        var script = reader.ReadToEnd();
        return schema == OutboxSchemaName.Default ? script
            : $"CREATE SCHEMA IF NOT EXISTS {schema};\n\n" + OutboxSchemaName.In(script, schema)
                .Replace("\"__EFMigrationsHistory\"", $"{schema}.\"__EFMigrationsHistory\"", StringComparison.Ordinal);
    }
}
