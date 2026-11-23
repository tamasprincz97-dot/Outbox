// E9: does a covering pending index with the payload (INCLUDE ... content) help the claim, would splitting immutable from
// mutable columns help, and how big are stored payloads? See README.md for the questions and how to read the results.
//
//   dotnet run -c Release --project benchmarks/Experiments/e9-include-split-size [-- options]
//
// Part A: index arms current / include / include-small at payload sizes x {json, random}: index-row-size probe, EXPLAIN
//         (ANALYZE, BUFFERS) of four claim shapes with a fresh and a stale visibility map, steady drain, isolated inserts.
// Part B: 'single' (library table) vs 'split' (immutable outbox_payloads + mutable outbox_state): producer inserts, drain,
//         concurrent end to end, WAL split by insert vs complete and by record vs full-page-image bytes, dead tuples and sizes.
// Part C: stored size of the library serializers' payloads (octet_length vs pg_column_size, compression, out of line).
// Every Part A/B trial is a fresh child process; per repetition all trials of both parts run in one shuffled order.
// Part C and the Part A probe measure sizes, not time, so they run once in the orchestrator.
// The harness TRUNCATEs outbox.outbox_messages in its own database and creates/drops tables in schema e9 there.
using CommunityToolkit.Diagnostics;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryPack;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Serialization.MessagePack;
using Experiments.Shared;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization.MemoryPack;

namespace E9.IncludeSplitSize;

internal sealed record Options(string[] Parts, int RepsA, int RepsB, int SecondsA, int SecondsB, int[] SizesA, string[] Kinds, int[] SizesB,
    int Backlog, int Churn, int Inserts, int Rows, int Producers, int Workers, bool FsyncTest);

internal sealed record IndexArm(string Name, string QualifiedName, string CreateSql);

internal sealed record Plan(double ExecMs, double Buffers, double HeapFetches, string Scan, string Json);

/// <summary>First run (cold kill bits and hint bits) and the median of all runs.</summary>
internal sealed record Explained(Plan First, double MedianMs, double MedianBuffers);

/// <summary>A WAL position: the insert LSN (text and bytes) and pg_stat_wal.wal_fpi at that moment.</summary>
internal sealed record WalMark(string Lsn, long Position, double StatFpis);

/// <summary>
/// WAL written between two marks. Bytes = insert-LSN difference (always). RecordBytes/FpiBytes = pg_walinspect's
/// pg_get_wal_stats record_size and fpi_size sums (NaN without the extension). Fpis = pg_stat_wal.wal_fpi delta (cluster
/// wide, as flushed by backends so far: approximate).
/// </summary>
internal sealed record Wal(double Bytes, double RecordBytes, double FpiBytes, double Fpis, string Source);

/// <summary>One Part A child process: one index arm, payload kind and size.</summary>
internal sealed class TrialA
{
    public int Trial { get; set; }
    public string Arm { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Size { get; set; }
    public int Rep { get; set; }
    public double ContentStoredBytes { get; set; }
    public string ContentStorage { get; set; } = "";
    public double IndexBytesFresh { get; set; }
    public double IndexBytesPerRowFresh { get; set; }
    public double HeapBytesPerRowFresh { get; set; }
    public double ToastBytesPerRowFresh { get; set; }
    public double MsgPerSec { get; set; }
    public double ReadP50Ms { get; set; }
    public double ReadP99Ms { get; set; }
    public double SampledClaimBuffers { get; set; } = double.NaN;
    public double WalBytesPerMsg { get; set; }
    public double WalNonFpiBytesPerMsg { get; set; }
    public double WalFpisDrain { get; set; }
    public double InsertP50Ms { get; set; }
    public double InsertP99Ms { get; set; }
    public double WalBytesPerInsert { get; set; }
    public double WalNonFpiBytesPerInsert { get; set; }
    public double WalFpisInsert { get; set; }
    public string WalSource { get; set; } = "";
    public double IndexBytesEnd { get; set; }
    public double HeapBytesEnd { get; set; }
    public double ToastBytesEnd { get; set; }
    public double TotalSeconds { get; set; }
}

/// <summary>One Part B child process: one table layout and payload size.</summary>
internal sealed class TrialB
{
    public int Trial { get; set; }
    public string Arm { get; set; } = "";
    public int Size { get; set; }
    public int Rep { get; set; }
    public int Rows { get; set; }
    public double ContentStoredBytes { get; set; }
    public string ContentStorage { get; set; } = "";
    public double InsertMsgPerSec { get; set; }
    public double InsertP50Ms { get; set; }
    public double InsertP99Ms { get; set; }
    public double WalBytesPerInsert { get; set; }
    public double WalNonFpiBytesPerInsert { get; set; }
    public double WalFpisInsert { get; set; }
    public double ClaimExecMs { get; set; }
    public double ClaimBuffers { get; set; }
    public string ClaimScan { get; set; } = "";
    public double DrainMsgPerSec { get; set; }
    public double DrainReadP50Ms { get; set; }
    public double DrainReadP99Ms { get; set; }
    public double WalBytesPerComplete { get; set; }
    public double WalNonFpiBytesPerComplete { get; set; }
    public double WalFpisComplete { get; set; }
    public double E2eCompletedPerSec { get; set; }
    public double E2eInsertedPerSec { get; set; }
    public double E2eInsertP99Ms { get; set; }
    public double E2eReadP99Ms { get; set; }
    public long E2eInserted { get; set; }
    public long E2eCompleted { get; set; }
    public double E2eWalBytes { get; set; }
    public double E2eWalNonFpiBytes { get; set; }
    public double E2eWalFpis { get; set; }
    /// <summary>E2E WAL per message operation: bytes / (inserted + completed).</summary>
    public double E2eWalBytesPerOp { get; set; }
    public double E2eWalNonFpiBytesPerOp { get; set; }
    public string WalSource { get; set; } = "";
    public long E2eBacklogEnd { get; set; }
    public double HeapBytes { get; set; }
    public double ToastBytes { get; set; }
    public double IndexBytes { get; set; }
    public double DeadTuples { get; set; }
    public double DeadTupleBytes { get; set; } = double.NaN;
    public string Detail { get; set; } = "";
    public double TotalSeconds { get; set; }
}

internal static class Program
{
    private const int TypeId = 9901, Batch = 100, ExplainRepeats = 5;
    private const string DatabaseName = "outbox_e9_include_split_size";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, WriteIndented = false
    };

    // The same server and credentials as E1 and benchmarks/Outbox.Comparisons; a separate database on it.
    private static string BaseConnection => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";

    // The library's own SQL, read from its internal OutboxLayoutSql.Single so the baseline cannot drift from the shipped code.
    private static string LibraryConst(string name)
    {
        const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public;
        var type = typeof(NpgsqlOutboxStore).Assembly.GetType("Princz.Outbox.Persistence.Npgsql.OutboxLayoutSql", throwOnError: true)!;
        var single = type.GetField("Single", Any | BindingFlags.Static)!.GetValue(null)!;
        return (string)type.GetProperty(name, Any | BindingFlags.Instance)!.GetValue(single)!;
    }
    private static readonly string LibReadSql = LibraryConst("FreshRead");
    private static readonly string LibCompleteSql = LibraryConst("Complete");

    private const string Predicate = "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL";
    // The fresh lane's predicate: every index arm and the 'simple' shape use it, so all of them can serve the library's claim.
    private const string FreshPredicate = Predicate + " AND next_retry_at IS NULL";
    private const string LockClause = " FOR NO KEY UPDATE SKIP LOCKED";
    private const string PendingIndexSql =
        $"""CREATE INDEX IF NOT EXISTS "IX_outbox_messages_fresh" ON outbox.outbox_messages (id) WHERE {FreshPredicate}""";

    private static readonly IndexArm[] IndexArms =
    [
        new("current", """outbox."IX_outbox_messages_fresh" """, PendingIndexSql),
        new("include", """outbox."IX_e9_pending_include" """,
            $"""CREATE INDEX "IX_e9_pending_include" ON outbox.outbox_messages (id) INCLUDE (type_id, retry_count, content) WHERE {FreshPredicate}"""),
        new("include-small", """outbox."IX_e9_pending_include_small" """,
            $"""CREATE INDEX "IX_e9_pending_include_small" ON outbox.outbox_messages (id) INCLUDE (type_id, retry_count) WHERE {FreshPredicate}"""),
    ];

    // Part A claim shapes. 'lib' is the library's FreshReadSql (the fresh lane); every arm's index carries its predicate,
    // so only octet_length(content) and the selected columns separate it from 'simple'. 'simple' is the shape of Milan Jovanović's claim (no retry filter; he orders by
    // occurred_on_utc alone; here that is id), which the 'include' index covers. Each with and without the row lock; a '-lock' shape is never
    // index-only (LockRows needs the ctid). Each shape runs on its own freshly seeded table (see RunTrialA).
    private static string Unlocked(string sql)
    {
        var trimmed = sql.TrimEnd();
        if (!trimmed.EndsWith(LockClause.Trim(), StringComparison.Ordinal)) ThrowHelper.ThrowInvalidOperationException("FreshReadSql no longer ends with the lock clause.");
        return trimmed[..^LockClause.Trim().Length].TrimEnd();
    }
    private static readonly string SimpleSql = $"""
        SELECT id, type_id, retry_count, content
        FROM outbox.outbox_messages
        WHERE {FreshPredicate}
        ORDER BY id LIMIT $1
        """;
    private static readonly (string Name, string Sql)[] ClaimShapes =
    [
        ("simple-nolock", SimpleSql),
        ("lib-nolock", Unlocked(LibReadSql)),
        ("simple-lock", SimpleSql + LockClause),
        ("lib-lock", LibReadSql),
    ];

    // Part B 'split' (this experiment's own tables, kept as measured). occurred_on_utc is duplicated into the state row so the
    // pending index ordered like the library's did then, (occurred_on_utc, id); the library now orders by id alone (time-ordered
    // ids are enforced) and has no occurred_on_utc. 8 bytes per state row.
    private const string SplitDdl = """
        CREATE SCHEMA IF NOT EXISTS e9;
        DROP TABLE IF EXISTS e9.outbox_state, e9.outbox_payloads;
        CREATE TABLE e9.outbox_payloads (
            id uuid PRIMARY KEY CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            occurred_on_utc timestamptz NOT NULL,
            type_id integer NOT NULL REFERENCES outbox.outbox_message_types(id),
            content bytea NOT NULL
        ) WITH (autovacuum_enabled = false, toast.autovacuum_enabled = false);
        CREATE TABLE e9.outbox_state (
            id uuid PRIMARY KEY REFERENCES e9.outbox_payloads(id),
            occurred_on_utc timestamptz NOT NULL,
            processed_on_utc timestamptz,
            error text,
            retry_count integer NOT NULL DEFAULT 0,
            next_retry_at timestamptz,
            failed_permanently_on_utc timestamptz
        ) WITH (autovacuum_enabled = false, toast.autovacuum_enabled = false);
        CREATE INDEX e9_state_pending ON e9.outbox_state (occurred_on_utc, id) WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL;
        CREATE INDEX e9_state_processed ON e9.outbox_state (processed_on_utc) WHERE processed_on_utc IS NOT NULL;
        CREATE INDEX e9_state_dead_letters ON e9.outbox_state (failed_permanently_on_utc, id) WHERE failed_permanently_on_utc IS NOT NULL;
        """;
    private const string SplitReadSql = """
        SELECT s.id, p.type_id, s.retry_count, octet_length(p.content), p.content
        FROM e9.outbox_state s
        JOIN e9.outbox_payloads p ON p.id = s.id
        WHERE s.processed_on_utc IS NULL AND s.failed_permanently_on_utc IS NULL
          AND (s.next_retry_at IS NULL OR s.next_retry_at <= clock_timestamp())
        ORDER BY s.occurred_on_utc, s.id LIMIT $1 FOR UPDATE OF s SKIP LOCKED
        """;
    private static readonly string SplitCompleteSql = Replaced(LibCompleteSql, "outbox.outbox_messages", "e9.outbox_state");

    private static string Replaced(string sql, string from, string to) =>
        sql.Contains(from, StringComparison.Ordinal) ? sql.Replace(from, to, StringComparison.Ordinal)
            : ThrowHelper.ThrowInvalidOperationException<string>($"Library SQL no longer mentions {from}.");

    // $2 (the time) is bound but unused: the library table has no time column, the time-ordered id carries it. Kept so the
    // single and split inserts share their parameters.
    private const string InsertSingleSql = "INSERT INTO outbox.outbox_messages(id, type_id, content, content_format, content_encoding) VALUES ($1, $3, $4, 4, 0)";
    private const string InsertPayloadSql = "INSERT INTO e9.outbox_payloads(id, occurred_on_utc, type_id, content) VALUES ($1, $2, $3, $4)";
    private const string InsertStateSql = "INSERT INTO e9.outbox_state(id, occurred_on_utc) VALUES ($1, $2)";

    private static string ProjectDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    public static async Task<int> Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = Inv;
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        int[] Ints(string name, string fallback) => Arg(name, fallback).Split(',').Select(x => int.Parse(x, Inv)).ToArray();
        int Int(string name, string fallback) => int.Parse(Arg(name, fallback), Inv);
        var o = new Options(
            Arg("--parts", "A,B,C").ToUpperInvariant().Split(','),
            Int("--reps-a", "2"), Int("--reps-b", "2"), Int("--seconds-a", "5"), Int("--seconds-b", "6"),
            Ints("--sizes-a", "150,1024,2048,4096,8192"), Arg("--kinds", "json,random").Split(','), Ints("--sizes-b", "150,1024,4096,16384"),
            Int("--backlog", "5000"), Int("--churn", "2000"), Int("--inserts", "500"), Int("--rows", "10000"),
            Int("--producers", "4"), Int("--workers", "2"), !args.Contains("--no-fsync-test"));
        if (o.RepsA < 1 || o.RepsB < 1 || o.SecondsA < 2 || o.SecondsB < 2 || o.Backlog < Batch || o.Churn >= o.Backlog || o.Rows < Batch ||
            o.Kinds.Any(k => k is not ("json" or "random")))
            ThrowHelper.ThrowArgumentOutOfRangeException(nameof(args), "Need reps >= 1, seconds >= 2, backlog >= 100, churn < backlog, rows >= 100, kinds in {json,random}.");
        var results = Path.GetFullPath(Arg("--results", Path.Combine(ProjectDir(), "results")));
        Directory.CreateDirectory(Path.Combine(results, "plans"));
        var trial = Arg("--trial", "");
        if (trial.StartsWith("A|", StringComparison.Ordinal)) return await RunTrialA(o, trial.Split('|'), results);
        if (trial.StartsWith("B|", StringComparison.Ordinal)) return await RunTrialB(o, trial.Split('|'), results);
        return await Orchestrate(args, o, results);
    }

    // ---------------------------------------------------------------- orchestrator

    private static async Task<int> Orchestrate(string[] args, Options o, string results)
    {
        var started = Stopwatch.StartNew();
        foreach (var file in new[] { "trials-a.csv", "trials-b.csv", "plans-a.csv", "probe-a.csv", "part-c.csv", "statements.csv", "relations.csv", "monitor.csv" })
            File.Delete(Path.Combine(results, file));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(results, "plans"), "*.json")) File.Delete(file);
        await File.WriteAllTextAsync(Path.Combine(results, "plans-a.csv"),
            "trial,arm,kind,size,rep,vm,shape,scan,heap_fetches_first,buffers_first,buffers_median,ms_median\n");
        Dictionary<string, object?> environment;
        var md = new StringBuilder();
        var all = new List<TrialA>();
        var allB = new List<TrialB>();
        List<string[]> probe = [];
        await using (var admin = await PrepareDatabase())
        {
            environment = await CollectEnvironment(admin, o);
            await File.WriteAllTextAsync(Path.Combine(results, "environment.json"),
                JsonSerializer.Serialize(environment, new JsonSerializerOptions(Json) { WriteIndented = true }));
            if (o.Parts.Contains("C"))
            {
                Console.WriteLine("Part C: stored payload sizes");
                md.Append(await RunPartC(admin, results));
            }
            if (o.Parts.Contains("A"))
            {
                Console.WriteLine("Part A probe: index row size limits");
                probe = await RunProbe(admin, o, results);
            }
        }

        // Infeasible (arm, kind, size) combinations fail at INSERT; they get no trial.
        var infeasible = probe.Where(p => p[6] != "ok").Select(p => $"{p[0]}|{p[1]}|{p[2]}").ToHashSet();
        var order = new Random(20261109);
        var plan = new List<string>();
        for (var rep = 0; rep < Math.Max(o.RepsA, o.RepsB); rep++)
        {
            var round = new List<string>();
            if (o.Parts.Contains("A") && rep < o.RepsA)
                foreach (var arm in IndexArms)
                    foreach (var kind in o.Kinds)
                        foreach (var size in o.SizesA)
                            if (!infeasible.Contains($"{arm.Name}|{kind}|{size}"))
                                round.Add($"A|{arm.Name}|{kind}|{size}|{rep}");
            if (o.Parts.Contains("B") && rep < o.RepsB)
                foreach (var arm in new[] { "single", "split" })
                    foreach (var size in o.SizesB)
                        round.Add($"B|{arm}|{size}|{rep}");
            plan.AddRange(round.OrderBy(_ => order.Next()));
        }

        try
        {
            for (var i = 0; i < plan.Count; i++)
            {
                var spec = $"{plan[i]}|{i}";
                var eta = i == 0 ? "?" : TimeSpan.FromSeconds(started.Elapsed.TotalSeconds / i * (plan.Count - i)).ToString(@"hh\:mm\:ss", Inv);
                Console.WriteLine($"[{i + 1}/{plan.Count}] {plan[i]} (ETA {eta})");
                string json;
                try { json = await RunChild(args, spec); }
                catch (InvalidOperationException ex)
                {
                    // One failed trial must not lose the rest of the run; it is listed in the log and left out of the tables.
                    Console.WriteLine($"    SKIPPED: {ex.Message}");
                    continue;
                }
                if (spec[0] == 'A')
                {
                    var r = JsonSerializer.Deserialize<TrialA>(json, Json)!;
                    all.Add(r);
                    await AppendCsv(Path.Combine(results, "trials-a.csv"), r);
                }
                else
                {
                    var r = JsonSerializer.Deserialize<TrialB>(json, Json)!;
                    allB.Add(r);
                    await AppendCsv(Path.Combine(results, "trials-b.csv"), r);
                }
            }
        }
        finally
        {
            // Leave the database in the library's shape.
            await using var restore = NpgsqlDataSource.Create(Connection(2));
            await SetIndexes(restore, IndexArms[0]);
            await Exec(restore, "ALTER TABLE outbox.outbox_messages RESET (autovacuum_enabled, toast.autovacuum_enabled)");
            await Exec(restore, "DROP TABLE IF EXISTS e9.outbox_state, e9.outbox_payloads, e9.compress_probe");
        }
        await File.WriteAllTextAsync(Path.Combine(results, "summary.md"),
            Summary(o, environment, md.ToString(), probe, all, await LoadPlans(Path.Combine(results, "plans-a.csv")), allB, started.Elapsed));
        Console.WriteLine($"Done in {started.Elapsed:hh\\:mm\\:ss}. Wrote {results}");
        return 0;
    }

    private static async Task<string> RunChild(string[] args, string spec)
    {
        var host = Environment.ProcessPath!;
        var info = new ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--trial");
        info.ArgumentList.Add(spec);
        using var process = Process.Start(info)!;
        string? result = null;
        while (await process.StandardOutput.ReadLineAsync() is { } line)
            if (line.StartsWith("E9RESULT ", StringComparison.Ordinal)) result = line[9..];
            else Console.WriteLine("    " + line);
        await process.WaitForExitAsync();
        if (process.ExitCode != 0 || result is null)
            ThrowHelper.ThrowInvalidOperationException($"Trial {spec} failed with exit code {process.ExitCode}.");
        return result;
    }

    private static string Connection(int maxPool, string? database = DatabaseName) =>
        new NpgsqlConnectionStringBuilder(BaseConnection)
        {
            Database = database, MaxPoolSize = maxPool, ApplicationName = "e9-include-split-size", CommandTimeout = 600
        }.ConnectionString;

    private static async Task<NpgsqlDataSource> PrepareDatabase()
    {
        await using (var server = NpgsqlDataSource.Create(BaseConnection))
            if (await Scalar(server, "SELECT 1 FROM pg_database WHERE datname = $1", DatabaseName) is null)
                await Exec(server, $"CREATE DATABASE {DatabaseName}");
        var source = NpgsqlDataSource.Create(Connection(4));
        // The production migrations, as in E1 and benchmarks/Outbox.Tuning/TuningDatabase.cs.
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(source).Options))
            await context.Database.MigrateAsync();
        await Exec(source, """
            INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ($1, 'E9.IncludeSplitSize.Event')
            ON CONFLICT DO NOTHING
            """, TypeId);
        await Exec(source, "CREATE SCHEMA IF NOT EXISTS e9");
        try { await Exec(source, "CREATE EXTENSION IF NOT EXISTS pgstattuple"); }
        catch (PostgresException e) { Console.WriteLine($"pgstattuple unavailable ({e.SqlState}); dead tuples fall back to pg_stat_user_tables.n_dead_tup."); }
        try { await Exec(source, "CREATE EXTENSION IF NOT EXISTS pg_walinspect"); }
        catch (PostgresException e) { Console.WriteLine($"pg_walinspect unavailable ({e.SqlState}); WAL is not split into record and full-page-image bytes (FPI count from pg_stat_wal only)."); }
        return source;
    }

    private static async Task<Dictionary<string, object?>> CollectEnvironment(NpgsqlDataSource admin, Options o)
    {
        var settings = new Dictionary<string, string>();
        await using (var command = admin.CreateCommand("""
            SELECT name, setting || coalesce(' ' || unit, '') FROM pg_settings
            WHERE name IN ('synchronous_commit','fsync','full_page_writes','wal_level','wal_compression','shared_buffers',
              'effective_cache_size','work_mem','checkpoint_timeout','max_wal_size','random_page_cost','autovacuum',
              'jit','max_connections','huge_pages','default_toast_compression','block_size','server_version_num')
            """))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) settings[reader.GetString(0)] = reader.GetString(1);
        if (settings.GetValueOrDefault("synchronous_commit") != "on" || settings.GetValueOrDefault("fsync") != "on")
            Console.WriteLine("WARNING: synchronous_commit or fsync is not on; commit costs are not representative.");

        var port = new NpgsqlConnectionStringBuilder(BaseConnection).Port;
        var container = (await Tool("docker", 15000, "ps", "--filter", $"publish={port}", "--format", "{{.Names}}"))?.Trim().Split('\n')[0].Trim();
        string? fsyncTest = null;
        if (o.FsyncTest && !string.IsNullOrEmpty(container))
            fsyncTest = await Tool("docker", 120000, "exec", container, "sh", "-c", "cd /tmp && pg_test_fsync -s 1");
        return new()
        {
            ["utc"] = DateTimeOffset.UtcNow,
            ["cpu"] = CpuModel(),
            ["logicalCores"] = Environment.ProcessorCount,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            ["runtime"] = Environment.Version.ToString(),
            ["hostMemoryBytes"] = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            ["npgsql"] = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString(),
            ["library"] = typeof(NpgsqlOutboxStore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            ["gitHead"] = (await Tool("git", 10000, "-C", ProjectDir(), "rev-parse", "HEAD"))?.Trim(),
            ["gitDirty"] = !string.IsNullOrWhiteSpace(await Tool("git", 10000, "-C", ProjectDir(), "status", "--porcelain")),
            ["postgres"] = await Scalar(admin, "SELECT version()"),
            ["pgSettings"] = settings,
            ["pgstattuple"] = await Scalar(admin, "SELECT extversion FROM pg_extension WHERE extname = 'pgstattuple'"),
            ["pgWalinspect"] = await Scalar(admin, "SELECT extversion FROM pg_extension WHERE extname = 'pg_walinspect'"),
            ["dockerContainer"] = container,
            ["dockerContainerLimits"] = string.IsNullOrEmpty(container) ? null : (await Tool("docker", 15000, "inspect", "-f",
                "image={{.Config.Image}} nanoCpus={{.HostConfig.NanoCpus}} memory={{.HostConfig.Memory}} cpuset={{.HostConfig.CpusetCpus}}", container))?.Trim(),
            ["dockerEngine"] = (await Tool("docker", 15000, "info", "--format", "ncpu={{.NCPU}} memTotal={{.MemTotal}} os={{.OperatingSystem}} server={{.ServerVersion}}"))?.Trim(),
            ["pgTestFsync"] = fsyncTest,
            ["options"] = o,
            ["libReadSql"] = LibReadSql,
            ["libCompleteSql"] = LibCompleteSql,
            ["claimShapes"] = ClaimShapes.ToDictionary(s => s.Name, s => s.Sql),
            ["indexArms"] = IndexArms.ToDictionary(a => a.Name, a => a.CreateSql),
            ["splitDdl"] = SplitDdl,
            ["splitReadSql"] = SplitReadSql,
            ["splitCompleteSql"] = SplitCompleteSql,
        };
    }

    private static string? CpuModel()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string;
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim();
        }
        catch (Exception e) { return "unknown: " + e.Message; }
    }

    private static async Task<string?> Tool(string file, int timeoutMs, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            using var timeout = new CancellationTokenSource(timeoutMs);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? await output : null;
        }
        catch (Exception) { return null; } // best effort: environment evidence only
    }

    // ---------------------------------------------------------------- payloads

    private static readonly string[] Words =
        ["alpha", "harbor", "copper", "meadow", "lantern", "quartz", "summit", "willow", "ember", "falcon", "granite", "orchid",
         "pioneer", "river", "saffron", "timber", "velvet", "zephyr", "beacon", "cobalt"];

    /// <summary>Order-line-like JSON text cut to exactly <paramref name="size"/> bytes (ASCII). Valid JSON does not matter for bytea.</summary>
    private static byte[] JsonPayload(int size)
    {
        var r = new Random(size);
        var sb = new StringBuilder("""{"orderId":"0f8fad5b-d9cb-469f-a165-70867728950e","customer":"customer-4711","currency":"EUR","lines":[""");
        while (sb.Length < size)
            sb.Append(Inv, $$"""{"sku":"SKU-{{r.Next(1_000_000):D6}}","name":"{{Words[r.Next(Words.Length)]}} {{Words[r.Next(Words.Length)]}}","quantity":{{r.Next(1, 20)}},"unitPrice":{{r.Next(100, 99_999) / 100.0:F2}},"warehouse":"{{Words[r.Next(Words.Length)]}}"},""");
        return Encoding.ASCII.GetBytes(sb.ToString(0, size));
    }

    private static byte[] RandomPayload(int size)
    {
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Payload(string kind, int size) => kind == "json" ? JsonPayload(size) : RandomPayload(size);

    /// <summary>
    /// What PostgreSQL's TOAST compressor makes of these bytes. The toaster only runs for rows over TOAST_TUPLE_THRESHOLD
    /// (~2 KB), so a 2,100-byte PLAIN pad forces it; content is MAIN, so it is compressed in place and moved out of line only
    /// past ~8 KB. Returns the stored size and the method (null = stored uncompressed: pglz needs 25 % savings).
    /// </summary>
    private static async Task<(int Stored, string? Method)> CompressedSize(NpgsqlDataSource admin, byte[] content)
    {
        await Exec(admin, """
            CREATE TABLE IF NOT EXISTS e9.compress_probe (pad bytea, content bytea) WITH (toast_tuple_target = 128);
            ALTER TABLE e9.compress_probe ALTER COLUMN pad SET STORAGE PLAIN, ALTER COLUMN content SET STORAGE MAIN;
            TRUNCATE e9.compress_probe
            """);
        await Exec(admin, "INSERT INTO e9.compress_probe(pad, content) VALUES (convert_to(repeat('x', 2100), 'UTF8'), $1)", content);
        await using var command = admin.CreateCommand("SELECT pg_column_size(content), pg_column_compression(content) FROM e9.compress_probe");
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    // ---------------------------------------------------------------- Part C: stored payload sizes

    private static async Task<string> RunPartC(NpgsqlDataSource admin, string results)
    {
        var externalSql = await ToastedSql(admin);
        var serializers = new (string Name, IOutboxSerializer Serializer)[]
        {
            ("SystemTextJson", new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web))),
            ("MessagePack", MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: false)),
            ("MessagePack+LZ4", MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: true)),
            ("MemoryPack", new MemoryPackOutboxSerializer()),
        };
        var rows = new List<(string Group, string Label, string Codec, byte[] Bytes)>();
        foreach (var (shape, lines, notes) in new[] { ("small", 1, 0), ("medium", 12, 300), ("large", 80, 1500) })
        {
            var order = OrderPlaced.Create(lines, notes);
            foreach (var (name, serializer) in serializers) rows.Add(("event", shape, name, serializer.Serialize(order).Content));
            rows.Add(("event", shape, "random bytes (JSON length)", RandomPayload(rows.First(r => r.Label == shape && r.Codec == "SystemTextJson").Bytes.Length)));
        }
        for (var n = 1824; n <= 2208; n += 16)
        {
            rows.Add(("sweep", n.ToString(Inv), "json", JsonPayload(n)));
            rows.Add(("sweep", n.ToString(Inv), "random", RandomPayload(n)));
        }

        var csv = new StringBuilder("group,label,codec,octet_length,pg_column_size,compression,out_of_line,toast_compressed_size,toast_compression\n");
        var measured = new List<(string Group, string Label, string Codec, int Octets, int Stored, string? Method, bool? External, int Compressed, string? CompressedMethod)>();
        foreach (var (group, label, codec, bytes) in rows)
        {
            // One fresh pending row in the library table: the other columns are what a just-written message carries.
            await Exec(admin, "TRUNCATE outbox.outbox_messages");
            await Exec(admin, InsertSingleSql, Guid.CreateVersion7(), DateTime.UtcNow, TypeId, bytes);
            await using var command = admin.CreateCommand(
                $"SELECT octet_length(content), pg_column_size(content), pg_column_compression(content), {externalSql} FROM outbox.outbox_messages");
            int octets, stored;
            string? method;
            bool? external;
            await using (var reader = await command.ExecuteReaderAsync())
            {
                await reader.ReadAsync();
                (octets, stored) = (reader.GetInt32(0), reader.GetInt32(1));
                method = reader.IsDBNull(2) ? null : reader.GetString(2);
                external = reader.IsDBNull(3) ? null : reader.GetBoolean(3);
            }
            var (compressed, compressedMethod) = await CompressedSize(admin, bytes);
            measured.Add((group, label, codec, octets, stored, method, external, compressed, compressedMethod));
            csv.Append(Inv, $"{group},{label},{codec},{octets},{stored},{method ?? "none"},{(external is null ? "unknown" : external.Value ? "yes" : "no")},{compressed},{compressedMethod ?? "none"}\n");
        }
        await Exec(admin, "TRUNCATE outbox.outbox_messages");
        await File.WriteAllTextAsync(Path.Combine(results, "part-c.csv"), csv.ToString());

        var md = new StringBuilder();
        void Line(string text = "") => md.Append(text).Append('\n');
        string Ext(bool? e) => e is null ? "unknown" : e.Value ? "yes" : "no";
        Line("## Part C: stored payload sizes");
        Line();
        Line("Each payload is one fresh pending row in `outbox.outbox_messages` (other columns as just written). `pg_column_size` is what the heap stores " +
             "(after compression, or the out-of-line size); compression is `pg_column_compression`; out of line is `pg_column_toast_chunk_id IS NOT NULL` (PostgreSQL 17+). " +
             "'If compressed' is what the TOAST compressor makes of the same bytes when forced (see README): what the row would store once it crosses the threshold, " +
             "and what an index INCLUDE of the column would hold (indexes compress values over ~512 B).");
        Line();
        Line("| Event | Serializer | Bytes | Stored (pg_column_size) | Compression | Out of line | If compressed |");
        Line("|---|---|---:|---:|---|---|---:|");
        foreach (var m in measured.Where(m => m.Group == "event"))
            Line($"| {m.Label} | {m.Codec} | {m.Octets:N0} | {m.Stored:N0} | {m.Method ?? "none"} | {Ext(m.External)} | {m.Compressed:N0} ({m.CompressedMethod ?? "not compressible"}) |");
        Line();
        Line("Threshold sweep (content bytes of a fresh pending row; the toaster runs when the whole row exceeds TOAST_TUPLE_THRESHOLD, ~2032 B on 8 KiB pages):");
        Line();
        Line("| Content bytes | JSON stored | JSON compression | JSON out of line | Random stored | Random compression | Random out of line |");
        Line("|---:|---:|---|---|---:|---|---|");
        foreach (var g in measured.Where(m => m.Group == "sweep").GroupBy(m => m.Label))
        {
            var j = g.Single(m => m.Codec == "json");
            var x = g.Single(m => m.Codec == "random");
            Line($"| {g.Key} | {j.Stored:N0} | {j.Method ?? "none"} | {Ext(j.External)} | {x.Stored:N0} | {x.Method ?? "none"} | {Ext(x.External)} |");
        }
        Line();
        var firstJson = measured.FirstOrDefault(m => m.Group == "sweep" && m.Codec == "json" && m.Stored < m.Octets);
        var firstRandom = measured.FirstOrDefault(m => m.Group == "sweep" && m.Codec == "random" && m.External == true);
        Line($"- First JSON size stored compressed: {(firstJson.Label is null ? "none in the sweep" : firstJson.Label + " B")}. " +
             $"First random size moved out of line: {(firstRandom.Label is null ? "none in the sweep (or unknown before PostgreSQL 17)" : firstRandom.Label + " B")}.");
        Line();
        return md.ToString();
    }

    // ---------------------------------------------------------------- Part A probe: does one row fit each index?

    private static async Task<List<string[]>> RunProbe(NpgsqlDataSource admin, Options o, string results)
    {
        var rows = new List<string[]>();
        await Exec(admin, "TRUNCATE outbox.outbox_messages");
        foreach (var kind in o.Kinds)
            foreach (var size in o.SizesA)
            {
                var payload = Payload(kind, size);
                var (compressed, method) = await CompressedSize(admin, payload);
                foreach (var arm in IndexArms)
                {
                    await using var connection = await admin.OpenConnectionAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    string outcome;
                    var stored = "";
                    try
                    {
                        foreach (var drop in IndexArms)
                            await Run(connection, $"DROP INDEX IF EXISTS {drop.QualifiedName}");
                        await Run(connection, arm.CreateSql);
                        await Run(connection, InsertSingleSql, Guid.CreateVersion7(), DateTime.UtcNow, TypeId, payload);
                        await using var command = new NpgsqlCommand("SELECT pg_column_size(content) FROM outbox.outbox_messages", connection);
                        stored = Convert.ToString(await command.ExecuteScalarAsync(), Inv)!;
                        outcome = "ok";
                    }
                    catch (PostgresException e)
                    {
                        // e.g. 54000 "index row size N exceeds btree version 4 maximum 2704 for index ...": N is the compressed index tuple.
                        outcome = $"{e.SqlState}: {e.MessageText}";
                    }
                    await transaction.RollbackAsync();
                    rows.Add([arm.Name, kind, size.ToString(Inv), stored, compressed.ToString(Inv), method ?? "none", outcome]);
                }
            }
        await SetIndexes(admin, IndexArms[0]);
        await File.WriteAllTextAsync(Path.Combine(results, "probe-a.csv"),
            "arm,kind,size,heap_stored,toast_compressed_size,toast_compression,outcome\n" +
            string.Concat(rows.Select(r => string.Join(',', r.Select(f => f.Replace(',', ';'))) + "\n")));
        return rows;
    }

    private static async Task Run(NpgsqlConnection connection, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync();
    }

    // ---------------------------------------------------------------- Part A trial (child process)

    private static async Task<int> RunTrialA(Options o, string[] spec, string results)
    {
        var total = Stopwatch.StartNew();
        var arm = IndexArms.Single(a => a.Name == spec[1]);
        var r = new TrialA
        {
            Arm = arm.Name, Kind = spec[2], Size = int.Parse(spec[3], Inv), Rep = int.Parse(spec[4], Inv), Trial = int.Parse(spec[5], Inv)
        };
        var payload = Payload(r.Kind, r.Size);
        await using var admin = NpgsqlDataSource.Create(Connection(4));
        const string Table = "outbox.outbox_messages";

        // 1. This arm's pending index; autovacuum off so the stale state stays stale.
        await Exec(admin, $"ALTER TABLE {Table} SET (autovacuum_enabled = false, toast.autovacuum_enabled = false)");
        // Empty first: the previous trial's rows (another size or kind) may not fit this arm's index.
        await Exec(admin, $"TRUNCATE {Table}");
        await SetIndexes(admin, arm);

        // A fresh backlog, VACUUMed (visibility map fresh: all-visible, hint bits set, no dead entries). Stale adds churn
        // without VACUUM: the oldest rows complete (the queue head, where the claim starts) and as many new rows arrive at the
        // tail, as between two autovacuums. ANALYZE keeps the planner's row counts current; it does not set visibility-map bits.
        async Task Seed(bool stale)
        {
            await Exec(admin, $"TRUNCATE {Table}");
            await Exec(admin, $"""
                INSERT INTO {Table}(id, type_id, content)
                SELECT (lpad(to_hex(floor(extract(epoch FROM now() - interval '10 minutes' + g * (interval '10 minutes' / $3)) * 1000)::bigint), 12, '0') || substr(replace(gen_random_uuid()::text, '-', ''), 13))::uuid, $1, $2
                FROM generate_series(1, $3) g
                """, TypeId, payload, o.Backlog);
            await Exec(admin, $"VACUUM (ANALYZE) {Table}");
            if (!stale) return;
            await Exec(admin, $"""
                UPDATE {Table} SET processed_on_utc = clock_timestamp()
                WHERE id IN (SELECT id FROM {Table} WHERE {Predicate} ORDER BY id LIMIT $1)
                """, o.Churn);
            await Exec(admin, $"""
                INSERT INTO {Table}(id, type_id, content)
                SELECT (lpad(to_hex(floor(extract(epoch FROM clock_timestamp() + g * interval '1 microsecond') * 1000)::bigint), 12, '0') || substr(replace(gen_random_uuid()::text, '-', ''), 13))::uuid, $1, $2 FROM generate_series(1, $3) g
                """, TypeId, payload, o.Churn);
            await Exec(admin, $"ANALYZE {Table}");
        }

        // 2. Sizes right after seeding: the cross-arm comparison (same rows, same state in every arm).
        await Seed(stale: false);
        (r.ContentStoredBytes, r.ContentStorage) = await ContentStorage(admin, Table);
        r.IndexBytesFresh = await RelationBytes(admin, arm.QualifiedName);
        r.IndexBytesPerRowFresh = r.IndexBytesFresh / o.Backlog;
        var (heapFresh, toastFresh, _) = await TableBytes(admin, Table);
        (r.HeapBytesPerRowFresh, r.ToastBytesPerRowFresh) = (heapFresh / o.Backlog, toastFresh / o.Backlog);

        // 3. Plans. Every shape gets its own freshly seeded (and, for stale, freshly churned) table, so no shape inherits the
        //    hint bits, kill bits or aborted row-lock xmax that an earlier shape's EXPLAINs left behind.
        var planCsv = new StringBuilder();
        foreach (var vm in new[] { "fresh", "stale" })
            foreach (var (shape, sql) in ClaimShapes)
            {
                await Seed(vm == "stale");
                var e = await Explain(admin, sql);
                planCsv.Append(Inv, $"{r.Trial},{r.Arm},{r.Kind},{r.Size},{r.Rep},{vm},{shape},{e.First.Scan.Replace(',', ';')},{e.First.HeapFetches},{e.First.Buffers},{e.MedianBuffers},{e.MedianMs:F4}\n");
                if (r.Rep == 0)
                    await File.WriteAllTextAsync(Path.Combine(results, "plans", $"A-{r.Arm}-{r.Kind}-{r.Size}-{vm}-{shape}.json"), e.First.Json);
            }
        await File.AppendAllTextAsync(Path.Combine(results, "plans-a.csv"), planCsv.ToString());

        // 4. Steady drain like E1, from a stale state: claim (library FreshReadSql) + library CompleteSql + COMMIT, then refill.
        await Seed(stale: true);
        await Exec(admin, $"VACUUM (ANALYZE) {Table}");
        var statements = await PgDiagnostics.ResetStatementsAsync(admin);
        await Checkpoint(admin);
        var walBefore = await WalStart(admin);
        var clock = Stopwatch.StartNew();
        var stats = Enumerable.Range(0, o.Workers).Select(_ => new WorkerStats()).ToArray();
        await using (var workers = NpgsqlDataSource.Create(Connection(o.Workers)))
            await Task.WhenAll(stats.Select((s, w) => Worker(workers, LibReadSql, LibCompleteSql, s, clock, TimeSpan.FromSeconds(o.SecondsA),
                stopWhenEmpty: false, refill: payload, sample: w == 0)));
        var seconds = clock.Elapsed.TotalSeconds;
        var wal = await WalSince(admin, walBefore);
        var reads = stats.SelectMany(s => s.Reads).Order().ToArray();
        var completed = stats.Sum(s => s.Completed);
        r.MsgPerSec = completed / seconds;
        r.ReadP50Ms = Quantile(reads, 0.5);
        r.ReadP99Ms = Quantile(reads, 0.99);
        r.SampledClaimBuffers = Median(stats[0].SampledBuffers.ToArray());
        r.WalBytesPerMsg = wal.Bytes / Math.Max(1.0, completed);
        r.WalNonFpiBytesPerMsg = wal.RecordBytes / Math.Max(1.0, completed);
        r.WalFpisDrain = wal.Fpis;
        r.WalSource = wal.Source;

        // 5. Insert cost alone: single-row autocommit INSERTs from one connection after a CHECKPOINT.
        await Checkpoint(admin);
        var inserts = new List<double>(o.Inserts);
        walBefore = await WalStart(admin);
        await using (var connection = await admin.OpenConnectionAsync())
        {
            var id = new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid };
            var at = new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz };
            await using var insert = new NpgsqlCommand(InsertSingleSql, connection)
            {
                Parameters =
                {
                    id, at, new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = TypeId },
                    new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = payload },
                }
            };
            await insert.PrepareAsync();
            for (var i = 0; i < o.Inserts; i++)
            {
                id.TypedValue = Guid.CreateVersion7();
                at.TypedValue = DateTime.UtcNow;
                var start = Stopwatch.GetTimestamp();
                await insert.ExecuteNonQueryAsync();
                inserts.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }
        wal = await WalSince(admin, walBefore);
        var sortedInserts = inserts.Order().ToArray();
        r.InsertP50Ms = Quantile(sortedInserts, 0.5);
        r.InsertP99Ms = Quantile(sortedInserts, 0.99);
        r.WalBytesPerInsert = wal.Bytes / o.Inserts;
        r.WalNonFpiBytesPerInsert = wal.RecordBytes / o.Inserts;
        r.WalFpisInsert = wal.Fpis;

        // 6. Sizes at the end (no VACUUM since the drain).
        r.IndexBytesEnd = await RelationBytes(admin, arm.QualifiedName);
        var (heap, toast, _) = await TableBytes(admin, Table);
        (r.HeapBytesEnd, r.ToastBytesEnd) = (heap, toast);
        var run = string.Join('|', spec);
        await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(results, "statements.csv"), run);
        await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(results, "relations.csv"), run);
        await Exec(admin, $"ALTER TABLE {Table} RESET (autovacuum_enabled, toast.autovacuum_enabled)");

        r.TotalSeconds = total.Elapsed.TotalSeconds;
        Console.WriteLine("E9RESULT " + JsonSerializer.Serialize(r, Json));
        return 0;
    }

    // ---------------------------------------------------------------- Part B trial (child process)

    private static async Task<int> RunTrialB(Options o, string[] spec, string results)
    {
        var total = Stopwatch.StartNew();
        var r = new TrialB { Arm = spec[1], Size = int.Parse(spec[2], Inv), Rep = int.Parse(spec[3], Inv), Trial = int.Parse(spec[4], Inv), Rows = o.Rows };
        var split = r.Arm == "split";
        var payload = JsonPayload(r.Size);
        var readSql = split ? SplitReadSql : LibReadSql;
        var completeSql = split ? SplitCompleteSql : LibCompleteSql;
        string[] tables = split ? ["e9.outbox_payloads", "e9.outbox_state"] : ["outbox.outbox_messages"];
        var stateTable = tables[^1];
        await using var admin = NpgsqlDataSource.Create(Connection(4));

        // 0. Fresh tables, autovacuum off on them so dead tuples and sizes reflect exactly this workload.
        await Exec(admin, "DROP TABLE IF EXISTS e9.outbox_state, e9.outbox_payloads");
        await Exec(admin, "TRUNCATE outbox.outbox_messages");
        await SetIndexes(admin, IndexArms[0]);
        if (split) await Exec(admin, SplitDdl);
        else await Exec(admin, "ALTER TABLE outbox.outbox_messages SET (autovacuum_enabled = false, toast.autovacuum_enabled = false)");

        await using var producers = NpgsqlDataSource.Create(Connection(o.Producers));
        await using var workers = NpgsqlDataSource.Create(Connection(o.Workers));
        var statements = await PgDiagnostics.ResetStatementsAsync(admin);

        // 1. Producers insert o.Rows messages, one transaction each.
        await Checkpoint(admin);
        var walBefore = await WalStart(admin);
        var issued = 0;
        var clock = Stopwatch.StartNew();
        var latencies = Enumerable.Range(0, o.Producers).Select(_ => new List<double>()).ToArray();
        await Task.WhenAll(latencies.Select(l => Producer(producers, split, payload, () => Interlocked.Increment(ref issued) <= o.Rows, l)));
        r.InsertMsgPerSec = o.Rows / clock.Elapsed.TotalSeconds;
        var wal = await WalSince(admin, walBefore);
        r.WalBytesPerInsert = wal.Bytes / o.Rows;
        r.WalNonFpiBytesPerInsert = wal.RecordBytes / o.Rows;
        r.WalFpisInsert = wal.Fpis;
        r.WalSource = wal.Source;
        var sorted = latencies.SelectMany(l => l).Order().ToArray();
        r.InsertP50Ms = Quantile(sorted, 0.5);
        r.InsertP99Ms = Quantile(sorted, 0.99);
        // How one payload is stored: the payloads table for split, the library table for single.
        (r.ContentStoredBytes, r.ContentStorage) = await ContentStorage(admin, tables[0]);

        // 2. The claim's plan with the full backlog.
        foreach (var table in tables) await Exec(admin, $"ANALYZE {table}");
        var claim = await Explain(admin, readSql);
        (r.ClaimExecMs, r.ClaimBuffers, r.ClaimScan) = (claim.MedianMs, claim.MedianBuffers, claim.First.Scan);
        if (r.Rep == 0) await File.WriteAllTextAsync(Path.Combine(results, "plans", $"B-{r.Arm}-{r.Size}-claim.json"), claim.First.Json);

        // 3. Drain the backlog to empty: claim + complete + COMMIT, no refill.
        await Checkpoint(admin);
        walBefore = await WalStart(admin);
        clock.Restart();
        var stats = Enumerable.Range(0, o.Workers).Select(_ => new WorkerStats()).ToArray();
        await Task.WhenAll(stats.Select(s => Worker(workers, readSql, completeSql, s, clock, TimeSpan.FromMinutes(10), stopWhenEmpty: true, refill: null, sample: false)));
        var drained = stats.Sum(s => s.Completed);
        r.DrainMsgPerSec = drained / clock.Elapsed.TotalSeconds;
        wal = await WalSince(admin, walBefore);
        r.WalBytesPerComplete = wal.Bytes / Math.Max(1.0, drained);
        r.WalNonFpiBytesPerComplete = wal.RecordBytes / Math.Max(1.0, drained);
        r.WalFpisComplete = wal.Fpis;
        var reads = stats.SelectMany(s => s.Reads).Order().ToArray();
        r.DrainReadP50Ms = Quantile(reads, 0.5);
        r.DrainReadP99Ms = Quantile(reads, 0.99);
        if (drained != o.Rows) Console.WriteLine($"WARNING: drained {drained} of {o.Rows} rows.");

        // 4. End to end: producers and workers together for o.SecondsB.
        await Checkpoint(admin);
        walBefore = await WalStart(admin);
        clock.Restart();
        var duration = TimeSpan.FromSeconds(o.SecondsB);
        var e2eLatencies = Enumerable.Range(0, o.Producers).Select(_ => new List<double>()).ToArray();
        var e2eStats = Enumerable.Range(0, o.Workers).Select(_ => new WorkerStats()).ToArray();
        await Task.WhenAll(
            e2eLatencies.Select(l => Producer(producers, split, payload, () => clock.Elapsed < duration, l))
                .Concat(e2eStats.Select(s => Worker(workers, readSql, completeSql, s, clock, duration, stopWhenEmpty: false, refill: null, sample: false))));
        var e2eSeconds = clock.Elapsed.TotalSeconds;
        wal = await WalSince(admin, walBefore);
        r.E2eCompleted = e2eStats.Sum(s => s.Completed);
        r.E2eInserted = e2eLatencies.Sum(l => l.Count);
        r.E2eCompletedPerSec = r.E2eCompleted / e2eSeconds;
        r.E2eInsertedPerSec = r.E2eInserted / e2eSeconds;
        r.E2eInsertP99Ms = Quantile(e2eLatencies.SelectMany(l => l).Order().ToArray(), 0.99);
        r.E2eReadP99Ms = Quantile(e2eStats.SelectMany(s => s.Reads).Order().ToArray(), 0.99);
        // Inserted and completed counts differ (the backlog grows or shrinks), so WAL is reported raw and per operation
        // (insert or complete), never per completed message alone; the insert and drain phases above give each side apart.
        (r.E2eWalBytes, r.E2eWalNonFpiBytes, r.E2eWalFpis) = (wal.Bytes, wal.RecordBytes, wal.Fpis);
        var ops = Math.Max(1.0, r.E2eInserted + r.E2eCompleted);
        r.E2eWalBytesPerOp = wal.Bytes / ops;
        r.E2eWalNonFpiBytesPerOp = wal.RecordBytes / ops;
        r.E2eBacklogEnd = Convert.ToInt64(await Scalar(admin, $"SELECT count(*) FROM {stateTable} WHERE {Predicate}"), Inv);

        // 5. Dead tuples and sizes. Worker backends flush their statistics on exit; the fallback counter needs that.
        await Task.Delay(1500);
        var detail = new List<string>();
        foreach (var table in tables)
        {
            var (heap, toast, indexes) = await TableBytes(admin, table);
            var (dead, deadBytes) = await DeadTuples(admin, table);
            r.HeapBytes += heap;
            r.ToastBytes += toast;
            r.IndexBytes += indexes;
            r.DeadTuples += dead;
            r.DeadTupleBytes = double.IsNaN(deadBytes) ? double.NaN : (double.IsNaN(r.DeadTupleBytes) ? 0 : r.DeadTupleBytes) + deadBytes;
            detail.Add($"{table}: heap {heap / 1048576.0:F1} MiB; toast {toast / 1048576.0:F1} MiB; indexes {indexes / 1048576.0:F1} MiB; dead {dead:F0} ({deadBytes / 1048576.0:F1} MiB)");
        }
        r.Detail = string.Join(" | ", detail);
        var run = string.Join('|', spec);
        await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(results, "statements.csv"), run);
        await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(results, "relations.csv"), run);
        if (split) await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(results, "relations.csv"), run, "e9");
        if (!split) await Exec(admin, "ALTER TABLE outbox.outbox_messages RESET (autovacuum_enabled, toast.autovacuum_enabled)");

        r.TotalSeconds = total.Elapsed.TotalSeconds;
        Console.WriteLine("E9RESULT " + JsonSerializer.Serialize(r, Json));
        return 0;
    }

    /// <summary>One producer connection: a transaction per message with the single-table INSERT or both split INSERTs.</summary>
    private static async Task Producer(NpgsqlDataSource source, bool split, byte[] payload, Func<bool> next, List<double> latencies)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var batch = new NpgsqlBatch(connection);
        var id = new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid };
        var at = new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz };
        var first = new NpgsqlBatchCommand(split ? InsertPayloadSql : InsertSingleSql)
        {
            Parameters =
            {
                id, at, new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = TypeId },
                new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = payload },
            }
        };
        batch.BatchCommands.Add(first);
        // A parameter belongs to one command, so the state row gets its own copies of id and time.
        var stateId = new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid };
        var stateAt = new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz };
        if (split) batch.BatchCommands.Add(new NpgsqlBatchCommand(InsertStateSql) { Parameters = { stateId, stateAt } });
        await batch.PrepareAsync();
        while (next())
        {
            var start = Stopwatch.GetTimestamp();
            stateId.TypedValue = id.TypedValue = Guid.CreateVersion7();
            stateAt.TypedValue = at.TypedValue = DateTime.UtcNow;
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            batch.Transaction = transaction;
            await batch.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            latencies.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    private sealed class WorkerStats
    {
        public readonly List<double> Reads = [];
        public readonly List<double> SampledBuffers = [];
        public long Completed;
    }

    /// <summary>A dispatcher batch loop without the broker: claim, complete with the given SQL, COMMIT, optionally refill.</summary>
    private static async Task Worker(NpgsqlDataSource source, string readSql, string completeSql, WorkerStats s, Stopwatch clock, TimeSpan duration,
        bool stopWhenEmpty, byte[]? refill, bool sample)
    {
        var buffer = new byte[64 * 1024];
        await using var connection = await source.OpenConnectionAsync();
        await using var read = new NpgsqlCommand(readSql, connection);
        read.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = Batch });
        await read.PrepareAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + readSql, connection);
        explain.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = Batch });
        // The library's statements are positional: $1 ids.
        var completedIds = new NpgsqlParameter<Guid[]> { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };
        await using var complete = new NpgsqlCommand(completeSql, connection) { Parameters = { completedIds } };
        await complete.PrepareAsync();
        var refillCount = new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer };
        await using var refillCommand = new NpgsqlCommand("""
            INSERT INTO outbox.outbox_messages(id, type_id, content, content_format, content_encoding)
            SELECT (lpad(to_hex(floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint), 12, '0') || substr(replace(gen_random_uuid()::text, '-', ''), 13))::uuid, $1, $2, 4, 0 FROM generate_series(1, $3)
            """, connection)
        {
            Parameters =
            {
                new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = TypeId },
                new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = refill ?? Array.Empty<byte>() },
                refillCount,
            }
        };
        if (refill is not null) await refillCommand.PrepareAsync();
        var completed = new List<Guid>(Batch);

        for (long iteration = 1; clock.Elapsed < duration; iteration++)
        {
            if (sample && iteration % 20 == 0)
            {
                // A sampled claim's buffers in the steady state. It locks and rolls back, so it dispatches nothing.
                await using var sampled = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                s.SampledBuffers.Add(ParsePlan((string)(await explain.ExecuteScalarAsync())!).Buffers);
                await sampled.RollbackAsync();
                continue;
            }
            completed.Clear();
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var start = Stopwatch.GetTimestamp();
            await using (var reader = await read.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
                while (await reader.ReadAsync())
                {
                    var id = reader.GetGuid(0);
                    _ = reader.GetInt32(1);
                    _ = reader.GetInt32(2);
                    var size = reader.GetInt32(3);
                    if (size > buffer.Length) buffer = new byte[size];
                    reader.GetBytes(4, 0, buffer, 0, size);
                    completed.Add(id);
                }
            s.Reads.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (completed.Count == 0)
            {
                await transaction.CommitAsync();
                if (stopWhenEmpty) return;
                await Task.Delay(5); // ponytail: fixed idle poll; only the end-to-end phase can run dry
                continue;
            }
            completedIds.TypedValue = completed.ToArray();
            await complete.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            s.Completed += completed.Count;
            if (refill is not null)
            {
                refillCount.TypedValue = completed.Count;
                await refillCommand.ExecuteNonQueryAsync();
            }
        }
    }

    // ---------------------------------------------------------------- database helpers

    private static async Task SetIndexes(NpgsqlDataSource source, IndexArm arm)
    {
        foreach (var drop in IndexArms) await Exec(source, $"DROP INDEX IF EXISTS {drop.QualifiedName}");
        await Exec(source, arm.CreateSql);
    }

    private static async Task<double> RelationBytes(NpgsqlDataSource source, string qualifiedName) =>
        Convert.ToDouble(await Scalar(source, "SELECT pg_relation_size(to_regclass($1))", qualifiedName.Trim()), Inv);

    /// <summary>Heap, TOAST (table + its index) and all indexes of a table.</summary>
    private static async Task<(double Heap, double Toast, double Indexes)> TableBytes(NpgsqlDataSource source, string table)
    {
        await using var command = source.CreateCommand("""
            SELECT pg_relation_size(c.oid)::float8,
                   coalesce(pg_total_relation_size(nullif(c.reltoastrelid, 0)), 0)::float8,
                   pg_indexes_size(c.oid)::float8
            FROM pg_class c WHERE c.oid = to_regclass($1)
            """);
        command.Parameters.AddWithValue(table);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2));
    }

    /// <summary>pgstattuple when installed (exact count and bytes), else pg_stat_user_tables.n_dead_tup (count only).</summary>
    private static async Task<(double Count, double Bytes)> DeadTuples(NpgsqlDataSource source, string table)
    {
        if (await Scalar(source, "SELECT 1 FROM pg_extension WHERE extname = 'pgstattuple'") is not null)
        {
            await using var command = source.CreateCommand("SELECT dead_tuple_count::float8, dead_tuple_len::float8 FROM pgstattuple(to_regclass($1))");
            command.Parameters.AddWithValue(table);
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            return (reader.GetDouble(0), reader.GetDouble(1));
        }
        return (Convert.ToDouble(await Scalar(source, "SELECT n_dead_tup FROM pg_stat_user_tables WHERE relid = to_regclass($1)", table), Inv), double.NaN);
    }

    /// <summary>The first of <see cref="ExplainRepeats"/> EXPLAIN ANALYZE runs and the medians of all; each run is rolled back.</summary>
    private static async Task<Explained> Explain(NpgsqlDataSource source, string sql)
    {
        var plans = new List<Plan>();
        await using var connection = await source.OpenConnectionAsync();
        for (var i = 0; i < ExplainRepeats; i++)
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, connection);
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = Batch });
            plans.Add(ParsePlan((string)(await command.ExecuteScalarAsync())!));
            await transaction.RollbackAsync();
        }
        return new(plans[0], Median(plans.Select(p => p.ExecMs).ToArray()), Median(plans.Select(p => p.Buffers).ToArray()));
    }

    private static Plan ParsePlan(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement[0];
        var top = root.GetProperty("Plan");
        var scans = new List<string>();
        var heapFetches = 0.0;
        Walk(top);
        return new(root.GetProperty("Execution Time").GetDouble(),
            top.GetProperty("Shared Hit Blocks").GetDouble() + top.GetProperty("Shared Read Blocks").GetDouble(),
            heapFetches, scans.Count == 0 ? "?" : string.Join(" + ", scans), json);

        void Walk(JsonElement node)
        {
            var type = node.GetProperty("Node Type").GetString()!;
            if (type.EndsWith("Scan", StringComparison.Ordinal))
                scans.Add(node.TryGetProperty("Index Name", out var index) ? $"{type} {index.GetString()}"
                    : node.TryGetProperty("Relation Name", out var relation) ? $"{type} {relation.GetString()}" : type);
            if (node.TryGetProperty("Heap Fetches", out var fetches)) heapFetches += fetches.GetDouble();
            if (node.TryGetProperty("Plans", out var children))
                foreach (var child in children.EnumerateArray()) Walk(child);
        }
    }

    private static async Task Checkpoint(NpgsqlDataSource source)
    {
        try { await Exec(source, "CHECKPOINT"); }
        catch (PostgresException e) { Console.WriteLine($"CHECKPOINT not permitted ({e.SqlState}); WAL figures include full-page images at random points."); }
    }

    private static async Task<WalMark> WalStart(NpgsqlDataSource source)
    {
        await using var command = source.CreateCommand("""
            SELECT l::text, pg_wal_lsn_diff(l, '0/0')::bigint, (SELECT wal_fpi::float8 FROM pg_stat_wal)
            FROM pg_current_wal_insert_lsn() l
            """);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new(reader.GetString(0), reader.GetInt64(1), reader.GetDouble(2));
    }

    private static bool _walinspectWarned;

    /// <summary>
    /// WAL since <paramref name="start"/>, split into record and full-page-image bytes by pg_walinspect. The end is capped
    /// at the flush LSN (pg_walinspect reads only flushed WAL; every measured transaction committed synchronously before).
    /// </summary>
    private static async Task<Wal> WalSince(NpgsqlDataSource source, WalMark start)
    {
        var end = await WalStart(source);
        try
        {
            await using var command = source.CreateCommand("""
                SELECT coalesce(sum(record_size), 0)::float8, coalesce(sum(fpi_size), 0)::float8
                FROM pg_get_wal_stats($1::pg_lsn, least($2::pg_lsn, pg_current_wal_flush_lsn()), false)
                """);
            command.Parameters.AddWithValue(start.Lsn);
            command.Parameters.AddWithValue(end.Lsn);
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            return new(end.Position - start.Position, reader.GetDouble(0), reader.GetDouble(1), end.StatFpis - start.StatFpis, "pg_walinspect");
        }
        catch (PostgresException e)
        {
            if (!_walinspectWarned) Console.WriteLine($"pg_walinspect failed ({e.SqlState}: {e.MessageText}); WAL record/FPI split is n/a, FPI count from pg_stat_wal.");
            _walinspectWarned = true;
            return new(end.Position - start.Position, double.NaN, double.NaN, end.StatFpis - start.StatFpis, "pg_stat_wal");
        }
    }

    /// <summary>pg_column_toast_chunk_id is PostgreSQL 17+; before it, whether a value is out of line is unknown (NULL).</summary>
    private static async Task<string> ToastedSql(NpgsqlDataSource source) =>
        Convert.ToInt32(await Scalar(source, "SELECT current_setting('server_version_num')::int"), Inv) >= 170000
            ? "pg_column_toast_chunk_id(content) IS NOT NULL" : "NULL::boolean";

    /// <summary>pg_column_size of one sample row's content and how it is stored: plain inline, compressed inline or toasted.</summary>
    private static async Task<(double Stored, string Storage)> ContentStorage(NpgsqlDataSource source, string table)
    {
        await using var command = source.CreateCommand(
            $"SELECT pg_column_size(content), pg_column_compression(content), {await ToastedSql(source)} FROM {table} LIMIT 1");
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return (double.NaN, "no rows");
        var method = reader.IsDBNull(1) ? null : reader.GetString(1);
        bool? toasted = reader.IsDBNull(2) ? null : reader.GetBoolean(2);
        var storage = toasted switch
        {
            true => method is null ? "toasted" : $"toasted ({method})",
            false => method is null ? "plain inline" : $"compressed inline ({method})",
            null => method is null ? "uncompressed (inline or toasted: PG < 17)" : $"compressed ({method}; inline or toasted: PG < 17)",
        };
        return (reader.GetInt32(0), storage);
    }

    private static async Task Exec(NpgsqlDataSource source, string sql, params object[] values)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> Scalar(NpgsqlDataSource source, string sql, params object[] values)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    // ---------------------------------------------------------------- statistics and report

    private static double Quantile(double[] sorted, double q) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static double Median(double[] values)
    {
        if (values.Length == 0) return double.NaN;
        var v = values.Order().ToArray();
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    private static string Mmm(IEnumerable<double> values, string format)
    {
        var v = values.Where(x => !double.IsNaN(x)).Order().ToArray();
        return v.Length == 0 ? "n/a" : $"{v[0].ToString(format, Inv)} / {Median(v).ToString(format, Inv)} / {v[^1].ToString(format, Inv)}";
    }

    private static string KiB(IEnumerable<double> bytes) => Mmm(bytes.Select(b => b / 1024), "F0");

    private static async Task AppendCsv<T>(string path, T result)
    {
        var properties = typeof(T).GetProperties();
        var text = new StringBuilder();
        if (!File.Exists(path)) text.AppendJoin(',', properties.Select(p => p.Name)).Append('\n');
        text.AppendJoin(',', properties.Select(p => Convert.ToString(p.GetValue(result), Inv)!.Replace(',', ';'))).Append('\n');
        await File.AppendAllTextAsync(path, text.ToString());
    }

    private static async Task<List<string[]>> LoadPlans(string path) =>
        (await File.ReadAllLinesAsync(path)).Skip(1).Select(l => l.Split(',')).Where(f => f.Length == 12).ToList();

    private static string Summary(Options o, Dictionary<string, object?> env, string partC, List<string[]> probe, List<TrialA> a,
        List<string[]> plans, List<TrialB> b, TimeSpan elapsed)
    {
        var md = new StringBuilder();
        void Line(string text = "") => md.Append(text).Append('\n');
        var settings = (Dictionary<string, string>)env["pgSettings"]!;

        Line("# E9: covering index with the payload, split mutable columns, stored payload sizes");
        Line();
        Line($"Generated {DateTimeOffset.UtcNow:u} by `dotnet run -c Release --project benchmarks/Experiments/e9-include-split-size`, total wall time {elapsed:hh\\:mm\\:ss}. See README.md for method and caveats.");
        Line();
        Line("## Environment");
        Line();
        Line($"- CPU: {env["cpu"]}, {env["logicalCores"]} logical cores; host memory {(long)env["hostMemoryBytes"]! / (1 << 20)} MiB; OS: {env["os"]}; .NET {env["runtime"]}; Npgsql {env["npgsql"]}");
        Line($"- Commit: {env["gitHead"]} (working tree dirty: {env["gitDirty"]}); library {env["library"]}");
        Line($"- PostgreSQL: {env["postgres"]}; pgstattuple: {env["pgstattuple"] ?? "not installed"}");
        Line($"- Docker container: {env["dockerContainer"] ?? "not found"}; limits: {env["dockerContainerLimits"] ?? "n/a"} (nanoCpus/memory 0 = unlimited); engine: {env["dockerEngine"] ?? "n/a"}");
        Line($"- Settings: {string.Join(", ", settings.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"))}");
        Line($"- Options: parts {string.Join(',', o.Parts)}; A: reps {o.RepsA}, drain {o.SecondsA} s, backlog {o.Backlog:N0}, churn {o.Churn:N0}, inserts {o.Inserts}, sizes {string.Join(',', o.SizesA)}, kinds {string.Join(',', o.Kinds)}; " +
             $"B: reps {o.RepsB}, rows {o.Rows:N0}, end-to-end {o.SecondsB} s, sizes {string.Join(',', o.SizesB)}; {o.Producers} producers, {o.Workers} workers, batch {Batch}.");
        Line("- pg_test_fsync, every SQL statement and the split DDL: `environment.json`.");
        Line();
        Line("Timed cells are min / median / max across processes (one process per arm, size and repetition, interleaved).");
        Line("Per trial (run = the trial spec, e.g. `A|current|json|1000|0|7`): `statements.csv` (pg_stat_statements, reset before A's drain and B's insert phase) and `relations.csv` (pgstatindex / TOAST pgstattuple at trial end).");
        Line();

        if (probe.Count > 0)
        {
            Line("## Part A: does a row fit the index?");
            Line();
            Line("One row inserted per arm and payload, rolled back. 'Heap stored' is `pg_column_size(content)` in the table; 'TOAST compressed' is what the compressor makes of the bytes (see Part C). " +
                 "An index compresses an INCLUDE value over ~512 B but can never move it out of line, so the B-tree limit (2,704 B per tuple on 8 KiB pages) applies to the compressed size.");
            Line();
            Line("| Kind | Size | Heap stored | TOAST compressed | current | include | include-small |");
            Line("|---|---:|---:|---|---|---|---|");
            foreach (var g in probe.GroupBy(p => (Kind: p[1], Size: int.Parse(p[2], Inv))).OrderBy(g => g.Key.Kind, StringComparer.Ordinal).ThenBy(g => g.Key.Size))
            {
                string Outcome(string arm) => g.FirstOrDefault(p => p[0] == arm)?[6] ?? "n/a";
                var first = g.First();
                Line($"| {g.Key.Kind} | {g.Key.Size:N0} | {g.FirstOrDefault(p => p[3].Length > 0)?[3] ?? "n/a"} | {first[4]} ({first[5]}) | {Outcome("current")} | {Outcome("include")} | {Outcome("include-small")} |");
            }
            Line();
        }

        if (plans.Count > 0)
        {
            Line("## Part A: claim plans (EXPLAIN ANALYZE, BUFFERS)");
            Line();
            Line("Shapes: `simple` = Milan Jovanović's claim shape (`WHERE pending ORDER BY id LIMIT 100`, selecting id, type_id, retry_count, content); " +
                 "`lib` = the library's FreshReadSql; every arm's index uses its `next_retry_at IS NULL` predicate. `-lock` adds `FOR NO KEY UPDATE SKIP LOCKED`. " +
                 $"VM fresh = right after VACUUM; stale = after completing the oldest {o.Churn:N0} rows and inserting {o.Churn:N0} new ones without VACUUM. " +
                 "Cell: scan node (repetition 0) / heap fetches on the first run / buffers first run, then median of 5 / median ms. " +
                 "Every shape ran on its own freshly seeded (and, for stale, freshly churned) table, so no shape inherits another's hint bits, kill bits or aborted lock xmax; " +
                 "within a shape the first run is cold and later runs see what it set.");
            Line();
            Line("- The `-lock` shapes can never be an Index Only Scan: LockRows needs the heap tuple's ctid (a junk column), so the plan reads the heap whatever the index carries. " +
                 "The Part A drain runs the library FreshReadSql with the lock, which is never index-only, so the drain can only show what the wider index costs, not a covering-scan benefit.");
            Line();
            Line($"| Arm | Kind | Size | VM | {string.Join(" | ", ClaimShapes.Select(s => s.Name))} |");
            Line($"|---|---|---:|---|{string.Concat(ClaimShapes.Select(_ => "---|"))}");
            foreach (var g in plans.GroupBy(p => (Arm: p[1], Kind: p[2], Size: int.Parse(p[3], Inv), Vm: p[5]))
                         .OrderBy(g => g.Key.Kind, StringComparer.Ordinal).ThenBy(g => g.Key.Size).ThenBy(g => g.Key.Arm, StringComparer.Ordinal).ThenBy(g => g.Key.Vm, StringComparer.Ordinal))
            {
                var cells = ClaimShapes.Select(s =>
                {
                    var rows = g.Where(p => p[6] == s.Name).ToArray();
                    if (rows.Length == 0) return "n/a";
                    double F(string[] p, int i) => double.Parse(p[i], Inv);
                    var scan = rows.First()[7].Replace("IX_", "", StringComparison.Ordinal);
                    return $"{scan} / hf {Mmm(rows.Select(p => F(p, 8)), "F0")} / buf {Mmm(rows.Select(p => F(p, 9)), "F0")}, {Mmm(rows.Select(p => F(p, 10)), "F0")} / {Mmm(rows.Select(p => F(p, 11)), "F3")} ms";
                });
                Line($"| {g.Key.Arm} | {g.Key.Kind} | {g.Key.Size:N0} | {g.Key.Vm} | {string.Join(" | ", cells)} |");
            }
            Line();
        }

        if (a.Count > 0)
        {
            Line("## Part A: steady drain, inserts and sizes");
            Line();
            Line($"Drain: {o.Workers} workers, library FreshReadSql + CompleteSql + COMMIT, refilled, {o.SecondsA} s after VACUUM + CHECKPOINT; WAL B/msg includes the refill INSERTs. " +
                 $"Inserts: {o.Inserts} single-row autocommit INSERTs on one connection after CHECKPOINT. " +
                 $"WAL total = insert-LSN difference; non-FPI = record bytes without full-page images (pg_walinspect; source: {string.Join(", ", a.Select(t => t.WalSource).Distinct())}). " +
                 "Every phase starts after a CHECKPOINT and the arms touch very different numbers of pages, so compare arms on non-FPI WAL; total includes the FPIs.");
            Line();
            var groupsA = a.GroupBy(t => (t.Kind, t.Size, t.Arm)).OrderBy(g => g.Key.Kind, StringComparer.Ordinal).ThenBy(g => g.Key.Size).ThenBy(g => g.Key.Arm, StringComparer.Ordinal).ToArray();
            Line("| Arm | Kind | Size | msg/s | Read p50 ms | Read p99 ms | Sampled claim buffers | WAL B/msg | non-FPI WAL B/msg | Insert p50 ms | Insert p99 ms | WAL B/insert | non-FPI WAL B/insert |");
            Line("|---|---|---:|---|---|---|---|---|---|---|---|---|---|");
            foreach (var g in groupsA)
                Line($"| {g.Key.Arm} | {g.Key.Kind} | {g.Key.Size:N0} | {Mmm(g.Select(t => t.MsgPerSec), "F0")} | {Mmm(g.Select(t => t.ReadP50Ms), "F3")} | {Mmm(g.Select(t => t.ReadP99Ms), "F3")} | " +
                     $"{Mmm(g.Select(t => t.SampledClaimBuffers), "F0")} | {Mmm(g.Select(t => t.WalBytesPerMsg), "F0")} | {Mmm(g.Select(t => t.WalNonFpiBytesPerMsg), "F0")} | " +
                     $"{Mmm(g.Select(t => t.InsertP50Ms), "F3")} | {Mmm(g.Select(t => t.InsertP99Ms), "F3")} | {Mmm(g.Select(t => t.WalBytesPerInsert), "F0")} | {Mmm(g.Select(t => t.WalNonFpiBytesPerInsert), "F0")} |");
            Line();
            Line($"Sizes. Primary: per row right after seeding {o.Backlog:N0} rows + VACUUM, the same rows and state in every arm; 'x current' = median index B/row over the `current` arm's at the same kind and size. " +
                 "Secondary: KiB at the end of the trial (after drain and inserts, no VACUUM), which depends on how many messages each arm drained. Storage = how one sample row's content is stored.");
            Line();
            Line("| Arm | Kind | Size | Content stored B | Storage | Index B/row fresh | x current | Heap B/row fresh | TOAST B/row fresh | Index KiB end | Heap KiB end | TOAST KiB end |");
            Line("|---|---|---:|---:|---|---|---:|---|---|---|---|---|");
            foreach (var g in groupsA)
            {
                var baseline = a.Where(t => t.Arm == "current" && t.Kind == g.Key.Kind && t.Size == g.Key.Size).Select(t => t.IndexBytesPerRowFresh).ToArray();
                var ratio = Median(g.Select(t => t.IndexBytesPerRowFresh).ToArray()) / Median(baseline);
                Line($"| {g.Key.Arm} | {g.Key.Kind} | {g.Key.Size:N0} | {g.First().ContentStoredBytes:F0} | {g.First().ContentStorage} | {Mmm(g.Select(t => t.IndexBytesPerRowFresh), "F0")} | " +
                     $"{(double.IsNaN(ratio) ? "n/a" : ratio.ToString("F2", Inv))} | {Mmm(g.Select(t => t.HeapBytesPerRowFresh), "F0")} | {Mmm(g.Select(t => t.ToastBytesPerRowFresh), "F0")} | " +
                     $"{KiB(g.Select(t => t.IndexBytesEnd))} | {KiB(g.Select(t => t.HeapBytesEnd))} | {KiB(g.Select(t => t.ToastBytesEnd))} |");
            }
            Line();
        }

        if (b.Count > 0)
        {
            Line("## Part B: single table vs split payload/state");
            Line();
            Line($"Insert: {o.Producers} producers, one transaction per message ({o.Rows:N0} messages; split = both INSERTs in one transaction), after CHECKPOINT. " +
                 $"Drain: {o.Workers} workers drain them to empty after CHECKPOINT (claim + complete + COMMIT). End to end: producers and workers together for {o.SecondsB} s after CHECKPOINT; " +
                 "inserted and completed counts differ, so its WAL is given raw and per operation (inserted + completed); the insert and drain phases give each side alone. " +
                 $"Non-FPI = WAL record bytes without full-page images (pg_walinspect; source: {string.Join(", ", b.Select(t => t.WalSource).Distinct())}); compare arms on it, since they touch different page counts after each CHECKPOINT. " +
                 "Storage = how one sample payload is stored (split: in e9.outbox_payloads). Dead tuples and sizes at the end, autovacuum off on these tables (split = sum of both tables; per-table breakdown in trials-b.csv `Detail`).");
            Line();
            Line("| Arm | Size | Storage | Insert msg/s | Insert p50 ms | Insert p99 ms | WAL B/insert | non-FPI WAL B/insert | Claim buffers | Claim ms | Drain msg/s | Drain read p50 ms | Drain read p99 ms | WAL B/complete | non-FPI WAL B/complete |");
            Line("|---|---:|---|---|---|---|---|---|---|---|---|---|---|---|---|");
            var groupsB = b.GroupBy(t => (t.Size, t.Arm)).OrderBy(g => g.Key.Size).ThenBy(g => g.Key.Arm, StringComparer.Ordinal).ToArray();
            foreach (var g in groupsB)
                Line($"| {g.Key.Arm} | {g.Key.Size:N0} | {g.First().ContentStorage} ({g.First().ContentStoredBytes:F0} B) | {Mmm(g.Select(t => t.InsertMsgPerSec), "F0")} | {Mmm(g.Select(t => t.InsertP50Ms), "F3")} | {Mmm(g.Select(t => t.InsertP99Ms), "F3")} | " +
                     $"{Mmm(g.Select(t => t.WalBytesPerInsert), "F0")} | {Mmm(g.Select(t => t.WalNonFpiBytesPerInsert), "F0")} | {Mmm(g.Select(t => t.ClaimBuffers), "F0")} | {Mmm(g.Select(t => t.ClaimExecMs), "F3")} | {Mmm(g.Select(t => t.DrainMsgPerSec), "F0")} | " +
                     $"{Mmm(g.Select(t => t.DrainReadP50Ms), "F3")} | {Mmm(g.Select(t => t.DrainReadP99Ms), "F3")} | {Mmm(g.Select(t => t.WalBytesPerComplete), "F0")} | {Mmm(g.Select(t => t.WalNonFpiBytesPerComplete), "F0")} |");
            Line();
            Line("| Arm | Size | E2E completed msg/s | E2E inserted msg/s | E2E insert p99 ms | E2E read p99 ms | E2E inserted | E2E completed | E2E WAL KiB | E2E WAL B/op | E2E non-FPI WAL B/op | Backlog at end | Heap KiB | TOAST KiB | Index KiB | Dead tuples | Dead tuple KiB | Claim plan |");
            Line("|---|---:|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
            foreach (var g in groupsB)
                Line($"| {g.Key.Arm} | {g.Key.Size:N0} | {Mmm(g.Select(t => t.E2eCompletedPerSec), "F0")} | {Mmm(g.Select(t => t.E2eInsertedPerSec), "F0")} | {Mmm(g.Select(t => t.E2eInsertP99Ms), "F3")} | " +
                     $"{Mmm(g.Select(t => t.E2eReadP99Ms), "F3")} | {Mmm(g.Select(t => (double)t.E2eInserted), "F0")} | {Mmm(g.Select(t => (double)t.E2eCompleted), "F0")} | {KiB(g.Select(t => t.E2eWalBytes))} | " +
                     $"{Mmm(g.Select(t => t.E2eWalBytesPerOp), "F0")} | {Mmm(g.Select(t => t.E2eWalNonFpiBytesPerOp), "F0")} | {Mmm(g.Select(t => (double)t.E2eBacklogEnd), "F0")} | {KiB(g.Select(t => t.HeapBytes))} | " +
                     $"{KiB(g.Select(t => t.ToastBytes))} | {KiB(g.Select(t => t.IndexBytes))} | {Mmm(g.Select(t => t.DeadTuples), "F0")} | {KiB(g.Select(t => t.DeadTupleBytes))} | {g.First().ClaimScan} |");
            Line();
        }

        md.Append(partC);
        Line("Raw data: `trials-a.csv`, `plans-a.csv`, `probe-a.csv`, `trials-b.csv`, `part-c.csv`, `environment.json`, `plans/*.json` (EXPLAIN JSON of repetition 0).");
        return md.ToString();
    }
}

// ---------------------------------------------------------------- Part C event

public enum OrderStatus { Placed, Paid, Shipped }

/// <summary>A realistic integration event: 24 members, strings, decimals, dates, an enum and a nested list.</summary>
[MemoryPackable]
public sealed partial class OrderPlaced
{
    public Guid OrderId { get; set; }
    public string OrderNumber { get; set; } = "";
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public string CustomerEmail { get; set; } = "";
    public OrderStatus Status { get; set; }
    public string Currency { get; set; } = "";
    public decimal Subtotal { get; set; }
    public decimal Tax { get; set; }
    public decimal Discount { get; set; }
    public decimal ShippingCost { get; set; }
    public decimal Total { get; set; }
    public DateTime PlacedAtUtc { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool IsGift { get; set; }
    public string ShippingStreet { get; set; } = "";
    public string ShippingCity { get; set; } = "";
    public string ShippingPostalCode { get; set; } = "";
    public string ShippingCountry { get; set; } = "";
    public string PaymentMethod { get; set; } = "";
    public string Notes { get; set; } = "";
    public int ItemCount { get; set; }
    public string[] Tags { get; set; } = [];
    public List<OrderLine> Lines { get; set; } = [];

    public static OrderPlaced Create(int lines, int notesChars)
    {
        var r = new Random(lines);
        var items = Enumerable.Range(1, lines).Select(i => new OrderLine
        {
            LineNo = i, Sku = $"SKU-{r.Next(1_000_000):D6}", ProductName = $"Product {r.Next(10_000)} {(char)('A' + r.Next(26))}",
            Category = r.Next(3) switch { 0 => "electronics", 1 => "garden", _ => "books" },
            Quantity = r.Next(1, 10), UnitPrice = r.Next(100, 99_999) / 100m, Discount = r.Next(0, 500) / 100m,
        }).ToList();
        foreach (var line in items) line.LineTotal = line.Quantity * line.UnitPrice - line.Discount;
        var subtotal = items.Sum(l => l.LineTotal);
        return new OrderPlaced
        {
            OrderId = new Guid(r.Next(), (short)r.Next(), (short)r.Next(), new byte[8]), OrderNumber = $"SO-2026-{r.Next(1_000_000):D7}",
            CustomerId = new Guid(r.Next(), (short)r.Next(), (short)r.Next(), new byte[8]), CustomerName = "Jane Q. Customer",
            CustomerEmail = "jane.customer@example.com", Status = OrderStatus.Placed, Currency = "EUR", Subtotal = subtotal,
            Tax = Math.Round(subtotal * 0.27m, 2), Discount = 5m, ShippingCost = 4.99m, Total = Math.Round(subtotal * 1.27m, 2) - 5m + 4.99m,
            PlacedAtUtc = new DateTime(2026, 11, 9, 8, 30, 0, DateTimeKind.Utc), UpdatedAt = new DateTimeOffset(2026, 11, 9, 9, 30, 0, TimeSpan.FromHours(1)),
            IsGift = lines % 2 == 0, ShippingStreet = "12 Example Street", ShippingCity = "Budapest", ShippingPostalCode = "1051",
            ShippingCountry = "HU", PaymentMethod = "card", ItemCount = items.Sum(l => l.Quantity),
            Notes = string.Concat(Enumerable.Range(0, notesChars / 8 + 1).Select(i => $"note{i:D3} ")).Substring(0, notesChars),
            Tags = ["web", "promo-autumn", "returning-customer"], Lines = items,
        };
    }
}

[MemoryPackable]
public sealed partial class OrderLine
{
    public int LineNo { get; set; }
    public string Sku { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string Category { get; set; } = "";
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Discount { get; set; }
    public decimal LineTotal { get; set; }
}
