using Princz.Outbox.Persistence.Npgsql;

namespace E12.SplitLayout;

/// <summary>
/// One E12 arm: a layout and completion mode through the real registrations, plus harness-only DDL on the fresh cell database.
/// <paramref name="Interval"/> set = REVISION 4 partitioned mode (EnableSql + AddOutboxPartitioning); <paramref name="ListPartitioned"/>
/// = REVISION 7's L1-LP two-partition table; <paramref name="DeadLetters"/> = the 4.12 -DL options.
/// </summary>
internal sealed record Arm(string Name, OutboxStorageLayout Layout, OutboxCompletion Completion, string[] Ddl,
    TimeSpan? Interval = null, int Ahead = 0, bool DeadLetters = false, bool ListPartitioned = false)
{
    public bool Partitioned => Interval is not null;
    public bool Split => Layout == OutboxStorageLayout.Split;
    /// <summary>The table whose rows change during dispatch (the autovacuum and fillfactor target).</summary>
    public string ChurnTable => Split ? "outbox.outbox_message_state" : "outbox.outbox_messages";
    /// <summary>The table holding content.</summary>
    public string ContentTable => Split ? "outbox.outbox_message_records" : "outbox.outbox_messages";
}

/// <summary>One measured combination. Retry is the injected publish failure rate; Cb is ConcurrentBatches; Writer is the producer.</summary>
internal sealed record Cell(Arm Arm, string Payload, double Retry, int Cb, string Writer)
{
    public string Key => $"{Arm.Name}|{Payload}|r{Retry * 100:0}|cb{Cb}|{Writer}";
    /// <summary>Fixed producer rate (design §7): 2,000/s up to 4 KiB and for profile M, 500/s at 16-64 KiB.</summary>
    public int Rate => Payload is "16kj" or "64k" ? 500 : 2000;
}

internal static class Arms
{
    private const string L1 = "outbox.outbox_messages", State = "outbox.outbox_message_state", Records = "outbox.outbox_message_records";
    private static readonly OutboxStorageLayout S1 = OutboxStorageLayout.SingleTable, Sp = OutboxStorageLayout.Split;
    private static readonly OutboxCompletion U = OutboxCompletion.MarkProcessed, D = OutboxCompletion.DeleteMessage;
    private static readonly TimeSpan P14 = TimeSpan.FromSeconds(15), P25 = TimeSpan.FromSeconds(8), P38 = TimeSpan.FromSeconds(5);

    // ---- §7 arms that survive REVISION 6 item 8 (the FK and processed-index arms are gone: the schema has neither).
    public static readonly Arm L1U = new("L1-U", S1, U, []);
    // Plan 2026-11-11 item A2: the library's opt-in statement at 50 (the original arm), 60 and 70.
    public static readonly Arm L1UF = new("L1-UF", S1, U, [OutboxSchema.ChurnFillFactorSql(S1, 50)]);
    public static readonly Arm L1UF60 = new("L1-UF60", S1, U, [OutboxSchema.ChurnFillFactorSql(S1, 60)]);
    public static readonly Arm L1UF70 = new("L1-UF70", S1, U, [OutboxSchema.ChurnFillFactorSql(S1, 70)]);
    public static readonly Arm L1D = new("L1-D", S1, D, []);
    public static readonly Arm SU = new("S-U", Sp, U, []);
    public static readonly Arm SD = new("S-D", Sp, D, []);
    public static readonly Arm L1T = new("L1-T", S1, U,
        [$"ALTER TABLE {L1} SET (toast_tuple_target = 128)", $"ALTER TABLE {L1} ALTER COLUMN content SET STORAGE EXTERNAL"]);
    // S-UE prices eager deletion of the immutable record once its message is processed (the old S-UE-noFK, REVISION 1 tables).
    public static readonly Arm SUE = new("S-UE", Sp, U,
    [
        """
        CREATE FUNCTION outbox.e12_eager_delete() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
            DELETE FROM outbox.outbox_message_records r USING n WHERE r.id = n.id AND n.processed_on_utc IS NOT NULL;
            RETURN NULL;
        END $f$
        """,
        $"CREATE TRIGGER e12_eager_delete AFTER UPDATE OF processed_on_utc ON {State} REFERENCING NEW TABLE AS n " +
        "FOR EACH STATEMENT EXECUTE FUNCTION outbox.e12_eager_delete()",
    ]);

    // ---- REVISION 6 item 8.
    // S-DS, S-DS-P and the -gen arms went with the library's DeleteState mode and GenericPlans switch.
    public static readonly Arm SUF = new("S-UF", Sp, U, [OutboxSchema.ChurnFillFactorSql(Sp, 70)]);
    // The templates come from MigrateAsync, which puts content on lz4 since 2026-12-24, so L1-U and S-U are the lz4 side
    // and these arms the pglz side (the L1-U-lz4 and S-U-lz4 arms before compared lz4 with a pglz baseline).
    public static readonly Arm L1UPglz = new("L1-U-pglz", S1, U, [$"ALTER TABLE {L1} ALTER COLUMN content SET COMPRESSION pglz"]);
    public static readonly Arm SUPglz = new("S-U-pglz", Sp, U, [$"ALTER TABLE {Records} ALTER COLUMN content SET COMPRESSION pglz"]);

    // ---- REVISION 5 N11: vacuum_index_cleanup = on on the churn table (default AUTO).
    public static readonly Arm L1UIc = new("L1-U-IC", S1, U, [$"ALTER TABLE {L1} SET (vacuum_index_cleanup = on)"]);
    public static readonly Arm SUIc = new("S-U-IC", Sp, U, [$"ALTER TABLE {State} SET (vacuum_index_cleanup = on)"]);

    // ---- REVISION 4 4.12 partitioned arms (Interval x Ahead >= 125 s, see Program's option values).
    public static readonly Arm L1UP = new("L1-U-P", S1, U, [], P14, 9);
    public static readonly Arm SUP = new("S-U-P", Sp, U, [], P14, 9);
    public static readonly Arm L1DP = new("L1-D-P", S1, D, [], P14, 9);
    public static readonly Arm SDP = new("S-D-P", Sp, D, [], P14, 9);
    public static readonly Arm L1UP25 = new("L1-U-P25", S1, U, [], P25, 16);
    public static readonly Arm SUP25 = new("S-U-P25", Sp, U, [], P25, 16);
    public static readonly Arm L1UP38 = new("L1-U-P38", S1, U, [], P38, 25);
    public static readonly Arm SUP38 = new("S-U-P38", Sp, U, [], P38, 25);
    public static readonly Arm L1UPDl = new("L1-U-P-DL", S1, U, [], P14, 9, DeadLetters: true);
    public static readonly Arm SUPDl = new("S-U-P-DL", Sp, U, [], P14, 9, DeadLetters: true);
    // Non-partitioned twins of the -DL arms (same retry options), their baseline.
    public static readonly Arm L1UDl = new("L1-U-DL", S1, U, [], DeadLetters: true);
    public static readonly Arm SUDl = new("S-U-DL", Sp, U, [], DeadLetters: true);

    // ---- REVISION 7: the two-partition (pending / processed) SingleTable, harness DDL only (Probes.ListPartitionSql).
    public static readonly Arm L1LP = new("L1-LP", S1, U, [], ListPartitioned: true);

    public static readonly Arm[] All =
        [L1U, L1UF, L1UF60, L1UF70, L1D, SU, SD, L1T, SUE, SUF, L1UPglz, SUPglz, L1UIc, SUIc, L1UP, SUP, L1DP, SDP, L1UP25, SUP25, L1UP38, SUP38,
         L1UPDl, SUPDl, L1UDl, SUDl, L1LP];

    public static readonly string[] AllPayloads = ["256", "1k", "4kj", "16kj", "64k", "M"];

    /// <summary>
    /// The cells of one profile. standard: the core arms over 256 B, 1 KiB, 4 KiB JSON, 64 KiB and profile M; every other
    /// group at profile M (and the cells their rules name). full: design §7's matrix with REVISION 4-7's arms at their stated cells.
    /// </summary>
    public static List<Cell> Matrix(string profile)
    {
        var full = profile == "full";
        string[] sizes = full ? ["256", "1k", "4kj", "16kj", "64k", "M"] : ["256", "1k", "4kj", "64k", "M"];
        var cells = new List<Cell>();
        void Add(Arm arm, IEnumerable<string> payloads, double retry = 0, int cb = 1, string writer = "array")
        {
            foreach (var p in payloads) cells.Add(new Cell(arm, p, retry, cb, writer));
        }

        // Core: U and D where the arm implies it.
        foreach (var arm in new[] { L1U, L1UF, L1D, SU, SD }) Add(arm, sizes);
        // The fillfactor sweep (A2 step 2): the cells the ship rule names. Select it with --arms L1-U,L1-UF,L1-UF60,L1-UF70.
        foreach (var arm in new[] { L1UF60, L1UF70 }) Add(arm, ["256", "1k", "M"]);
        Add(L1T, ["4kj"]);
        // Retries: 5% at profile M for L1-U and S-U (full: 5% and 20% at 1 KiB and M).
        foreach (var rate in full ? new[] { 0.05, 0.20 } : [0.05])
            foreach (var arm in new[] { L1U, SU }) Add(arm, full ? ["1k", "M"] : ["M"], rate);
        Add(SUF, full ? sizes : ["M"]);
        foreach (var arm in new[] { L1UPglz, SUPglz }) Add(arm, full ? ["4kj", "16kj", "M"] : ["4kj", "M"]);
        // N11 soak arm (also run long on the diagnostics image with --soak).
        foreach (var arm in new[] { L1UIc, SUIc }) Add(arm, ["M"]);
        // REVISION 4 4.12.
        foreach (var arm in new[] { L1UP, SUP }) Add(arm, full ? sizes : ["M"]);
        Add(L1DP, full ? ["1k", "M"] : ["M"]);
        Add(SDP, full ? ["1k", "64k", "M"] : ["M"]);
        foreach (var arm in new[] { L1UP25, SUP25, L1UP38, SUP38 }) Add(arm, full ? ["1k", "M"] : ["M"]);
        foreach (var rate in full ? new[] { 0.05, 0.20 } : [0.05])
            foreach (var arm in new[] { L1UPDl, SUPDl, L1UDl, SUDl }) Add(arm, full ? ["1k", "M"] : ["M"], rate);
        // REVISION 7: L1-LP against L1-U and S-U at the same cells, MarkProcessed, ConcurrentBatches 1, 4 and 8.
        string[] lpSizes = full ? ["1k", "4kj", "64k", "M"] : ["M"];
        foreach (var cb in new[] { 1, 4, 8 })
            foreach (var rate in full ? new[] { 0.0, 0.05 } : cb == 8 ? [0.0, 0.05] : [0.0])
            {
                Add(L1LP, lpSizes, rate, cb);
                foreach (var arm in new[] { L1U, SU }) Add(arm, lpSizes, rate, cb); // cells already listed are dropped below
            }
        if (!full) Add(L1LP, ["1k"], 0, 8);
        // Writers: one cell each of Batch, Copy and EF at 1 KiB on L1-U and S-U (prices the two-table write paths).
        if (full)
            foreach (var writer in new[] { "batch", "copy", "ef" })
                foreach (var arm in new[] { L1U, SU }) Add(arm, ["1k"], writer: writer);
        if (full) Add(SUE, ["64k", "M"]);
        return cells.DistinctBy(c => c.Key).ToList();
    }
}
