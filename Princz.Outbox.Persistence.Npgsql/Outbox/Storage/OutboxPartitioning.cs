using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Range partitioning of the outbox tables by id (the ULID/UUIDv7 time). Enabled by running <see cref="EnableSql"/> on a new
/// database; retention then drops whole partitions instead of deleting rows. Every instance that runs cleanup also creates and
/// retires partitions (inside <see cref="IOutboxRetention.PurgeAsync"/>), serialised by one advisory lock.
/// </summary>
/// <remarks>
/// A partition is dropped only when every row in it would already be deleted by retention. There is never a DEFAULT partition,
/// and partitioned tables have no foreign keys. Inserts fail with 23514 once <see cref="Interval"/> * <see cref="Ahead"/> passes
/// with no instance running cleanup. The application role must own the outbox tables and have CREATE on their schema.
/// </remarks>
public sealed record OutboxPartitioning
{
    /// <summary>1 day, 7 ahead, 48 partitions at most.</summary>
    public static readonly OutboxPartitioning Default = new();

    /// <summary>Width of one partition. Whole seconds, at least 1 s; 1 h or more in production. Default 1 day.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Intervals kept ready beyond now. At least 2. Default 7. Inserts fail (23514) once Interval * Ahead passes with no
    /// instance running cleanup.
    /// </summary>
    public int Ahead { get; init; } = 7;

    /// <summary>
    /// Upper bound on live partitions (estimated by the validator, checked at run time). Each claim locks every partition and
    /// its indexes. Default 48; not measured yet.
    /// </summary>
    public int MaxPartitions { get; init; } = 48;

    /// <summary>
    /// Client-side CommandTimeout of one DETACH ... CONCURRENTLY, and of each scan of a partition before its drop. Registration
    /// raises it to max(2 min, 2 * PublishBatchTimeout + BatchReadTimeout) when that is larger, and keeps a larger value.
    /// Positive and at most 4,294,967 s (about 49.7 days), the longest command timeout Npgsql takes; a store and registration
    /// refuse other values. The server's statement_timeout also ends a scan.
    /// </summary>
    public TimeSpan DetachTimeout { get; init; } = TimeSpan.FromMinutes(2);

    private int DetachSeconds => (int)Math.Ceiling(DetachTimeout.TotalSeconds);

    /// <summary>
    /// The largest DetachTimeout, in whole seconds: Npgsql arms CancellationTokenSource.CancelAfter with the command timeout,
    /// which takes at most uint.MaxValue - 1 ms (about 49.7 days).
    /// </summary>
    internal static readonly TimeSpan MaxDetachTimeout = TimeSpan.FromSeconds((uint.MaxValue - 1) / 1000);

    /// <summary>The transaction-scoped advisory lock ("OutboxPT") that serialises partition maintenance across instances, for the
    /// default schema. Another schema (<c>AddOutboxSchema</c>) has a number of its own, made from its name.</summary>
    public const long PartitionLockKey = 0x4F7574626F785054;

    /// <summary>
    /// CREATE OR REPLACE of the partitioning SQL functions (and <c>outbox.message_time</c> and <c>outbox.id_upper_bound</c>,
    /// which they use). Idempotent. Contains no '{' or '}'.
    /// </summary>
    public static readonly string FunctionsSql = OutboxSchema.FunctionsSql + """
        -- Partition bounds are outbox.id_upper_bound(t) of whole-step instants: a ULID/UUIDv7 created at time T satisfies
        -- id_upper_bound(T) <= id < id_upper_bound(T + 1 ms).

        -- The n-th uuid constant of a stored expression (pg_constraint.conbin), read from the node text alone: unlike
        -- pg_get_constraintdef it never opens the table, so it cannot fail on a table another session drops meanwhile.
        -- The node text is internal to PostgreSQL: a format this regex does not match raises instead of returning NULL,
        -- which would read as "no bound" and stop maintenance from creating partitions ahead.
        CREATE OR REPLACE FUNCTION outbox.uuid_constant(expr pg_node_tree, n integer) RETURNS uuid
        LANGUAGE plpgsql IMMUTABLE PARALLEL SAFE AS $fn$
        DECLARE v_id uuid;
        BEGIN
            SELECT string_agg(lpad(to_hex((b.v::integer + 256) % 256), 2, '0'), '' ORDER BY b.k)::uuid INTO v_id
            FROM regexp_matches(expr::text, ':consttype 2950 [^\[]*:constvalue 16 \[ ([-0-9 ]+) \]', 'g') WITH ORDINALITY AS m(bytes, i),
                 regexp_split_to_table(trim(m.bytes[1]), ' ') WITH ORDINALITY AS b(v, k)
            WHERE m.i = n;
            IF v_id IS NULL THEN
                RAISE EXCEPTION 'outbox: cannot read uuid constant % of a partition bounds constraint on PostgreSQL %', n, version()
                    USING HINT = 'The pg_node_tree text format changed; outbox.uuid_constant needs an update.';
            END IF;
            RETURN v_id;
        END
        $fn$;

        -- Every table of one parent: attached, pending detach, or standalone (detached, not dropped). Bounds come from the
        -- table's own "<name>_bounds" CHECK (id >= lo AND id < hi), created with it; nothing is parsed from names or neighbours.
        CREATE OR REPLACE FUNCTION outbox.partition_tables(parent regclass)
        RETURNS TABLE (part regclass, lo uuid, hi uuid, attached boolean, detach_pending boolean)
        LANGUAGE sql STABLE AS $fn$
            SELECT c.oid::regclass,
                   outbox.uuid_constant(k.conbin, 1),
                   outbox.uuid_constant(k.conbin, 2),
                   i.inhrelid IS NOT NULL,
                   coalesce(i.inhdetachpending, false)
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_constraint k ON k.conrelid = c.oid AND k.contype = 'c' AND k.conname = c.relname || '_bounds'
            LEFT JOIN pg_catalog.pg_inherits i ON i.inhrelid = c.oid AND i.inhparent = parent
            WHERE c.relnamespace = 'outbox'::regnamespace AND c.relkind = 'r'
              AND c.relname ~ ('^' || (SELECT p.relname FROM pg_catalog.pg_class p WHERE p.oid = parent) || '_p' || repeat('[0-9]', 14) || '$')
              AND (i.inhrelid IS NOT NULL OR NOT c.relispartition)
        $fn$;

        -- Creates contiguous partitions from the newest upper bound of any table of this parent (or, when there is none, from
        -- the bin containing p_now - step) until p_now + step * ahead. Bounds realign to a changed step: each new upper bound is
        -- the next step boundary. CREATE TABLE ... LIKE + own bounds CHECK + ATTACH (scanless). Never CREATE TABLE ... PARTITION OF.
        -- The caller must already hold SHARE UPDATE EXCLUSIVE on the parent.
        CREATE OR REPLACE FUNCTION outbox.create_partitions(parent regclass, step interval, p_now timestamptz, ahead integer)
        RETURNS integer LANGUAGE plpgsql SET lock_timeout = '2s' SET "TimeZone" = 'UTC' AS $fn$
        DECLARE
            v_origin constant timestamptz := timestamptz '2020-01-01 00:00:00+00';
            v_table  text := (SELECT relname FROM pg_catalog.pg_class WHERE oid = parent);
            v_until  timestamptz := p_now + step * ahead;
            v_lo     timestamptz;
            v_hi     timestamptz;
            v_part   text;
            v_made   integer := 0;
        BEGIN
            SELECT outbox.message_time(t.hi) INTO v_lo FROM outbox.partition_tables(parent) t ORDER BY t.hi DESC LIMIT 1;
            v_lo := coalesce(v_lo, date_bin(step, p_now - step, v_origin));
            WHILE v_lo < v_until LOOP
                v_hi   := date_bin(step, v_lo, v_origin) + step;
                v_part := v_table || '_p' || to_char(v_lo AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISS');
                -- LIKE copies no storage parameters (a partitioned parent has none), so each partition gets its table's here.
                EXECUTE format('CREATE TABLE outbox.%I (LIKE %s INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING STORAGE INCLUDING COMPRESSION, '
                               'CONSTRAINT %I CHECK (id >= %L::uuid AND id < %L::uuid)) WITH (%s)',
                               v_part, parent, v_part || '_bounds', outbox.id_upper_bound(v_lo), outbox.id_upper_bound(v_hi),
                               CASE WHEN v_table = 'outbox_message_records' THEN 'RECORDS_STORAGE' ELSE 'CHURN_STORAGE' END);
                EXECUTE format('ALTER TABLE %s ATTACH PARTITION outbox.%I FOR VALUES FROM (%L) TO (%L)',
                               parent, v_part, outbox.id_upper_bound(v_lo), outbox.id_upper_bound(v_hi));
                v_lo   := v_hi;
                v_made := v_made + 1;
            END LOOP;
            RETURN v_made;
        END
        $fn$;

        -- True when every row of the table is one PurgeProcessed/PurgeFailed would delete now. The lane and dead-letter EXISTS use
        -- their partial indexes; the processed one has no index (REVISION 6) and reads the candidate partition's heap.
        -- ponytail: reads the whole partition, twice for each dropped one. An id range cannot replace it, because a row can be
        -- processed long after its id. If the cost shows, use a BRIN index on processed_on_utc.
        CREATE OR REPLACE FUNCTION outbox.partition_guard(part regclass, processed_before timestamptz, failed_before timestamptz)
        RETURNS boolean LANGUAGE plpgsql STABLE AS $fn$
        DECLARE v_live boolean; v_name text;
        BEGIN
            -- The query is built from the relation's current name, not from part's text: a regclass whose table another
            -- instance dropped meanwhile prints as its bare OID, which made the query a syntax error (42601). A missing
            -- table raises 42P01 here, and a drop after this lookup makes EXECUTE raise 42P01 too; the caller reads both
            -- as "dropped meanwhile".
            SELECT format('%I.%I', n.nspname, c.relname) INTO v_name
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE c.oid = part;
            IF v_name IS NULL THEN
                RAISE EXCEPTION 'outbox: relation with OID % does not exist', part::oid USING ERRCODE = '42P01';
            END IF;
            EXECUTE format($q$SELECT EXISTS (SELECT 1 FROM %1$s WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL)
                OR EXISTS (SELECT 1 FROM %1$s WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL)
                OR EXISTS (SELECT 1 FROM %1$s WHERE processed_on_utc >= $1)
                OR EXISTS (SELECT 1 FROM %1$s WHERE failed_permanently_on_utc >= $2)$q$, v_name)
            INTO v_live USING processed_before, failed_before;
            RETURN NOT v_live;
        END
        $fn$;

        -- Re-attaches a standalone table with the bounds of its own CHECK (implies the bound: no scan).
        CREATE OR REPLACE FUNCTION outbox.attach_standalone(parent regclass, part regclass)
        RETURNS void LANGUAGE plpgsql SET lock_timeout = '2s' AS $fn$
        DECLARE v_lo uuid; v_hi uuid;
        BEGIN
            SELECT t.lo, t.hi INTO v_lo, v_hi FROM outbox.partition_tables(parent) t WHERE t.part = attach_standalone.part AND NOT t.attached;
            IF v_lo IS NULL THEN
                RAISE EXCEPTION 'outbox: % is not a standalone partition of % with a bounds constraint', part, parent USING ERRCODE = '55000';
            END IF;
            EXECUTE format('ALTER TABLE %s ATTACH PARTITION %s FOR VALUES FROM (%L) TO (%L)', parent, part, v_lo, v_hi);
        END
        $fn$;

        -- Resolves one suffix after its detaches: drops or re-attaches whatever is standalone. guard_parent = outbox_messages
        -- (SingleTable) or outbox_message_state (Split); other_parent = NULL or outbox_message_records. Caller: own transaction,
        -- after the advisory try-lock and LOCK TABLE ONLY <parents> IN SHARE UPDATE EXCLUSIVE MODE. Returns dropped|reattached|skipped.
        CREATE OR REPLACE FUNCTION outbox.finish_partition(guard_parent regclass, other_parent regclass, suffix text,
            processed_before timestamptz, failed_before timestamptz)
        RETURNS text LANGUAGE plpgsql SET lock_timeout = '2s' AS $fn$
        DECLARE
            v_g regclass := to_regclass(format('outbox.%I', (SELECT relname FROM pg_catalog.pg_class WHERE oid = guard_parent) || '_p' || suffix));
            v_o regclass := CASE WHEN other_parent IS NOT NULL THEN
                to_regclass(format('outbox.%I', (SELECT relname FROM pg_catalog.pg_class WHERE oid = other_parent) || '_p' || suffix)) END;
            v_g_free boolean := v_g IS NOT NULL AND NOT (SELECT relispartition FROM pg_catalog.pg_class WHERE oid = v_g);
            v_o_free boolean := v_o IS NOT NULL AND NOT (SELECT relispartition FROM pg_catalog.pg_class WHERE oid = v_o);
        BEGIN
            IF v_g IS NOT NULL AND NOT v_g_free THEN
                IF v_o_free THEN PERFORM outbox.attach_standalone(other_parent, v_o); RETURN 'reattached'; END IF;
                RETURN 'skipped';
            END IF;
            IF v_g_free AND NOT outbox.partition_guard(v_g, processed_before, failed_before) THEN
                PERFORM outbox.attach_standalone(guard_parent, v_g);
                IF v_o_free THEN PERFORM outbox.attach_standalone(other_parent, v_o); END IF;
                RETURN 'reattached';
            END IF;
            IF v_g_free THEN EXECUTE format('DROP TABLE %s', v_g); END IF;
            IF v_o_free THEN EXECUTE format('DROP TABLE %s', v_o); END IF;
            RETURN CASE WHEN v_g_free OR v_o_free THEN 'dropped' ELSE 'skipped' END;
        END
        $fn$;
        """.Replace("RECORDS_STORAGE", OutboxSchema.RecordsStorageSql, StringComparison.Ordinal)
           .Replace("CHURN_STORAGE", OutboxSchema.ChurnStorageSql, StringComparison.Ordinal);

    /// <summary><see cref="FunctionsSql"/> for the tables of another schema (<c>AddOutboxSchema</c>).</summary>
    public static string FunctionsSqlFor(string schema) => OutboxSchemaName.In(FunctionsSql, OutboxSchemaName.Validate(schema));

    /// <summary>
    /// <see cref="FunctionsSql"/> plus a DO block that turns the layout's (empty) outbox tables into partitioned tables and
    /// creates partitions from one Interval before now to Interval * <paramref name="ahead"/> after it. The primary keys
    /// (fillfactor 100, which ATTACH copies to each partition's index) and indexes are recreated with the migration's names and
    /// definitions (read from the catalog); every partition gets its table's storage parameters (<see cref="OutboxSchema"/>).
    /// A no-op when already partitioned; raises 55000 when any outbox row exists. Contains no '{' or '}'.
    /// </summary>
    /// <param name="layout">The layout the database was created with.</param>
    /// <param name="interval">Partition width, whole seconds, at least 1 s. Default 1 day.</param>
    /// <param name="ahead">Intervals created beyond now, at least 2.</param>
    /// <param name="schema">The schema of the tables (<c>AddOutboxSchema</c>).</param>
    public static string EnableSql(OutboxStorageLayout layout, TimeSpan? interval = null, int ahead = 7, string schema = "outbox")
    {
        var step = interval ?? TimeSpan.FromDays(1);
        ValidateShape(step, ahead);
        OutboxSchemaName.Validate(schema);
        var tables = OutboxLayoutSql.For(layout).Tables; // insert order: records before state
        var q = new StringBuilder(FunctionsSql);
        q.Append("DO $enable$\nDECLARE\n    v_defs text[];\n    v_def text;\nBEGIN\n");
        q.Append("    IF (SELECT relkind FROM pg_catalog.pg_class WHERE oid = 'outbox.").Append(tables[0])
            .Append("'::regclass) = 'p' THEN RETURN; END IF;\n");
        q.Append("    LOCK TABLE ").AppendJoin(", ", tables.Select(static t => "outbox." + t)).Append(" IN ACCESS EXCLUSIVE MODE;\n");
        foreach (var t in tables)
        {
            q.Append("    IF EXISTS (SELECT 1 FROM outbox.").Append(t).Append(") THEN\n")
             .Append("        RAISE EXCEPTION 'outbox: partitioning is enabled only on a new, empty database' USING ERRCODE = '55000';\n")
             .Append("    END IF;\n");
        }
        // Every non-PK index, as the migration (or EnsureCreated) made it; its text names the parent, which is recreated below.
        q.Append("    SELECT array_agg(pg_get_indexdef(x.indexrelid) ORDER BY x.indexrelid) INTO v_defs FROM pg_catalog.pg_index x\n")
         .Append("    WHERE x.indrelid IN (").AppendJoin(", ", tables.Select(static t => $"'outbox.{t}'::regclass")).Append(") AND NOT x.indisprimary;\n");
        foreach (var t in tables)
            q.Append("    ALTER TABLE outbox.").Append(t).Append(" RENAME TO ").Append(t).Append("_plain;\n");
        foreach (var t in tables)
        {
            q.Append("    CREATE TABLE outbox.").Append(t).Append(" (LIKE outbox.").Append(t)
             .Append("_plain INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING STORAGE INCLUDING COMPRESSION) PARTITION BY RANGE (id);\n");
        }
        // State first (insert order reversed). The outbox tables have no foreign keys.
        for (var i = tables.Length - 1; i >= 0; i--)
            q.Append("    DROP TABLE outbox.").Append(tables[i]).Append("_plain;\n");
        foreach (var t in tables)
            q.Append("    ALTER TABLE outbox.").Append(t).Append(" ADD CONSTRAINT \"PK_").Append(t).Append("\" PRIMARY KEY (id) WITH (fillfactor = 100);\n");
        q.Append("    FOREACH v_def IN ARRAY coalesce(v_defs, ARRAY[]::text[]) LOOP EXECUTE v_def; END LOOP;\n");
        foreach (var t in tables)
        {
            q.Append("    PERFORM outbox.create_partitions('outbox.").Append(t).Append("', interval '")
             .Append(((long)step.TotalSeconds).ToString(CultureInfo.InvariantCulture)).Append(" seconds', now(), ")
             .Append(ahead.ToString(CultureInfo.InvariantCulture)).Append(");\n");
        }

        q.Append("END\n$enable$;\n");
        return OutboxSchemaName.In(q.ToString(), schema);
    }

    private static void ValidateShape(TimeSpan interval, int ahead)
    {
        if (interval < TimeSpan.FromSeconds(1) || interval.Ticks % TimeSpan.TicksPerSecond != 0)
            ThrowHelper.ThrowArgumentOutOfRangeException(nameof(interval), interval, "The partition interval must be whole seconds, at least 1 s.");
        if (ahead < MinAhead) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(ahead), ahead, "At least 2 intervals must be kept ahead.");
    }

    // A claim can publish its batch and then republish interrupted messages alone, each within PublishBatchTimeout.
    private const int PublishPasses = 2;
    // Partitions must outlast the cleanup that is due and the one after it.
    private const int CleanupsAhead = 2;

    /// <summary>
    /// This value with <see cref="DetachTimeout"/> raised to what the dispatch timeouts need, as registration builds it; a larger
    /// value is kept.
    /// </summary>
    internal OutboxPartitioning WithDetachTimeout(OutboxOptions options)
    {
        // Int128: a PublishBatchTimeout too large for TimeSpan arithmetic gives the largest TimeSpan, which the validator refuses.
        var needed = (Int128)PublishPasses * options.PublishBatchTimeout.Ticks + options.BatchReadTimeout.Ticks;
        var ticks = Int128.Max(Int128.Max(DetachTimeout.Ticks, TimeSpan.FromMinutes(2).Ticks), needed);
        return this with { DetachTimeout = TimeSpan.FromTicks((long)Int128.Min(ticks, long.MaxValue)) };
    }

    /// <summary>Why Npgsql cannot take <paramref name="detachTimeout"/> as a command timeout; null when it can.</summary>
    internal static string? DetachTimeoutProblem(TimeSpan detachTimeout) =>
        detachTimeout > TimeSpan.Zero && detachTimeout <= MaxDetachTimeout ? null
            : $"{nameof(DetachTimeout)} ({detachTimeout}) must be positive and at most {MaxDetachTimeout} ({MaxDetachTimeout.TotalSeconds:0} s), " +
              "the longest command timeout Npgsql takes.";

    /// <summary>The partition validator's rules; null when they hold.</summary>
    internal static string? Validate(OutboxPartitioning p, OutboxOptions o)
    {
        if (p.Interval < TimeSpan.FromSeconds(1) || p.Interval.Ticks % TimeSpan.TicksPerSecond != 0)
            return $"{nameof(Interval)} must be whole seconds, at least 1 s.";
        if (p.Ahead < MinAhead) return $"{nameof(Ahead)} must be at least 2.";
        if (p.Interval * p.Ahead < o.MaxIdClockSkew + CleanupsAhead * o.CleanupInterval)
        {
            return $"{nameof(Interval)} * {nameof(Ahead)} must be at least {nameof(OutboxOptions.MaxIdClockSkew)} + 2 × {nameof(OutboxOptions.CleanupInterval)} " +
                   $"({o.MaxIdClockSkew + CleanupsAhead * o.CleanupInterval}), or inserts can run past the newest partition between two cleanups.";
        }

        if (o.MaxIdAge is not { } age || age <= TimeSpan.Zero) return $"{nameof(OutboxOptions.MaxIdAge)} must be set and positive.";
        if (age + o.MaxIdClockSkew > o.ProcessedRetentionDuration)
        {
            return $"{nameof(OutboxOptions.MaxIdAge)} + {nameof(OutboxOptions.MaxIdClockSkew)} must not exceed " +
                   $"{nameof(OutboxOptions.ProcessedRetentionDuration)}, or an accepted id could land in a partition old enough to be retired.";
        }

        var estimate = (long)Math.Ceiling(o.ProcessedRetentionDuration / p.Interval) + p.Ahead + 1;
        if (estimate > p.MaxPartitions)
        {
            return $"About {estimate} partitions would be live (ceil(ProcessedRetentionDuration / Interval) + Ahead + 1), more than " +
                   $"{nameof(MaxPartitions)} ({p.MaxPartitions}). Widen the Interval.";
        }

        if (DetachTimeoutProblem(p.DetachTimeout) is { } problem) return problem;
        if (p.DetachTimeout <= o.PublishBatchTimeout + o.BatchReadTimeout)
            return $"{nameof(DetachTimeout)} must exceed {nameof(OutboxOptions.PublishBatchTimeout)} + {nameof(OutboxOptions.BatchReadTimeout)}.";
        return null;
    }

    // ---- maintenance (internal; runs inside NpgsqlOutboxStore.PurgeAsync on one connection) ----

    internal enum Mode : byte { Unknown = 0, Plain = 1, Partitioned = 2 }

    internal readonly record struct Detection(bool Partitioned, bool Half, bool HasDefault);

    internal static async ValueTask<Detection> DetectAsync(NpgsqlConnection connection, OutboxLayoutSql sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql.In("""
            SELECT coalesce(bool_and(c.relkind = 'p'), false), coalesce(bool_or(c.relkind = 'p'), false),
                   EXISTS (SELECT 1 FROM pg_catalog.pg_partitioned_table p
                           WHERE p.partrelid = ANY(array_agg(c.oid)) AND p.partdefid <> 0)
            FROM pg_catalog.pg_class c
            WHERE c.oid IN (SELECT to_regclass('outbox.' || t) FROM unnest($1::text[]) t)
            """), connection)
        {
            Parameters = { new NpgsqlParameter<string[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, TypedValue = sql.Tables } },
        };
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        bool all = reader.GetBoolean(0), any = reader.GetBoolean(1);
        const int HasDefaultPartitionColumn = 2;
        return new Detection(all, any && !all, reader.GetBoolean(HasDefaultPartitionColumn));
    }

    /// <summary>The table whose rows decide whether a partition may go: outbox_messages, or the Split state table.</summary>
    internal static string GuardTable(OutboxLayoutSql sql) => sql.Tables[^1];

    /// <summary>The Split records table, or null.</summary>
    internal static string? OtherTable(OutboxLayoutSql sql) => sql.Tables.Length > 1 ? sql.Tables[0] : null;

    private const int MinAhead = 2;
    // Partition names end in yyyyMMddHHmmss, which is how outbox.partition_tables prints them.
    private const int SuffixLength = 14;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    internal readonly record struct Maintained(int Created, int Dropped, Guid PurgeBound);

    private enum State : byte { Missing, Attached, Pending, Standalone }

    private sealed class Pair
    {
        public State Guard, Other;
        public Guid GuardLo, GuardHi, OtherHi;
    }

    /// <summary>Ensure, headroom, retire expired partitions, and the bound of the row purge that follows (4.5, 4.6).</summary>
    internal static async ValueTask<Maintained> MaintainAsync(NpgsqlConnection connection, OutboxLayoutSql sql, OutboxPartitioning p,
        DateTime now, DateTime processedBefore, DateTime failedBefore, ILogger logger, CancellationToken ct)
    {
        var created = await EnsureAsync(connection, sql, p, now, logger, ct) ?? 0;
        await ReopenAsync(connection, ct);
        await ReportHeadroomAsync(connection, sql, p, now, logger, ct);

        var guard = GuardTable(sql);
        var other = OtherTable(sql);
        var pairs = await CatalogAsync(async () =>
        {
            var found = new SortedDictionary<string, Pair>(StringComparer.Ordinal);
            await ListAsync(connection, sql, guard, found, isGuard: true, ct);
            if (other is not null) await ListAsync(connection, sql, other, found, isGuard: false, ct);
            return found;
        });

        var attached = pairs.Values.Count(static x => x.Guard == State.Attached);
        if (attached > p.MaxPartitions)
        {
            OutboxLogger.LogPartitionCountHigh(logger, attached, p.MaxPartitions, string.Join(", ", pairs
                .Where(x => x.Value.Guard == State.Attached && Expired(x.Value.GuardHi, processedBefore))
                .Select(x => guard + "_p" + x.Key)));
        }

        var dropped = 0;
        foreach (var (suffix, pair) in pairs)
        {
            await ReopenAsync(connection, ct);
            var candidate = pair.Guard is State.Pending or State.Standalone || pair.Other is State.Pending or State.Standalone
                || (pair.Guard == State.Attached && Expired(pair.GuardHi, processedBefore))
                || (pair.Guard == State.Missing && pair.Other == State.Attached && Expired(pair.OtherHi, processedBefore));
            if (!candidate) continue;

            // 1. A pending detach (a cancelled or timed-out DETACH CONCURRENTLY) is finalized first.
            if (pair.Guard == State.Pending)
            {
                if (!await InPrologueAsync(connection, sql, $"ALTER TABLE {sql.Prefix}{guard} DETACH PARTITION {sql.Prefix}{guard}_p{suffix} FINALIZE",
                        null, "finalize", $"{guard}_p{suffix}", logger, ct))
                {
                    continue;
                }

                pair.Guard = State.Standalone;
            }
            if (pair.Other == State.Pending)
            {
                if (!await InPrologueAsync(connection, sql, $"ALTER TABLE {sql.Prefix}{other} DETACH PARTITION {sql.Prefix}{other}_p{suffix} FINALIZE",
                        null, "finalize", $"{other}_p{suffix}", logger, ct))
                {
                    continue;
                }

                pair.Other = State.Standalone;
            }
            // 2. The guard table goes only once it is past retention and holds nothing retention would keep.
            if (pair.Guard == State.Attached)
            {
                if (!Expired(pair.GuardHi, processedBefore) || !await GuardAsync(connection, sql, $"{guard}_p{suffix}", p, processedBefore, failedBefore, logger, ct))
#pragma warning disable S907 // One forward jump to the shared last step; a flag through three branches would say less.
                    goto finish;
#pragma warning restore S907
                if (!await DetachAsync(connection, sql, guard, suffix, p, logger, ct)) continue;
                pair.Guard = State.Standalone;
            }
            // 3. Split: the records twin follows once its state twin is standalone or gone.
            if (other is not null && pair.Other == State.Attached && pair.Guard is State.Standalone or State.Missing
                && await DetachAsync(connection, sql, other, suffix, p, logger, ct))
            {
                pair.Other = State.Standalone;
            }

        finish:
            // 4. Resolve what is standalone, without another look at its upper bound. The guard table is dropped when it still
            // holds nothing retention would keep, else re-attached. A records partition is dropped with its state twin or when
            // that is gone, and re-attached when the twin is attached.
            if (pair.Guard is State.Attached && pair.Other is not State.Standalone) continue;
            // A late cancel in step 3 closes the connection too.
            await ReopenAsync(connection, ct);
            if (await FinishAsync(connection, sql, suffix, p, processedBefore, failedBefore, logger, ct) is { } result)
            {
                if (result == "dropped") dropped++;
                if (result == "reattached")
                {
                    if (pair.Guard == State.Standalone) pair.Guard = State.Attached;
                    if (pair.Other == State.Standalone) pair.Other = State.Attached;
                }
                else
                {
                    if (pair.Guard == State.Standalone) pair.Guard = State.Missing;
                    if (pair.Other == State.Standalone) pair.Other = State.Missing;
                }
            }
        }
        await ReopenAsync(connection, ct);

        // The row purge deletes only inside expired partitions that stay attached (their stragglers): never in a partition that
        // is younger, which goes whole once it qualifies.
        Guid bound = Guid.Empty, lowest = Guid.Empty;
        var any = false;
        foreach (var pair in pairs.Values)
        {
            if (pair.Guard != State.Attached) continue;
            if (!any) { lowest = pair.GuardLo; any = true; }
            if (Expired(pair.GuardHi, processedBefore)) bound = pair.GuardHi;
        }
        return new Maintained(created, dropped, bound == Guid.Empty ? lowest : bound);
    }

    /// <summary>
    /// Runs a catalog read again when another instance dropped a table it was looking at (42P01). Every attempt takes a new
    /// snapshot. partition_tables itself reads only catalog rows, never the tables, so a concurrent DROP cannot fail it.
    /// </summary>
    private static async ValueTask<T> CatalogAsync<T>(Func<ValueTask<T>> read)
    {
        const int Attempts = 5;
        for (var attempt = 1; attempt < Attempts; attempt++)
        {
            try { return await read(); }
            catch (PostgresException e) when (e.SqlState is "42P01") { }
        }
        return await read();
    }

    // After a client timeout Npgsql waits CancellationTimeout (2 s by default) for the server to answer the cancel, and closes
    // the connection when it does not. The step was skipped; the next steps need the connection open.
    private static async ValueTask ReopenAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        if (connection.State != ConnectionState.Open) await connection.OpenAsync(ct);
    }

    private static bool Expired(Guid hi, DateTime processedBefore) =>
        OutboxMessageIds.GetTimestamp(hi).UtcDateTime <= processedBefore;

    private static async ValueTask ListAsync(NpgsqlConnection connection, OutboxLayoutSql sql, string table,
        SortedDictionary<string, Pair> pairs, bool isGuard, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT right(t.part::text, 14), t.lo, t.hi, t.attached, t.detach_pending FROM {sql.Prefix}partition_tables($1::regclass) t", connection)
        {
            Parameters = { new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = sql.Prefix + table } },
        };
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            const int Lo = 1, Hi = 2, Attached = 3, DetachPending = 4;
            var suffix = reader.GetString(0);
            if (suffix.Length != SuffixLength || suffix.AsSpan().ContainsAnyExceptInRange('0', '9')) continue; // dropped meanwhile: its name printed as an oid
            if (!pairs.TryGetValue(suffix, out var pair)) pairs[suffix] = pair = new Pair();
            var state = reader.GetBoolean(DetachPending) ? State.Pending : reader.GetBoolean(Attached) ? State.Attached : State.Standalone;
            if (isGuard) { pair.Guard = state; pair.GuardLo = reader.GetGuid(Lo); pair.GuardHi = reader.GetGuid(Hi); }
            else { pair.Other = state; pair.OtherHi = reader.GetGuid(Hi); }
        }
    }

    /// <summary>Creates partitions up to now + Ahead in one prologue transaction; null when the step was skipped.</summary>
    internal static async ValueTask<int?> EnsureAsync(NpgsqlConnection connection, OutboxLayoutSql sql, OutboxPartitioning p,
        DateTime now, ILogger logger, CancellationToken ct)
    {
        var created = 0;
        var ran = await InPrologueAsync(connection, sql, null, async (c, tx) =>
        {
            foreach (var table in sql.Tables) // records, then state: identical bounds by construction
            {
                await using var command = new NpgsqlCommand($"SELECT {sql.Prefix}create_partitions($1::regclass, $2, $3, $4)", c, tx)
                {
                    Parameters =
                    {
                        new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = sql.Prefix + table },
                        new NpgsqlParameter<TimeSpan> { NpgsqlDbType = NpgsqlDbType.Interval, TypedValue = p.Interval },
                        new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = DateTime.SpecifyKind(now, DateTimeKind.Utc) },
                        new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = p.Ahead },
                    },
                };
                // ! The function returns one row with its count.
                created += (int)(await command.ExecuteScalarAsync(ct))!;
            }
        }, "ensure", GuardTable(sql), logger, ct);
        return ran ? created : null;
    }

    /// <summary>The upper bound of the newest attached guard partition, as a time; null when there is none.</summary>
    internal static ValueTask<DateTime?> NewestBoundAsync(NpgsqlConnection connection, OutboxLayoutSql sql, CancellationToken ct) =>
        CatalogAsync(() => ReadNewestBoundAsync(connection, sql, ct));

    private static async ValueTask<DateTime?> ReadNewestBoundAsync(NpgsqlConnection connection, OutboxLayoutSql sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT t.hi FROM {sql.Prefix}partition_tables($1::regclass) t WHERE t.attached AND NOT t.detach_pending ORDER BY t.hi DESC LIMIT 1",
            connection)
        {
            Parameters = { new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = sql.Prefix + GuardTable(sql) } },
        };
        return await command.ExecuteScalarAsync(ct) is Guid hi ? OutboxMessageIds.GetTimestamp(hi).UtcDateTime : null;
    }

    private static async ValueTask ReportHeadroomAsync(NpgsqlConnection connection, OutboxLayoutSql sql, OutboxPartitioning p,
        DateTime now, ILogger logger, CancellationToken ct)
    {
        var newest = await NewestBoundAsync(connection, sql, ct);
        var headroom = (newest ?? now) - now;
        OutboxInstrumentation.PartitionHeadroomSeconds = headroom.TotalSeconds;
        if (headroom < p.Interval) OutboxLogger.LogPartitionHeadroomLow(logger, headroom, p.Interval, newest ?? now);
    }

    /// <summary>
    /// The guard reads the whole partition, so it gets the DETACH limit, not the connection's 30 s. A timeout (a warning) or
    /// another tolerated failure skips the drop of this partition only. It stays attached, so the row purge deletes its expired
    /// rows meanwhile.
    /// </summary>
    private static async ValueTask<bool> GuardAsync(NpgsqlConnection connection, OutboxLayoutSql sql, string partition,
        OutboxPartitioning p, DateTime processedBefore, DateTime failedBefore, ILogger logger, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT {sql.Prefix}partition_guard($1::regclass, $2, $3)", connection)
        {
            CommandTimeout = p.DetachSeconds,
            Parameters =
            {
                new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = sql.Prefix + partition },
                new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = processedBefore },
                new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = failedBefore },
            },
        };
        try
        {
            // ! The statement returns one row with a boolean.
            return (bool)(await command.ExecuteScalarAsync(ct))!;
        }
        // XX000 is PostgreSQL's generic internal error; only its "could not open relation with OID" form means a concurrent
        // drop, so any other internal error surfaces instead of being taken for one.
        catch (PostgresException e) when (e.SqlState is "42P01"
            || (e.SqlState is "XX000" && e.MessageText.StartsWith("could not open relation", StringComparison.Ordinal)))
        {
            return false; // another instance detached and dropped it meanwhile
        }
        catch (Exception e) when (Tolerated(e, ct) is { } reason)
        {
            LogSkipped(logger, "guard", partition, e, reason, p.DetachTimeout);
            return false;
        }
    }

    /// <summary>
    /// DETACH ... CONCURRENTLY: autocommit, one unprepared statement on its own (never in a transaction or batch), bounded by a
    /// client-side timeout (no SET, which would leak through PgBouncer). It never blocks DML; a timeout or cancel leaves the
    /// partition pending, and the next cycle finalizes it.
    /// </summary>
    private static async ValueTask<bool> DetachAsync(NpgsqlConnection connection, OutboxLayoutSql sql, string table, string suffix,
        OutboxPartitioning p, ILogger logger, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"ALTER TABLE {sql.Prefix}{table} DETACH PARTITION {sql.Prefix}{table}_p{suffix} CONCURRENTLY",
            connection)
        {
            CommandTimeout = p.DetachSeconds,
        };
        try
        {
            await command.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (Exception e) when (Tolerated(e, ct) is { } reason)
        {
            var partition = $"{table}_p{suffix}";
            LogSkipped(logger, "detach", partition, e, reason, limit: null);
            return false;
        }
    }

    private static async ValueTask<string?> FinishAsync(NpgsqlConnection connection, OutboxLayoutSql sql, string suffix, OutboxPartitioning p,
        DateTime processedBefore, DateTime failedBefore, ILogger logger, CancellationToken ct)
    {
        string? result = null;
        var other = OtherTable(sql);
        await InPrologueAsync(connection, sql, null, async (c, tx) =>
        {
            await using var command = new NpgsqlCommand(
                $"SELECT {sql.Prefix}finish_partition($1::regclass, $2::regclass, $3, $4, $5)", c, tx)
            {
                CommandTimeout = p.DetachSeconds, // it runs the guard's scan again
                Parameters =
                {
                    new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = sql.Prefix + GuardTable(sql) },
                    new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = other is null ? DBNull.Value : sql.Prefix + other },
                    new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = suffix },
                    new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = processedBefore },
                    new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = failedBefore },
                },
            };
            result = (string?)await command.ExecuteScalarAsync(ct);
        }, "finish", other is null ? $"{GuardTable(sql)}_p{suffix}" : $"{GuardTable(sql)}_p{suffix} or {other}_p{suffix}", logger, ct,
            p.DetachTimeout);
        return result;
    }

    /// <summary>
    /// One maintenance transaction: lock_timeout 2 s, the advisory try-lock (skip when another instance holds it), then
    /// LOCK TABLE ONLY on the parents in SHARE UPDATE EXCLUSIVE mode (records before state), which serialises this step against
    /// DETACH CONCURRENTLY and FINALIZE and turns their waits into a 2 s 55P03 skip. ONLY keeps the lock off the partitions,
    /// so it never conflicts with autovacuum. Tolerated failures roll back and return false. <paramref name="limit"/> is the
    /// body's CommandTimeout when it scans a partition.
    /// </summary>
    private static async ValueTask<bool> InPrologueAsync(NpgsqlConnection connection, OutboxLayoutSql sql, string? statement,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? body, string step, string target, ILogger logger, CancellationToken ct,
        TimeSpan? limit = null)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            await using (var prologue = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", connection, transaction))
                await prologue.ExecuteNonQueryAsync(ct);
            await using (var tryLock = new NpgsqlCommand($"SELECT pg_try_advisory_xact_lock({OutboxSchemaName.PartitionLockKey(sql.Schema)})", connection, transaction))
            {
                // ! pg_try_advisory_xact_lock returns one boolean.
                if (!(bool)(await tryLock.ExecuteScalarAsync(ct))!)
                {
                    OutboxLogger.LogPartitionStepSkipped(logger, step, target, "another instance holds the maintenance lock");
                    return false;
                }
            }
            await using (var lockTables = new NpgsqlCommand(
                $"LOCK TABLE ONLY {string.Join(", ", sql.Tables.Select(t => sql.Prefix + t))} IN SHARE UPDATE EXCLUSIVE MODE",
                connection, transaction))
            {
                await lockTables.ExecuteNonQueryAsync(ct);
            }

            if (statement is not null)
            {
                await using var command = new NpgsqlCommand(statement, connection, transaction);
                await command.ExecuteNonQueryAsync(ct);
            }
            if (body is not null) await body(connection, transaction);
            await transaction.CommitAsync(ct);
            return true;
        }
        catch (Exception e) when (Tolerated(e, ct) is { } reason)
        {
            LogSkipped(logger, step, target, e, reason, limit);
            return false;
        }
    }

    // Most skips resolve themselves in a later cleanup and stay at Debug. A table that cannot be attached again does not, and a
    // scan past its limit, the client's or the server's, repeats while the partition is that large.
    // A 42804 from an ATTACH names the table through the statement in its context; the finish step attaches either twin.
    private static void LogSkipped(ILogger logger, string step, string partition, Exception e, string reason, TimeSpan? limit)
    {
        if (reason == "42804" && e is PostgresException pg)
        {
            var attached = pg.Where is { } where ? Regex.Match(where, AttachedPartition) : null;
            OutboxLogger.LogPartitionColumnMissing(logger, attached is { Success: true } ? attached.Groups[1].Value : partition, step,
                pg.MessageText);
        }
        else if (reason == ClientTimeout && limit is { } l) OutboxLogger.LogPartitionScanTimedOut(logger, step, partition, l);
        // 57014 without a cancel by the caller (Tolerated) ended a scan on the server: statement_timeout, or pg_cancel_backend.
        else if (reason == "57014" && limit is not null && e is PostgresException canceled)
        {
            OutboxLogger.LogPartitionScanCanceled(logger, step, partition, canceled.MessageText);
        }
        else OutboxLogger.LogPartitionStepSkipped(logger, step, partition, reason);
    }

    private const string ClientTimeout = "client timeout";
    // With the schema on the search_path PostgreSQL prints the table without it.
    private const string AttachedPartition = @"ATTACH PARTITION (?:\w+\.)?(\w+)";

    /// <summary>
    /// The SqlStates (and the client timeout) a maintenance step skips on: 55P03 lock_not_available, 55000 already pending or
    /// another detach in progress, 42P01 not a partition or already gone, 57014 canceled, 40P01 deadlock (FINALIZE against an
    /// old REPEATABLE READ reader), 42804 a detached table without a column added to the parent later (it cannot be attached
    /// again, and on PostgreSQL 18 its FINALIZE fails too; logged as a warning). Anything else propagates to the cleanup service,
    /// which logs it and retries next cycle.
    /// </summary>
    internal static string? Tolerated(Exception e, CancellationToken ct) => e switch
    {
        PostgresException { SqlState: "55P03" or "55000" or "42P01" or "40P01" or "42804" } pg => pg.SqlState,
        PostgresException { SqlState: "57014" } pg when !ct.IsCancellationRequested => pg.SqlState,
        NpgsqlException { InnerException: TimeoutException } when !ct.IsCancellationRequested => ClientTimeout,
        _ => null,
    };
}

/// <summary>The rules of <see cref="OutboxPartitioning"/> against <see cref="OutboxOptions"/> (registered by AddOutboxPartitioning).</summary>
internal sealed class OutboxPartitioningValidator(OutboxPartitioningMarker marker) : IValidateOptions<OutboxOptions>
{
    public ValidateOptionsResult Validate(string? name, OutboxOptions options) =>
        OutboxPartitioning.Validate(marker.Value.WithDetachTimeout(options), options) is { } failure
            ? ValidateOptionsResult.Fail(failure)
            : ValidateOptionsResult.Success;
}

/// <summary>Registered by AddOutboxPartitioning: the value the registered stores maintain partitions with.</summary>
internal sealed record OutboxPartitioningMarker(OutboxPartitioning Value);
