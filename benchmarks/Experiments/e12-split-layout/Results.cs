using System.Globalization;
using System.Text;
using System.Text.Json;
using static E12.SplitLayout.Program;

namespace E12.SplitLayout;

/// <summary>runs.csv and results.md, with every decision rule of design §7, REVISION 4 (4.12), 6 (item 8) and 7 applied mechanically.</summary>
internal static class Results
{
    private const string M = "M";

    public static async Task Write(Settings s, Dictionary<string, object?> environment, List<RunResult> runs)
    {
        var keys = runs.SelectMany(r => r.M.Keys).Distinct().Order(StringComparer.Ordinal).ToArray();
        var csv = new StringBuilder("run,rep,order,arm,layout,completion,payload,retry,cb,writer," + string.Join(',', keys) + ",errors,run_error\n");
        foreach (var r in runs)
            csv.AppendLine($"{r.Run},{r.Rep},{r.Order},{r.Arm},{r.Layout},{r.Completion},{r.Payload},{F(r.Retry)},{r.Cb},{r.Writer}," +
                string.Join(',', keys.Select(k => F(r.M.GetValueOrDefault(k, double.NaN)))) + $",{Q(r.Errors)},{Q(r.Error?.Split('\n')[0] ?? "")}");
        await File.WriteAllTextAsync(Path.Combine(s.Output, "runs.csv"), csv.ToString());
        await File.WriteAllTextAsync(Path.Combine(s.Output, "results.md"), Markdown(s, environment, runs));
    }

    // ---------------------------------------------------------------- lookups

    private sealed class Data(List<RunResult> runs, int reps)
    {
        public int Reps => reps;

        /// <summary>Sorted non-NaN values of one metric over the repetitions of one cell.</summary>
        public double[] V(string arm, string payload, string key, double retry = 0, int cb = 1, string writer = "array") =>
            runs.Where(r => r.Arm == arm && r.Payload == payload && r.Retry == retry && r.Cb == cb && r.Writer == writer && r.Error is null)
                .Select(r => r.M.GetValueOrDefault(key, double.NaN)).Where(v => !double.IsNaN(v)).Order().ToArray();

        public bool Has(string arm, string payload, double retry = 0, int cb = 1) => V(arm, payload, "wal_bytes_per_msg", retry, cb).Length > 0;
        public IEnumerable<RunResult> Of(string arm) => runs.Where(r => r.Arm == arm);
    }

    private static double Med(double[] v) => v.Length == 0 ? double.NaN : v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    private static string Cell(double[] v) => v.Length == 0 ? "-" : v.Length == 1 ? N(v[0]) : $"{N(Med(v))} [{N(v[0])}-{N(v[^1])}]";

    /// <summary>A clause's outcome: PASS, FAIL, or insufficient, with the numbers behind it.</summary>
    private readonly record struct Verdict(string Outcome, string Detail)
    {
        public bool Pass => Outcome == "PASS";
        public bool Insufficient => Outcome.StartsWith("insufficient", StringComparison.Ordinal);
        public override string ToString() => $"**{Outcome}** {Detail}";
        public static Verdict Missing(string what) => new("insufficient", $"(no data: {what})");
        public static Verdict All(params Verdict[] clauses) =>
            clauses.Any(c => c.Outcome == "FAIL") ? new("FAIL", "") : clauses.Any(c => c.Insufficient) ? new("insufficient", "") : new("PASS", "");
    }

    /// <summary>a is at least <paramref name="margin"/> lower than b (medians) and every a is below every b (ranges do not overlap).</summary>
    private static Verdict Lower(double[] a, double[] b, double margin, string what)
    {
        if (a.Length == 0 || b.Length == 0) return Verdict.Missing(what);
        var ratio = Med(a) / Med(b);
        var pass = ratio <= 1 - margin && a[^1] < b[0];
        return new(pass ? "PASS" : "FAIL", $"{what}: {Cell(a)} vs {Cell(b)}, ratio {ratio:0.###}{(a[^1] < b[0] ? "" : ", ranges overlap")}");
    }

    /// <summary>median(a) / median(b) at most (or, with atLeast, at least) <paramref name="limit"/>.</summary>
    private static Verdict Ratio(double[] a, double[] b, double limit, string what, bool atLeast = false)
    {
        if (a.Length == 0 || b.Length == 0) return Verdict.Missing(what);
        var ratio = Med(a) / Med(b);
        if (double.IsNaN(ratio)) ratio = Med(a) == Med(b) ? 1 : double.PositiveInfinity; // 0 / 0: equal
        var pass = atLeast ? ratio >= limit : ratio <= limit;
        return new(pass ? "PASS" : "FAIL", $"{what}: {Cell(a)} vs {Cell(b)}, ratio {ratio:0.###} ({(atLeast ? ">=" : "<=")} {limit})");
    }

    // ---------------------------------------------------------------- results.md

    private static readonly (string Key, string Label)[] Columns =
    [
        ("wal_bytes_per_msg", "WAL B/msg"), ("wal_fpi_bytes_per_msg", "FPI B/msg"), ("produced_per_s", "in msg/s"), ("claim_p99_ms", "claim p99 ms"),
        ("save_p99_ms", "save p99 ms"), ("insert_p99_ms", "insert p99 ms"), ("insert_p99_maint_ms", "insert p99 in maint. ms"), ("e2e_p99_ms", "e2e p99 ms"),
        ("drain_msg_s", "drain msg/s"), ("size_end_bytes", "size end B"), ("autovacuum_s", "autovac s"), ("lockmanager_share", "LockManager share"),
        ("alloc_bytes_per_msg", "alloc B/msg"), ("lost", "lost"), ("duplicates", "dup"), ("dead_lettered", "DL"), ("moved_row_failures", "moved-row fails"),
        ("err_22012", "22012"),
    ];

    private static string Markdown(Settings s, Dictionary<string, object?> env, List<RunResult> runs)
    {
        var d = new Data(runs, s.Reps);
        var md = new StringBuilder();
        md.AppendLine("# E12: split layout against single table").AppendLine();
        md.AppendLine($"Generated {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC by `dotnet run -c Release --project benchmarks/Experiments/e12-split-layout` " +
            $"(profile `{env.GetValueOrDefault("profile")}`){(s.Smoke ? ". **--smoke: a pipeline check, not a measurement; the verdicts below are not decisions.**" : ".")}").AppendLine();
        md.AppendLine("## Environment").AppendLine();
        foreach (var key in new[] { "postgresVersion", "postgresContainer", "gitHead", "gitDirtyFiles", "cpu", "logicalCores", "os", "runtime", "npgsql", "l1lpDdl" })
            md.AppendLine($"- {key}: `{env.GetValueOrDefault(key)}`");
        var mismatches = env.GetValueOrDefault("settingMismatches") as string[] ?? [];
        md.AppendLine(mismatches.Length == 0 ? "- Server settings match design §7."
            : $"- **Server settings differ from design §7** (numbers are not the timed result): {string.Join("; ", mismatches)}. " +
              "track_io_timing is set per cell database regardless.");
        if (env.GetValueOrDefault("pgSettings") is SortedDictionary<string, string> pg)
            md.AppendLine("- Server sizing (not pinned by design §7, but it changes eviction, checkpoint writes and which WAL survives): " +
                string.Join(", ", new[] { "shared_buffers", "max_wal_size", "wal_keep_size", "checkpoint_completion_target", "data_checksums" }
                    .Select(k => $"{k} = {pg.GetValueOrDefault(k) ?? "missing"}")) + ".");
        md.AppendLine("- Every pg_settings value is in environment.json.").AppendLine();

        md.AppendLine("## Method").AppendLine();
        md.AppendLine($"- Each cell gets a fresh database `CREATE DATABASE e12_cell TEMPLATE e12_<layout>_tpl` (templates from the library's migration sets), " +
            "then the arm's DDL (ALTER, CREATE TRIGGER, `OutboxPartitioning.EnableSql`, or the L1-LP DDL). Registrations: `AddNpgsqlOutboxServices` (array writer " +
            "unless the cell names another), `AddOutboxStorageLayout`, `AddOutboxCompletion`, `AddOutboxPartitioning(runCleanupService: false)` for -P; the store " +
            "they build is wrapped in a timing decorator; the real dispatcher (Pooled, batch 100) publishes to an in-process publisher that fails the cell's share of attempts.");
        md.AppendLine($"- Producer: open loop at the cell's rate (2,000/s; 500/s at 16-64 KiB), {s.PerCommit} messages per commit, UUIDv7 ids. " +
            $"{s.Warmup} s warm-up, {s.Window} s measured window, then the producer stops, the dispatcher drains and stops, a {s.Drain:N0}-message backlog is written " +
            "and a fresh dispatcher drains it (drain msg/s). Retention: `IOutboxRetention.PurgeAsync` every 30 s (10 s for -P), 60 s processed retention.");
        md.AppendLine($"- {s.Reps} repetitions, interleaved (every repetition runs every cell, forward then reverse). Cells: median [min-max].");
        md.AppendLine("- WAL = pg_walinspect `pg_get_wal_stats` over the window's LSN range (server-wide; `foreign_active_max` in runs.csv shows other activity), " +
            "per message written in the window. Claim = a fresh-lane `ReadBatchAsync` that returned rows. Insert = one producer commit. " +
            "'in maint.' = commits overlapping a PurgeAsync call. Size = heap + TOAST + indexes of the message tables after the drain. " +
            "autovac s = seconds with a vacuum running on them in the window (1 Hz). LockManager share = share of active dispatch-backend samples " +
            "waiting on LWLock:LockManager (5 ms sampling). Allocations are process-wide (producer, dispatcher and harness) per message.");
        md.AppendLine("- Lost = committed ids neither published nor dead-lettered. Duplicates are explained only by messages of batches whose save failed.").AppendLine();

        md.AppendLine("## Cells").AppendLine();
        md.AppendLine("| cell | n | " + string.Join(" | ", Columns.Select(c => c.Label)) + " |");
        md.AppendLine("|---|---|" + string.Concat(Columns.Select(_ => "---|")));
        foreach (var key in runs.Select(r => r.Key).Distinct())
        {
            var any = runs.First(r => r.Key == key);
            md.AppendLine($"| {key.Replace("|", " / ")} | {runs.Count(r => r.Key == key && r.Error is null)} | " +
                string.Join(" | ", Columns.Select(c => Cell(d.V(any.Arm, any.Payload, c.Key, any.Retry, any.Cb, any.Writer)))) + " |");
        }
        md.AppendLine();

        WindowConditions(md, runs);
        Section7(md, d, env);
        Revision6(md, d);
        FillfactorA2(md, d);
        Revision4(md, d);
        Revision7(md, d);

        var failed = runs.Where(r => r.Error is not null).ToArray();
        if (failed.Length > 0)
        {
            md.AppendLine("## Failed runs").AppendLine();
            foreach (var r in failed) md.AppendLine($"- {r.Run}: {r.Error!.Split('\n')[0]}");
            md.AppendLine();
        }
        var noisy = runs.Where(r => r.Errors.Length > 0).ToArray();
        if (noisy.Length > 0)
        {
            md.AppendLine("## Store exceptions and library warnings").AppendLine();
            foreach (var r in noisy) md.AppendLine($"- {r.Run}: {r.Errors}");
            md.AppendLine();
        }
        md.AppendLine("## Limits").AppendLine();
        md.AppendLine("- One host runs the harness and PostgreSQL; the publisher is in-process, so throughput is bounded by the database and the client, not a broker.");
        md.AppendLine("- WAL attribution is by record type (pg_walinspect), not by relation; rule 5's delete-and-vacuum share is therefore approximate.");
        md.AppendLine("- The startup schema check does not run (the decorated store is not an `NpgsqlOutboxStore`); it is not measured here.");
        md.AppendLine("- Allocation comparisons include the harness's per-message ledger entries, which are the same in every arm.");
        md.AppendLine($"- {s.Reps} runs per cell show spread, not a distribution; the non-overlap clauses are strict for that reason.");
        return md.ToString();
    }

    private static void Rule(StringBuilder md, string title, IEnumerable<(string Clause, Verdict Verdict)> clauses, string decision)
    {
        md.AppendLine($"### {title}").AppendLine();
        md.AppendLine("| clause | result |").AppendLine("|---|---|");
        foreach (var (clause, verdict) in clauses) md.AppendLine($"| {clause} | {verdict} |");
        md.AppendLine().AppendLine(decision).AppendLine();
    }

    /// <summary>Rule 1 of §7 and 4.12: loss, foreign ids, or duplicates the failed saves do not explain.</summary>
    private static string Disqualified(Data d, string arm)
    {
        var bad = d.Of(arm).Where(r => r.M.GetValueOrDefault("lost") > 0 || r.M.GetValueOrDefault("foreign") > 0
            || r.M.GetValueOrDefault("duplicates_unexplained") > 0 || r.M.GetValueOrDefault("pending_end") > 0).Select(r => r.Run).ToArray();
        return bad.Length == 0 ? "" : string.Join(", ", bad);
    }

    private static string BetterSingle(Data d, string payload)
    {
        var (u, uf) = (Med(d.V("L1-U", payload, "wal_bytes_per_msg")), Med(d.V("L1-UF", payload, "wal_bytes_per_msg")));
        return double.IsNaN(uf) || uf >= u ? "L1-U" : "L1-UF";
    }

    private static void Section7(StringBuilder md, Data d, Dictionary<string, object?> env)
    {
        md.AppendLine("## Decision rules (design §7, as amended by REVISION 6 item 8)").AppendLine();
        // Rule 1.
        var arms = Arms.All.Select(a => a.Name).Where(a => d.Of(a).Any()).ToArray();
        var disqualified = arms.Select(a => (a, Disqualified(d, a))).Where(x => x.Item2.Length > 0).ToArray();
        md.AppendLine("### Rule 1: disqualification").AppendLine();
        md.AppendLine(disqualified.Length == 0 ? "No arm lost a message, saw a foreign id, left a pending row or had an unexplained duplicate."
            : "Disqualified: " + string.Join("; ", disqualified.Select(x => $"**{x.a}** ({x.Item2})"))).AppendLine();

        // Rule 2.
        var b = BetterSingle(d, M);
        var r2 = new List<(string, Verdict)>
        {
            ("a. S-U total WAL/msg >= 25% lower, non-overlapping", Lower(d.V("S-U", M, "wal_bytes_per_msg"), d.V(b, M, "wal_bytes_per_msg"), .25, $"S-U vs {b}")),
            ("b. drain throughput >= 0.95x", Ratio(d.V("S-U", M, "drain_msg_s"), d.V(b, M, "drain_msg_s"), .95, "drain msg/s", atLeast: true)),
            ("c. claim p99 <= 1.2x", Ratio(d.V("S-U", M, "claim_p99_ms"), d.V(b, M, "claim_p99_ms"), 1.2, "claim p99")),
            ("d. end-of-run heap + TOAST + index size no larger", Ratio(d.V("S-U", M, "size_end_bytes"), d.V(b, M, "size_end_bytes"), 1.0, "size")),
            ("e. WAL at 256 B no more than 10% worse", Ratio(d.V("S-U", "256", "wal_bytes_per_msg"), d.V(BetterSingle(d, "256"), "256", "wal_bytes_per_msg"), 1.10, "WAL 256 B")),
        };
        var disq = Disqualified(d, "S-U").Length > 0 ? new Verdict("FAIL", "(S-U disqualified by rule 1)") : new Verdict("PASS", "");
        r2.Insert(0, ("S-U not disqualified", disq));
        var v2 = Verdict.All(r2.Select(x => x.Item2).ToArray());
        Rule(md, $"Rule 2: default switch (profile M, U mode, baseline {b} = the better of L1-U and L1-UF by WAL)", r2,
            v2.Pass ? "**Decision: Split becomes the default layout.**"
            : v2.Insufficient ? "**Decision: insufficient data; SingleTable stays the default until E12 runs in full.**"
            : "**Decision: SingleTable stays the default; Split ships as an option.**");

        // Rule 3.
        md.AppendLine("### Rule 3: docs per size band and mode").AppendLine();
        md.AppendLine("| payload | mode | Split arm | SingleTable arm | WAL ratio (medians) | non-overlapping | recommendation |").AppendLine("|---|---|---|---|---|---|---|");
        foreach (var payload in Arms.AllPayloads)
            foreach (var (mode, split, single) in new[] { ("U", "S-U", "L1-U"), ("D", "S-D", "L1-D"), ("D", "S-DS", "L1-D") })
            {
                var (a, c) = (d.V(split, payload, "wal_bytes_per_msg"), d.V(single, payload, "wal_bytes_per_msg"));
                if (a.Length == 0 || c.Length == 0) continue;
                var ratio = Med(a) / Med(c);
                var apart = a[^1] < c[0];
                var advice = ratio <= .75 && apart ? $"recommend {split}" : ratio >= .90 ? $"recommend {single}" : "either";
                md.AppendLine($"| {payload} | {mode} | {split} {Cell(a)} | {single} {Cell(c)} | {ratio:0.###} | {(apart ? "yes" : "no")} | {advice} |");
            }
        md.AppendLine().AppendLine("Split is recommended at <= 0.75 with non-overlapping ranges; SingleTable at >= 0.90 (Split loses or lands within 10%); 'either' in between.").AppendLine();

        // Rule 4.
        var uf = d.V("L1-UF", M, "wal_bytes_per_msg");
        var su = d.V("S-U", M, "wal_bytes_per_msg");
        md.AppendLine("### Rule 4: L1-UF").AppendLine();
        if (uf.Length == 0 || su.Length == 0) md.AppendLine("**insufficient** (no L1-UF or S-U at profile M).").AppendLine();
        else
        {
            var ratio = Med(uf) / Med(su);
            var walLevel = (env.GetValueOrDefault("pgSettings") as SortedDictionary<string, string>)?.GetValueOrDefault("wal_level") ?? "?";
            md.AppendLine(Math.Abs(ratio - 1) <= .10
                ? $"L1-UF lands within 10% of S-U (ratio {ratio:0.###}). Rerun that cell at `wal_level=logical` (this server: `{walLevel}`); " +
                  "if it still holds, document fillfactor as the one-table alternative."
                : $"L1-UF is not within 10% of S-U (ratio {ratio:0.###}); no wal_level=logical rerun.").AppendLine();
        }

        // Rule 5.
        md.AppendLine("### Rule 5: Variant B (partitioned payloads)").AppendLine();
        var total = d.V("S-D", "64k", "wal_bytes");
        if (total.Length == 0) md.AppendLine("**insufficient** (no S-D at 64 KiB; profile G is not run).").AppendLine();
        else
        {
            double Share(string key) => Med(d.V("S-D", "64k", key));
            var share = (Share("wal_heap_delete_bytes") + Share("wal_heap2_prune_bytes") + Share("wal_heap2_vacuum_bytes")) / Med(total);
            md.AppendLine($"S-D at 64 KiB: heap DELETE + Heap2 PRUNE + VACUUM records are {share:P1} of total WAL (all relations; record types, not per table). " +
                (share > .40 ? "**Above 40%: build Variant B** and require it to beat S-D by 25% WAL." : "**Not above 40%: Variant B is not built.**") +
                " The profile H soak (diagnostics image) decides the claim-p99 half of the rule.").AppendLine();
        }

        // Rule 6 (REVISION 6 item 8 replaces the foreign-key rule): see the next section. Rule 7.
        md.AppendLine("### Rule 6").AppendLine();
        md.AppendLine("Retired by REVISION 6 item 8: the schema has no foreign keys and no processed index, so the FK arms are not run. Its replacement clauses follow.").AppendLine();
        md.AppendLine("### Rule 7: allocations (S-U vs L1-U per payload, +-1%)").AppendLine();
        md.AppendLine("| payload | L1-U B/msg | S-U B/msg | ratio | result |").AppendLine("|---|---|---|---|---|");
        foreach (var payload in Arms.AllPayloads)
        {
            var (l, sp) = (d.V("L1-U", payload, "alloc_bytes_per_msg"), d.V("S-U", payload, "alloc_bytes_per_msg"));
            if (l.Length == 0 || sp.Length == 0) continue;
            var ratio = Med(sp) / Med(l);
            md.AppendLine($"| {payload} | {Cell(l)} | {Cell(sp)} | {ratio:0.####} | {(Math.Abs(ratio - 1) <= .01 ? "**PASS**" : "**FAIL**: a hot-path difference to explain before deciding")} |");
        }
        md.AppendLine();
    }

    private static void Revision6(StringBuilder md, Data d)
    {
        md.AppendLine("## REVISION 6 item 8 clauses").AppendLine();
        md.AppendLine("### DeleteState over MarkProcessed under Split (S-DS vs S-U: WAL >= 15% lower non-overlapping, claim p99 <= 1.1x)").AppendLine();
        md.AppendLine("| payload | WAL | claim p99 | verdict |").AppendLine("|---|---|---|---|");
        foreach (var payload in Arms.AllPayloads.Where(p => d.Has("S-DS", p) && d.Has("S-U", p)))
        {
            var wal = Lower(d.V("S-DS", payload, "wal_bytes_per_msg"), d.V("S-U", payload, "wal_bytes_per_msg"), .15, "WAL/msg");
            var claim = Ratio(d.V("S-DS", payload, "claim_p99_ms"), d.V("S-U", payload, "claim_p99_ms"), 1.1, "claim p99");
            var all = Verdict.All(wal, claim);
            md.AppendLine($"| {payload} | {wal} | {claim} | {(all.Pass ? "**recommend DeleteState**" : all.Insufficient ? "insufficient" : "keep MarkProcessed")} |");
        }
        md.AppendLine();
        md.AppendLine("### fillfactor and lz4 as documented options (win >= 10% WAL or drain throughput, claim p99 regression <= 10%)").AppendLine();
        md.AppendLine("| option | payload | WAL | drain | claim p99 | verdict |").AppendLine("|---|---|---|---|---|---|");
        foreach (var (option, baseline) in new[] { ("L1-UF", "L1-U"), ("S-UF", "S-U"), ("L1-U-lz4", "L1-U"), ("S-U-lz4", "S-U") })
            foreach (var payload in Arms.AllPayloads.Where(p => d.Has(option, p) && d.Has(baseline, p)))
            {
                var wal = Ratio(d.V(option, payload, "wal_bytes_per_msg"), d.V(baseline, payload, "wal_bytes_per_msg"), .90, "WAL/msg");
                var drain = Ratio(d.V(option, payload, "drain_msg_s"), d.V(baseline, payload, "drain_msg_s"), 1.10, "drain", atLeast: true);
                var claim = Ratio(d.V(option, payload, "claim_p99_ms"), d.V(baseline, payload, "claim_p99_ms"), 1.10, "claim p99");
                var win = wal.Pass || drain.Pass;
                var verdict = claim.Insufficient || (wal.Insufficient && drain.Insufficient) ? "insufficient"
                    : win && claim.Pass ? $"**document {option} as an option**" : "not an option";
                md.AppendLine($"| {option} vs {baseline} | {payload} | {wal} | {drain} | {claim} | {verdict} |");
            }
        md.AppendLine();
    }

    /// <summary>Runs whose window did not have the conditions the rules assume: WAL-driven checkpoints, or no WAL record breakdown.</summary>
    private static void WindowConditions(StringBuilder md, List<RunResult> runs)
    {
        md.AppendLine("## Window conditions").AppendLine();
        var requested = runs.Where(r => r.Error is null && r.M.GetValueOrDefault("checkpoints_requested") > 0).ToArray();
        var missing = runs.Where(r => r.Error is null && r.M.GetValueOrDefault("wal_records_missing") > 0).ToArray();
        md.AppendLine(requested.Length == 0
            ? "- Every checkpoint inside a window was timed (none requested by WAL volume)."
            : $"- **{requested.Length} run(s) had checkpoints requested by WAL volume** (max_wal_size reached; the window does not measure the " +
              "checkpoint_timeout interval): " + string.Join(", ", requested.Select(r => $"{r.Run} ({r.M["checkpoints_requested"]:0})")) + ".");
        md.AppendLine(missing.Length == 0
            ? "- Every window has its WAL record breakdown (wal_records.csv)."
            : $"- **{missing.Length} run(s) have no WAL record breakdown** (segments removed before pg_get_wal_stats read them: raise wal_keep_size); " +
              "their WAL/msg is the LSN delta and their FPI and record columns are empty: " + string.Join(", ", missing.Select(r => r.Run)) + ".");
        md.AppendLine();
    }

    /// <summary>
    /// Plan 2026-11-11 item A2, gate to ship a fillfactor on the churn table: WAL/msg at least 25% below the control at 256 B and 1 KiB,
    /// claim p99 at most 1.1x, heap at the end at most 1.25x. Applied per payload to every fillfactor arm that ran beside its control.
    /// </summary>
    private static void FillfactorA2(StringBuilder md, Data d)
    {
        var pairs = new[] { ("L1-UF", "L1-U"), ("L1-UF60", "L1-U"), ("L1-UF70", "L1-U"), ("S-UF", "S-U") };
        var present = pairs.SelectMany(p => Arms.AllPayloads.Where(x => d.Has(p.Item1, x) && d.Has(p.Item2, x)).Select(x => (p.Item1, p.Item2, x))).ToArray();
        md.AppendLine("## Plan 2026-11-11 item A2: fillfactor gate to ship").AppendLine();
        md.AppendLine("Gate: WAL/msg at least 25% below the control (medians) at 256 B and 1 KiB, claim p99 at most 1.1x, heap at the end at most 1.25x. " +
            "At other payloads the same clauses are shown for reading, not for the gate. The control is L1-U for the L1 arms and S-U for S-UF.").AppendLine();
        if (present.Length == 0) { md.AppendLine("No fillfactor arm ran beside its control.").AppendLine(); return; }
        md.AppendLine("| option | payload | WAL <= 0.75x | claim p99 <= 1.1x | heap end <= 1.25x | FPI B/msg option / control | result |").AppendLine("|---|---|---|---|---|---|---|");
        foreach (var (option, control, payload) in present)
        {
            var wal = Ratio(d.V(option, payload, "wal_bytes_per_msg"), d.V(control, payload, "wal_bytes_per_msg"), .75, "WAL/msg");
            var claim = Ratio(d.V(option, payload, "claim_p99_ms"), d.V(control, payload, "claim_p99_ms"), 1.1, "claim p99");
            var heap = Ratio(d.V(option, payload, "heap_bytes"), d.V(control, payload, "heap_bytes"), 1.25, "heap");
            var all = Verdict.All(wal, claim, heap);
            md.AppendLine($"| {option} vs {control} | {payload} | {wal} | {claim} | {heap} | " +
                $"{Cell(d.V(option, payload, "wal_fpi_bytes_per_msg"))} / {Cell(d.V(control, payload, "wal_fpi_bytes_per_msg"))} | {all.Outcome} |");
        }
        md.AppendLine();
        foreach (var (option, control) in pairs)
        {
            var gate = new[] { "256", "1k" }.Select(p => d.Has(option, p) && d.Has(control, p)
                ? Verdict.All(Ratio(d.V(option, p, "wal_bytes_per_msg"), d.V(control, p, "wal_bytes_per_msg"), .75, "WAL/msg"),
                    Ratio(d.V(option, p, "claim_p99_ms"), d.V(control, p, "claim_p99_ms"), 1.1, "claim p99"),
                    Ratio(d.V(option, p, "heap_bytes"), d.V(control, p, "heap_bytes"), 1.25, "heap"))
                : Verdict.Missing(p)).ToArray();
            if (!present.Any(x => x.Item1 == option)) continue;
            var result = Verdict.All(gate);
            md.AppendLine($"- {option}: " + (result.Pass ? "**PASS** at 256 B and 1 KiB: the gate to ship is met."
                : result.Outcome == "FAIL" ? "**FAIL**: the gate to ship is not met."
                : "insufficient in this run: the gate needs 256 B and 1 KiB beside the control. Rows from separate runs (other VMs) can be read together by hand."));
        }
        md.AppendLine().AppendLine("A PASS here is from one host and one server; the plan also asks that the WAL record breakdown explain the result " +
            "(wal_records.csv) before the storage parameter ships.").AppendLine();
    }

    private static readonly Dictionary<string, string> PartitionBaseline = new()
    {
        ["L1-U-P"] = "L1-U", ["S-U-P"] = "S-U", ["S-DS-P"] = "S-DS", ["L1-D-P"] = "L1-D", ["S-D-P"] = "S-D",
        ["L1-U-P25"] = "L1-U", ["S-U-P25"] = "S-U", ["L1-U-P38"] = "L1-U", ["S-U-P38"] = "S-U", ["L1-U-P-gen"] = "L1-U", ["S-U-P-gen"] = "S-U",
        ["L1-U-P-DL"] = "L1-U-DL", ["S-U-P-DL"] = "S-U-DL",
    };

    private static void Revision4(StringBuilder md, Data d)
    {
        var present = PartitionBaseline.Keys.Where(a => d.Of(a).Any()).ToArray();
        md.AppendLine("## REVISION 4 decision rules (4.12, partitioning)").AppendLine();
        if (present.Length == 0)
        {
            md.AppendLine("No partitioned arm ran.").AppendLine();
            return;
        }
        // P1: loss, a dropped pending row (= loss in the ledger), or duplicates / 22012 above the non-P baseline at the same cell.
        md.AppendLine("### Rule 1: disqualification").AppendLine();
        foreach (var arm in present)
        {
            var reasons = new List<string>();
            if (Disqualified(d, arm) is { Length: > 0 } runs) reasons.Add("loss, foreign id, pending row or unexplained duplicate in " + runs);
            foreach (var r in d.Of(arm).Where(r => r.Error is null))
            {
                double Max(string key) => d.V(PartitionBaseline[arm], r.Payload, key, r.Retry, r.Cb).DefaultIfEmpty(0).Max();
                if (r.M.GetValueOrDefault("duplicates") > Max("duplicates")) reasons.Add($"{r.Run}: duplicates above the baseline");
                if (r.M.GetValueOrDefault("err_22012") > Max("err_22012")) reasons.Add($"{r.Run}: 22012 above the baseline");
            }
            md.AppendLine($"- {arm}: {(reasons.Count == 0 ? "qualifies" : "**disqualified**: " + string.Join("; ", reasons))}");
        }
        md.AppendLine();

        // P2 and P6.
        foreach (var (arm, baseline, rule) in new[]
                 {
                     ("L1-U-P", BetterSingle(d, M), "2"), ("S-U-P", "S-U", "2"), ("S-DS-P", "S-DS", "2"), ("L1-D-P", "L1-D", "6"), ("S-D-P", "S-D", "6"),
                 })
        {
            if (!d.Has(arm, M)) continue;
            Verdict Of(string key, double limit, bool atLeast = false) => Ratio(d.V(arm, M, key), d.V(baseline, M, key), limit, key, atLeast);
            var wal = Lower(d.V(arm, M, "wal_bytes_per_msg"), d.V(baseline, M, "wal_bytes_per_msg"), .20, "WAL/msg");
            // "size plus autovacuum time at least 30% lower": read as both the end-of-run size and the autovacuum seconds at <= 0.7x.
            var size = Verdict.All(Of("size_end_bytes", .7), Of("autovacuum_s", .7));
            var gain = wal.Pass || size.Pass ? new Verdict("PASS", $"WAL {wal.Outcome}, size+autovacuum {size.Outcome}")
                : wal.Insufficient && size.Insufficient ? Verdict.Missing("WAL and size") : new Verdict("FAIL", $"WAL: {wal.Detail}; size+autovacuum {size.Outcome}");
            var clauses = new List<(string, Verdict)> { ("WAL/msg >= 20% lower non-overlapping, or size + autovacuum >= 30% lower", gain) };
            if (rule == "2")
            {
                clauses.Add(("drain >= 0.95x", Of("drain_msg_s", .95, atLeast: true)));
                clauses.Add(("claim p99 <= 1.2x", Of("claim_p99_ms", 1.2)));
                clauses.Add(("insert p99 during maintenance <= 1.2x", Of("insert_p99_maint_ms", 1.2)));
                var stall = d.V(arm, M, "insert_p99_maint_ms");
                clauses.Add(("no maintenance stall above 50 ms at p99", stall.Length == 0 ? Verdict.Missing("insert p99 in maintenance")
                    : new Verdict(stall[^1] <= 50 ? "PASS" : "FAIL", $"insert p99 in maintenance {Cell(stall)} ms")));
            }
            var all = Verdict.All(clauses.Select(c => c.Item2).ToArray());
            Rule(md, $"Rule {rule}: {arm} vs {baseline} (profile M)", clauses,
                all.Pass ? $"**Recommend partitioning for {arm}'s layout and mode** in docs/storage-layouts.md."
                : all.Insufficient ? "**Insufficient data.**" : "**No measurable gain: the docs say do not enable.**");
        }

        // P3: partition cap.
        md.AppendLine("### Rule 3: partition cap (claim p99 <= 1.3x the -P arm, LockManager waits < 5%)").AppendLine();
        foreach (var layout in new[] { "L1-U", "S-U" })
        {
            var cap = 14;
            var lines = new List<string>();
            foreach (var (suffix, count) in new[] { ("-P25", 25), ("-P38", 38) })
            {
                var arm = layout + suffix;
                if (!d.Has(arm, M)) { lines.Add($"{arm}: no data"); break; }
                var claim = Ratio(d.V(arm, M, "claim_p99_ms"), d.V(layout + "-P", M, "claim_p99_ms"), 1.3, "claim p99");
                var lm = d.V(arm, M, "lockmanager_share");
                var lockOk = lm.Length > 0 && Med(lm) < .05;
                lines.Add($"{arm}: {claim}; LockManager share {Cell(lm)} ({(lockOk ? "PASS" : "FAIL")})");
                if (claim.Pass && lockOk) cap = count; else break;
            }
            md.AppendLine($"- {layout}: {string.Join("; ", lines)}. **MaxPartitions default from this layout: {cap}.**");
        }
        md.AppendLine("- The library default becomes the smaller of the two layouts' values. If even P25 fails, the docs recommend Interval >= ProcessedRetention / 8.").AppendLine();

        // P4: plan_cache_mode.
        md.AppendLine("### Rule 4: SET LOCAL plan_cache_mode (remove only if -gen save p99 <= 0.9x of -P with LockManager share no higher)").AppendLine();
        var remove = true; var any = false;
        foreach (var layout in new[] { "L1-U", "S-U" })
        {
            if (!d.Has(layout + "-P-gen", M) || !d.Has(layout + "-P", M)) { md.AppendLine($"- {layout}: no data"); remove = false; continue; }
            any = true;
            var save = Ratio(d.V(layout + "-P-gen", M, "save_p99_ms"), d.V(layout + "-P", M, "save_p99_ms"), .9, "save p99");
            var lm = Ratio(d.V(layout + "-P-gen", M, "lockmanager_share"), d.V(layout + "-P", M, "lockmanager_share"), 1.0, "LockManager share");
            md.AppendLine($"- {layout}: {save}; {lm}");
            remove &= save.Pass && lm.Pass;
        }
        md.AppendLine().AppendLine(!any ? "**Insufficient data: keep the SET.**" : remove ? "**Remove the SET LOCAL prefix and its test.**" : "**Keep the SET LOCAL prefix.**").AppendLine();

        // P5: dead letters.
        md.AppendLine("### Rule 5: dead letters (share of expired partitions dropped at 5% failures)").AppendLine();
        foreach (var arm in new[] { "L1-U-P-DL", "S-U-P-DL" })
        {
            var dropped = d.V(arm, M, "partitions_dropped", .05);
            var kept = d.V(arm, M, "partitions_expired_kept", .05);
            if (dropped.Length == 0) { md.AppendLine($"- {arm}: no data"); continue; }
            var share = Med(dropped) / (Med(dropped) + Med(kept));
            md.AppendLine($"- {arm}: dropped {Cell(dropped)}, expired but kept {Cell(kept)}: {share:P0} dropped. " +
                (share < .5 ? "**Under 50%: partitioning pays only when dead letters are rare or FailedRetention <= ProcessedRetention + Interval; a tail-partition follow-up is designed.**"
                    : "At least 50%: no follow-up."));
        }
        md.AppendLine();

        // P7: allocations.
        md.AppendLine("### Rule 7: allocations (-P vs its non-P baseline, +-1%)").AppendLine();
        foreach (var arm in present)
            foreach (var r in d.Of(arm).Select(r => (r.Payload, r.Retry, r.Cb)).Distinct())
            {
                var (p, b) = (d.V(arm, r.Payload, "alloc_bytes_per_msg", r.Retry, r.Cb), d.V(PartitionBaseline[arm], r.Payload, "alloc_bytes_per_msg", r.Retry, r.Cb));
                if (p.Length == 0 || b.Length == 0) continue;
                var ratio = Med(p) / Med(b);
                md.AppendLine($"- {arm} {r.Payload}: {Cell(p)} vs {PartitionBaseline[arm]} {Cell(b)}, ratio {ratio:0.####}: " +
                    (Math.Abs(ratio - 1) <= .01 ? "**PASS**" : "**FAIL** (a difference to explain before deciding)"));
            }
        md.AppendLine();
    }

    private static void Revision7(StringBuilder md, Data d)
    {
        md.AppendLine("## REVISION 7 decision rule (L1-LP, the two-partition table)").AppendLine();
        if (!d.Of("L1-LP").Any())
        {
            md.AppendLine("L1-LP did not run.").AppendLine();
            return;
        }
        // REVISION 7 named Split's DeleteState mode (S-DS), which the library no longer has; Split is S-U, as docs/storage-layouts.md reads the rule.
        const string Split = "S-U";
        md.AppendLine("Split's control is S-U: the rule named S-DS, whose DeleteState mode the library no longer has.").AppendLine();
        md.AppendLine("| payload | retry | cb | moved-row failures | batches' messages republished | duplicates | WAL B/msg | claim p99 ms | L1-U WAL | S-U WAL | S-U claim p99 |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in d.Of("L1-LP").Select(r => (r.Payload, r.Retry, r.Cb)).Distinct().OrderBy(x => x.Payload).ThenBy(x => x.Retry).ThenBy(x => x.Cb))
            md.AppendLine($"| {r.Payload} | {r.Retry:P0} | {r.Cb} | {Cell(d.V("L1-LP", r.Payload, "moved_row_failures", r.Retry, r.Cb))} | " +
                $"{Cell(d.V("L1-LP", r.Payload, "moved_row_messages", r.Retry, r.Cb))} | {Cell(d.V("L1-LP", r.Payload, "duplicates", r.Retry, r.Cb))} | " +
                $"{Cell(d.V("L1-LP", r.Payload, "wal_bytes_per_msg", r.Retry, r.Cb))} | {Cell(d.V("L1-LP", r.Payload, "claim_p99_ms", r.Retry, r.Cb))} | " +
                $"{Cell(d.V("L1-U", r.Payload, "wal_bytes_per_msg", r.Retry, r.Cb))} | {Cell(d.V(Split, r.Payload, "wal_bytes_per_msg", r.Retry, r.Cb))} | " +
                $"{Cell(d.V(Split, r.Payload, "claim_p99_ms", r.Retry, r.Cb))} |");
        md.AppendLine();

        // Fixed rule: zero moved-row failures at ConcurrentBatches 8 (every L1-LP cell at cb 8), and at the same cell (profile M,
        // cb 8, 0% retries) WAL/msg >= 15% lower than both L1-U and Split with non-overlapping ranges and claim p99 <= 1.1x Split.
        var cb8 = d.Of("L1-LP").Where(r => r.Cb == 8 && r.Error is null).ToArray();
        var moved = cb8.Sum(r => r.M.GetValueOrDefault("moved_row_failures"));
        var clauses = new List<(string, Verdict)>
        {
            ("zero moved-row failures at ConcurrentBatches 8", cb8.Length == 0 ? Verdict.Missing("L1-LP at cb 8")
                : new Verdict(moved == 0 ? "PASS" : "FAIL", $"{moved} over {cb8.Length} run(s)")),
            ("WAL/msg >= 15% lower than L1-U, non-overlapping", Lower(d.V("L1-LP", M, "wal_bytes_per_msg", 0, 8), d.V("L1-U", M, "wal_bytes_per_msg", 0, 8), .15, "vs L1-U")),
            ("WAL/msg >= 15% lower than Split (S-U), non-overlapping", Lower(d.V("L1-LP", M, "wal_bytes_per_msg", 0, 8), d.V(Split, M, "wal_bytes_per_msg", 0, 8), .15, "vs S-U")),
            ("claim p99 <= 1.1x Split (S-U)", Ratio(d.V("L1-LP", M, "claim_p99_ms", 0, 8), d.V(Split, M, "claim_p99_ms", 0, 8), 1.1, "claim p99")),
            ("no loss or unexplained duplicate", Disqualified(d, "L1-LP") is { Length: > 0 } bad ? new Verdict("FAIL", bad) : new Verdict("PASS", "")),
        };
        var all = Verdict.All(clauses.Select(c => c.Item2).ToArray());
        Rule(md, "Rule (profile M, ConcurrentBatches 8, 0% retries)", clauses,
            all.Pass ? "**Document L1-LP as an alternative users may build themselves (never shipped in the library).**"
            : all.Insufficient ? "**Insufficient data.**" : "**Measured and rejected: the docs record the numbers above.**");
    }

    private static string Q(string value) => "\"" + value.Replace("\r", " ").Replace("\n", " ").Replace("\"", "'") + "\"";
}
