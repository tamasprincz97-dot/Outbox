using CommunityToolkit.Diagnostics;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// The part of the outbox schema EF cannot express in the model: the SQL functions, primary-key fillfactor 100, and under
/// Split the fresh index on <c>(id)</c>, the state table's autovacuum parameters and the removal of EF's linking foreign key. Each
/// migration set runs it as its last (hand-written) migration. A database made by <c>EnsureCreated</c> must run
/// <see cref="PostCreateSql"/> once afterwards, or it keeps EF's foreign key and lacks the Split fresh index. Idempotent.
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

    private static readonly string SingleSql = FunctionsSql +
        "ALTER INDEX outbox.\"PK_outbox_messages\" SET (fillfactor = 100);\n";

    private static readonly string SplitSql = FunctionsSql + $"""
        ALTER TABLE outbox.outbox_message_state DROP CONSTRAINT IF EXISTS "FK_outbox_message_state_outbox_message_records_id";
        CREATE INDEX IF NOT EXISTS "IX_outbox_message_state_fresh" ON outbox.outbox_message_state (id) WHERE {FreshFilter};
        ALTER TABLE outbox.outbox_message_state SET ({ChurnStorageSql});
        ALTER INDEX outbox."PK_outbox_message_records" SET (fillfactor = 100);
        ALTER INDEX outbox."PK_outbox_message_state" SET (fillfactor = 100);

        """;

    /// <summary>
    /// Opt-in and not part of <see cref="PostCreateSql"/>: sets the heap fillfactor of the churn table (outbox_messages, or
    /// outbox_message_state under Split), which leaves room on each page for the row version a completing UPDATE writes. It
    /// applies to pages filled afterwards. It helps only rows that the save UPDATEs: <c>MarkProcessed</c>, the rows above
    /// 2,000 stored payload bytes that <c>DeleteInline</c> marks, and retries. <c>MarkProcessed</c> is the default. It does
    /// nothing for <c>DeleteMessage</c>, and it is untested on a partitioned parent.
    /// Measured 2026-11-12 on a quiet KVM host (2 vCPU AMD EPYC 9645,
    /// Linux 6.12), 1 KiB rows, MarkProcessed (docs/performance/experiments-2026-11-12-pr10.md): with 30-second checkpoints,
    /// 4% (70) and 6% (50) less WAL per message, three reps; with 5-minute checkpoints and retention purges in a 660 s window,
    /// one rep, 19.5% less with a heap 1.23 times larger (70) and 27% less with a heap 1.70 times larger (50). Measure it on
    /// your own checkpoint interval before using it (docs/storage-layouts.md).
    /// </summary>
    /// <remarks>ponytail: partitions made by partition maintenance do not get it; add it to <see cref="StorageSqlOf"/> if it ships.</remarks>
    public static string ChurnFillFactorSql(OutboxStorageLayout layout, int fillFactor)
    {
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
        return $"ALTER TABLE outbox.{table} SET (fillfactor = {fillFactor});\n";
    }

    /// <summary>The statements that complete a schema EF created (migrations run it; run it after EnsureCreated). Idempotent.</summary>
    public static string PostCreateSql(OutboxStorageLayout layout) => layout switch
    {
        OutboxStorageLayout.SingleTable => SingleSql,
        OutboxStorageLayout.Split => SplitSql,
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<string>(nameof(layout)),
    };
}
