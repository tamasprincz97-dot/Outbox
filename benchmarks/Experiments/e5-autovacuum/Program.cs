// E5: sustained churn under three per-table autovacuum settings: shipped (the migrations' scale factor 0, threshold 1000),
// threshold (scale factor 0, --threshold) and pgdefault (every reloption the migrations set is reset: PostgreSQL's defaults).
// Parent mode (default) records the environment, then runs fresh child processes in alternating order and writes
// results/<stamp>/summary.md + raw.csv. Child mode (--child) runs one arm in one fresh PostgreSQL container.
using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Experiments.Shared;
using Testcontainers.PostgreSql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace E5.Autovacuum;

public sealed class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>Accepts every publish at once: the experiment measures PostgreSQL churn, not the broker.</summary>
internal sealed class NullPublisher : IOutboxPublisher
{
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
}

internal sealed record Settings(int Processes, int DurationSeconds, int Rate, int PerTx, int Producers, int Payload,
    int SeedRows, int Threshold, int NaptimeSeconds, int SampleSeconds, int Batch, int CleanupSeconds, string Image,
    int PinSeconds, string Claim, string[] Arms, string Completion)
{
    /// <summary>An arm with a run that saw fewer autovacuum runs than this gets no verdict; the other arms still do.</summary>
    public const int MinVacuumRuns = 3;

    /// <summary>A run kept the fixed rate when its achieved rate is within this fraction of --rate.</summary>
    public const double RateTolerance = 0.05;

    /// <summary>A run ended with a comparable backlog when produced - dispatched at the end is at most this many seconds of --rate.</summary>
    public const int MaxBacklogSeconds = 2;

    public static readonly string[] AllArms = ["shipped", "threshold", "pgdefault"];

    /// <summary>--completion: the library completion mode the dispatcher runs with. mark (MarkProcessed) is the default, as
    /// in every E5 run before 2026-12-02, so earlier commands measure the same.</summary>
    public OutboxCompletion CompletionMode => Completion switch
    {
        "mark" => OutboxCompletion.MarkProcessed,
        "delete" => OutboxCompletion.DeleteMessage,
        "inline" => OutboxCompletion.DeleteInline,
        _ => ThrowHelper.ThrowArgumentException<OutboxCompletion>("--completion must be mark, delete or inline"),
    };

    public static Settings Parse(string[] args)
    {
        string A(string name, string fallback) => Array.LastIndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        int I(string name, int fallback) => int.Parse(A(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        var claim = A("--claim", "unbounded");
        if (claim is not ("unbounded" or "after-last")) ThrowHelper.ThrowArgumentException("--claim must be unbounded or after-last");
        var completion = A("--completion", "mark");
        if (completion is not ("mark" or "delete" or "inline")) ThrowHelper.ThrowArgumentException("--completion must be mark, delete or inline");
        var arms = A("--arms", string.Join(',', AllArms)).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (arms.Length == 0 || arms.Except(AllArms).Any() || arms.Distinct().Count() != arms.Length)
            ThrowHelper.ThrowArgumentException("--arms must be a comma list of distinct arms from: " + string.Join(',', AllArms));
        return new(I("--processes", 6), I("--duration", 100), I("--rate", 500), I("--per-tx", 10), I("--producers", 4),
            I("--payload", 512), I("--seed-rows", 600_000), I("--threshold", 10_000), I("--naptime", 15), I("--sample", 5),
            I("--batch", 100), I("--cleanup", 20), A("--image", "postgres:17-alpine"), I("--pin-seconds", 0), claim, arms, completion);
    }
    // Retention such that the seeded history ages out at the production rate: cleanup deletes about as fast as producers insert.
    public TimeSpan Retention => TimeSpan.FromSeconds((double)SeedRows / Rate);
}

internal sealed record Window(double T, int Reads, double P50, double P99, double Max, long Pending, long TableBytes,
    long PendingIndexBytes, long IndexesBytes, long LiveTup, long DeadTup, long Autovacuums, long Autoanalyzes, string VacuumPhase,
    double? ApproxDeadPct, double? ApproxFreePct, double? PendingLeafDensity, long? PendingLeafPages, long Produced, long Dispatched, long Deleted,
    PlanSample Claim, PlanSample? Bounded, bool Pinned);

/// <summary>One EXPLAIN (ANALYZE, BUFFERS) of the claim: execution time, the statement's shared blocks hit and read, and the rows it returned.</summary>
internal sealed record PlanSample(double Ms, long HitBlocks, long ReadBlocks, long Rows);

internal sealed record RunSummary(string Arm, int Index, int Order, string ServerVersion, Dictionary<string, string> PgSettings,
    double AchievedRate, long ProduceLag, long Backlog, double ReadP50, double ReadP90, double ReadP99, double ReadP999, double ReadMax,
    int ReadCount, double DriftRatio, double FirstThirdP99, double LastThirdP99, long PeakPendingIndexBytes, long FinalPendingIndexBytes,
    long FinalTableBytes, long FinalDeadTup, long Autovacuums, double? ExactDeadPct, double? ExactFreePct, PlanSample StartPlan,
    PlanSample EndPlan, bool Pgstattuple, double[] WindowP99, double? PinStart, double? PinEnd, long[] WindowClaimHits, long[]? WindowBoundedHits,
    string Reloptions, long TriggerDeadTuples, long TriggerInserts, long[] WindowClaimRows, long[]? WindowBoundedRows);

internal static class Program
{
    private const int TypeId = 9105;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    // Copy of OutboxLayoutSql.Single.FreshRead (internal to the library: Princz.Outbox.Persistence.Npgsql/Outbox/Storage/
    // OutboxStorageLayout.cs, lines 115-120 at 8e043cd) with LIMIT 100 in place of $1. Keep it in step with that member.
    // {0} is empty for the claim as shipped, or the diagnostic lower bound of --claim after-last.
    private const string ReadSql = """
        SELECT id, type_id, retry_count, octet_length(content), content, content_format, content_encoding, convert_to(traceparent, 'UTF8'), correlation_id, pg_column_size(content), convert_to(metadata, 'UTF8')
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL{0}
        ORDER BY id LIMIT 100 FOR NO KEY UPDATE SKIP LOCKED
        """;

    // Same statement as OutboxCleanupService's DeleteProcessedSql (private there), with Npgsql positional parameters.
    private const string DeleteProcessedSql =
        "WITH picked AS MATERIALIZED (SELECT id FROM outbox.outbox_messages " +
        "WHERE processed_on_utc IS NOT NULL AND processed_on_utc < $1 LIMIT $2 FOR UPDATE SKIP LOCKED) " +
        "DELETE FROM outbox.outbox_messages m USING picked WHERE m.id = picked.id";

    private static readonly string[] SettingNames =
    [
        "server_version", "fsync", "synchronous_commit", "full_page_writes", "shared_buffers", "max_wal_size", "autovacuum",
        "autovacuum_naptime", "autovacuum_vacuum_scale_factor", "autovacuum_vacuum_threshold", "autovacuum_vacuum_insert_scale_factor",
        "autovacuum_vacuum_insert_threshold", "autovacuum_analyze_scale_factor", "autovacuum_vacuum_cost_delay", "autovacuum_vacuum_cost_limit",
        "autovacuum_max_workers", "maintenance_work_mem"
    ];

    public static async Task<int> Main(string[] args)
    {
        var settings = Settings.Parse(args);
        if (!args.Contains("--child")) return await Parent(args, settings);
        string A(string name) => args[Array.LastIndexOf(args, name) + 1];
        await Child(settings, A("--arm"), int.Parse(A("--index"), CultureInfo.InvariantCulture),
            int.Parse(A("--order"), CultureInfo.InvariantCulture), A("--out"));
        return 0;
    }

    // ---------------- parent ----------------

    private static async Task<int> Parent(string[] args, Settings s)
    {
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../.."));
        if (!File.Exists(Path.Combine(project, "E5.Autovacuum.csproj"))) project = Path.GetFullPath("benchmarks/Experiments/e5-autovacuum");
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var output = Path.Combine(project, "results", stamp);
        Directory.CreateDirectory(Path.Combine(output, "runs"));

        var environment = new Dictionary<string, string>
        {
            ["utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["cpu"] = CpuModel(),
            ["logicalCores"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
            ["os"] = RuntimeInformation.OSDescription,
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["docker"] = Tool("docker", "info --format \"NCPU={{.NCPU}} MemTotal={{.MemTotal}} Server={{.ServerVersion}} OS={{.OperatingSystem}} Kernel={{.KernelVersion}}\""),
            ["containerLimits"] = "none set (container shares the Docker VM's CPUs and memory)",
            ["gitCommit"] = Tool("git", $"-C \"{project}\" rev-parse HEAD"),
            ["gitDirtyFiles"] = Tool("git", $"-C \"{project}\" status --porcelain").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ToString(CultureInfo.InvariantCulture),
            ["npgsql"] = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString() ?? "",
        };
        await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(new { environment, s }, Json));

        // ABBA generalised to N arms: process i runs the arms in --arms order when i is even and reversed when odd
        // (shipped,threshold,pgdefault then pgdefault,threshold,shipped), so a linear drift of the host hits every arm alike.
        // Only an even --processes gives every arm the same mean position.
        if (s.Processes % 2 != 0)
            Console.WriteLine($"[e5] WARNING: --processes {s.Processes} is odd: the run order is not balanced (forward runs one more time than reversed). Use an even count.");
        var order = 0;
        for (var i = 0; i < s.Processes; i++)
        foreach (var arm in i % 2 == 0 ? s.Arms : s.Arms.Reverse())
        {
            Console.WriteLine($"[e5] process {i} arm {arm} (run {order + 1}/{s.Processes * s.Arms.Length})");
            var exit = await RunChild(args, arm, i, order++, output);
            if (exit != 0) { Console.Error.WriteLine($"[e5] child failed with exit code {exit}; aborting."); return exit; }
        }

        var runs = Directory.GetFiles(Path.Combine(output, "runs"), "*.json").Order(StringComparer.Ordinal)
            .Select(f => JsonSerializer.Deserialize<RunSummary>(File.ReadAllText(f), Json)!).OrderBy(r => r.Order).ToList();
        var raw = new StringBuilder();
        foreach (var file in Directory.GetFiles(Path.Combine(output, "runs"), "*.csv").Order(StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(file);
            if (raw.Length == 0) raw.AppendLine(lines[0]);
            foreach (var line in lines.Skip(1)) raw.AppendLine(line);
        }
        await File.WriteAllTextAsync(Path.Combine(output, "raw.csv"), raw.ToString());
        await File.WriteAllTextAsync(Path.Combine(output, "summary.md"), Markdown(s, environment, runs));
        Console.WriteLine("[e5] autovacuum runs per run: " + string.Join(", ", runs.Select(r => $"{r.Order} {r.Arm}={r.Autovacuums}")));
        foreach (var arm in s.Arms.Where(a => !HasEnoughVacuums(runs, a)))
            Console.WriteLine($"[e5] arm {arm}: no verdict: not enough vacuum cycles: {Raise(arm)}");
        Console.WriteLine($"[e5] wrote {output}");
        return 0;
    }

    private static async Task<int> RunChild(string[] args, string arm, int index, int order, string output)
    {
        var host = Environment.ProcessPath!;
        var prefix = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? $"\"{typeof(Program).Assembly.Location}\" " : "";
        var forwarded = string.Join(' ', args.Select(a => $"\"{a}\""));
        using var process = Process.Start(new ProcessStartInfo(host,
            $"{prefix}{forwarded} --child --arm {arm} --index {index} --order {order} --out \"{output}\"") { UseShellExecute = false })!;
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private static string CpuModel()
    {
        if (OperatingSystem.IsWindows())
            return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim() ?? "unknown";
        try { return File.ReadLines("/proc/cpuinfo").First(l => l.StartsWith("model name", StringComparison.Ordinal)).Split(':')[1].Trim(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { return "unknown"; }
    }

    private static string Tool(string file, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return p.ExitCode == 0 ? text : "unavailable";
        }
        catch (System.ComponentModel.Win32Exception) { return "unavailable"; }
    }

    // ---------------- child ----------------

    private static async Task Child(Settings s, string arm, int index, int order, string output)
    {
        if (!Settings.AllArms.Contains(arm)) ThrowHelper.ThrowArgumentException("arm must be one of " + string.Join(',', Settings.AllArms));
        // The Testcontainers module defaults to fsync/synchronous_commit/full_page_writes off; later -c flags win, and SHOW checks it.
        var container = new PostgreSqlBuilder(s.Image)
            .WithName($"outbox-e5-{arm}-{index}-{Guid.NewGuid():N}"[..40])
            .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "full_page_writes=on",
                "-c", $"autovacuum_naptime={s.NaptimeSeconds}s",
                "-c", "shared_preload_libraries=pg_stat_statements", "-c", "pg_stat_statements.track=all")
            .Build();
        await container.StartAsync();
        try { await RunArm(s, arm, index, order, output, container.GetConnectionString()); }
        finally { await container.DisposeAsync(); }
    }

    private static NpgsqlDataSource Source(string cs, string app, int maxPool)
    {
        var b = new NpgsqlDataSourceBuilder(cs);
        b.ConnectionStringBuilder.ApplicationName = app;
        b.ConnectionStringBuilder.MaxPoolSize = maxPool;
        b.ConnectionStringBuilder.MaxAutoPrepare = 0;
        return b.Build();
    }

    private static async Task RunArm(Settings s, string arm, int index, int order, string output, string cs)
    {
        await using var admin = Source(cs, "e5-observer", 1);
        var pg = new Dictionary<string, string>();
        await using (var cmd = admin.CreateCommand("SELECT name, setting || coalesce(unit, '') FROM pg_settings WHERE name = ANY($1)"))
        {
            cmd.Parameters.AddWithValue(SettingNames);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) pg[r.GetString(0)] = r.GetString(1);
        }
        if (pg["fsync"] != "on" || pg["synchronous_commit"] != "on")
            ThrowHelper.ThrowInvalidOperationException("E5 requires fsync=on and synchronous_commit=on.");
        if (pg["autovacuum_naptime"] != s.NaptimeSeconds + "s") ThrowHelper.ThrowInvalidOperationException("autovacuum_naptime did not apply: " + pg["autovacuum_naptime"]);
        var version = (await Scalar(admin, "SELECT version()"))!;

        // Production migrations, so the pending/processed/dead-letter partial indexes are the real ones.
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options))
            await context.Database.MigrateAsync();
        await Exec(admin, $"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({TypeId}, 'E5.Autovacuum.Event')");

        // Retained history: processed rows spread over one retention window at the production rate. It sets reltuples, so the
        // pgdefault arm's triggers are 50 + 0.2 * SeedRows dead tuples and 1000 + 0.2 * SeedRows inserts; the other arms ignore it.
        var now = DateTime.UtcNow;
        await using (var cmd = admin.CreateCommand("""
            INSERT INTO outbox.outbox_messages(id, processed_on_utc, type_id, content, content_format, content_encoding)
            SELECT (lpad(to_hex(floor(extract(epoch FROM $1 + g * $2) * 1000)::bigint), 12, '0') || substr(replace(gen_random_uuid()::text, '-', ''), 13))::uuid, $1 + g * $2, $3, convert_to(repeat('x', $4), 'UTF8'), 4, 0
            FROM generate_series(1, $5) g
            """))
        {
            cmd.CommandTimeout = 600;
            cmd.Parameters.AddWithValue(now - s.Retention);
            cmd.Parameters.AddWithValue(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / s.Rate));
            cmd.Parameters.AddWithValue(TypeId);
            cmd.Parameters.AddWithValue(s.Payload + 40); // about the JSON envelope of the produced event
            cmd.Parameters.AddWithValue(s.SeedRows);
            await cmd.ExecuteNonQueryAsync();
        }
        await Exec(admin, "VACUUM (ANALYZE) outbox.outbox_messages", 600);
        await Exec(admin, "CHECKPOINT", 600);
        var pgstattuple = true;
        try { await Exec(admin, "CREATE EXTENSION IF NOT EXISTS pgstattuple"); }
        catch (PostgresException) { pgstattuple = false; }
        if (arm == "threshold")
            await Exec(admin, $"ALTER TABLE outbox.outbox_messages SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = {s.Threshold}, autovacuum_vacuum_insert_scale_factor = 0, autovacuum_vacuum_insert_threshold = {s.Threshold})");
        else if (arm == "pgdefault")
        {
            // PostgreSQL's defaults: reset every reloption the migrations set (OutboxSchema.ChurnStorageParameters and
            // vacuum_truncate), read from pg_class so a later migration's option is reset too.
            var set = await Scalar(admin, "SELECT string_agg(split_part(x, '=', 1), ', ') FROM pg_class, unnest(reloptions) x WHERE oid = 'outbox.outbox_messages'::regclass");
            if (!string.IsNullOrEmpty(set)) await Exec(admin, $"ALTER TABLE outbox.outbox_messages RESET ({set})");
        }
        // The reloptions in effect and the two vacuum triggers they give, from the server's own values. PostgreSQL 17's formulas:
        // dead tuples > threshold + scale_factor * reltuples, inserts since the last vacuum > insert_threshold + insert_scale_factor
        // * reltuples (18 also scales the insert term by the unfrozen fraction and caps the dead one by autovacuum_vacuum_max_threshold).
        var reloptions = await Scalar(admin, "SELECT coalesce(array_to_string(reloptions, ' '), '') FROM pg_class WHERE oid = 'outbox.outbox_messages'::regclass") ?? "";
        if (arm == "pgdefault" && reloptions.Length != 0) ThrowHelper.ThrowInvalidOperationException("pgdefault: reloptions left after RESET: " + reloptions);
        static string Trigger(string threshold, string scale) =>
            $"floor(coalesce((SELECT v FROM o WHERE k = '{threshold}'), current_setting('{threshold}'))::float8 + " +
            $"coalesce((SELECT v FROM o WHERE k = '{scale}'), current_setting('{scale}'))::float8 * greatest(reltuples, 0))::bigint";
        long trigger, insertTrigger;
        await using (var cmd = admin.CreateCommand($"""
            WITH o AS (SELECT split_part(x, '=', 1) k, split_part(x, '=', 2) v FROM pg_class, unnest(coalesce(reloptions, '{"{}"}')) x
                       WHERE oid = 'outbox.outbox_messages'::regclass)
            SELECT {Trigger("autovacuum_vacuum_threshold", "autovacuum_vacuum_scale_factor")},
                   {Trigger("autovacuum_vacuum_insert_threshold", "autovacuum_vacuum_insert_scale_factor")}
            FROM pg_class WHERE oid = 'outbox.outbox_messages'::regclass
            """))
        {
            await using var r = await cmd.ExecuteReaderAsync();
            await r.ReadAsync();
            (trigger, insertTrigger) = (r.GetInt64(0), r.GetInt64(1));
        }
        // Dead tuples come from the dispatcher's UPDATE and the cleanup DELETE (about 2 x --rate per second; with --completion
        // delete, the dispatcher's DELETE, about 1 x --rate, plus the cleanup DELETE of the seeded history), inserts at --rate.
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[e5 {arm}#{index}] reloptions: {(reloptions.Length == 0 ? "(none)" : reloptions)}; vacuum triggers: {trigger} dead tuples (about {trigger / (2.0 * s.Rate):F0} s), {insertTrigger} inserts (about {insertTrigger / (double)s.Rate:F0} s); the sooner one drives, checked every {s.NaptimeSeconds} s"));
        var avBase = long.Parse((await Scalar(admin, "SELECT autovacuum_count FROM pg_stat_user_tables WHERE relid = 'outbox.outbox_messages'::regclass"))!, CultureInfo.InvariantCulture);
        var startPlan = await Explain(admin, "");

        MessageTypeHelper.Add(TypeId, typeof(Event));
        await using var producerSource = Source(cs, "e5-producer", s.Producers + 2);
        await using var dispatchSource = Source(cs, "e5-dispatch", 4);
        await using var cleanupSource = Source(cs, "e5-cleanup", 1);
        await using var pinSource = Source(cs, "e5-pin", 1);
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        services.AddSingleton<IOutboxPublisher>(new NullPublisher());
        services.AddNpgsqlOutboxServices(producerSource, dispatchDataSource: dispatchSource, writerMode: OutboxWriterMode.Array);
        services.AddOutboxCompletion(s.CompletionMode); // --completion; default mark (MarkProcessed), as every run before 2026-12-02.
        services.Configure<OutboxOptions>(o => o.BatchSize = s.Batch);
        await using var provider = services.BuildServiceProvider();
        var units = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
        var dispatcher = provider.GetRequiredService<OutboxDispatcher>();

        var window = new ConcurrentQueue<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == "Princz.Outbox" && i.Name == "outbox.read_duration") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<double>((_, v, _, _) => window.Enqueue(v));
        listener.Start();

        var run = $"{order:D2}-{arm}-p{index}";
        var statements = await PgDiagnostics.ResetStatementsAsync(admin);
        long produced = 0, dispatched = 0, deleted = 0;
        double pinStart = double.NaN, pinEnd = double.NaN;
        var text = string.Concat(Enumerable.Repeat("order-product-customer-", s.Payload / 23 + 1))[..s.Payload];
        using var stop = new CancellationTokenSource();
        var started = Stopwatch.GetTimestamp();

        async Task Produce()
        {
            // Fixed rate with catch-up: each producer owns Rate/Producers and commits PerTx messages per transaction.
            var perSecond = (double)s.Rate / s.Producers;
            long made = 0;
            while (!stop.IsCancellationRequested)
            {
                if (made + s.PerTx > perSecond * Stopwatch.GetElapsedTime(started).TotalSeconds) { await Task.Delay(1); continue; }
                await using var unit = await units.CreateUnitOfWorkAsync();
                for (var m = 0; m < s.PerTx; m++) unit.AddOutboxMessage(new Event { OutboxMessageId = Guid.CreateVersion7(), Text = text });
                await unit.CommitAsync();
                made += s.PerTx;
                Interlocked.Add(ref produced, s.PerTx);
            }
        }

        async Task Dispatch()
        {
            while (!stop.IsCancellationRequested)
            {
                var r = await dispatcher.DispatchAsync();
                if (r.Retried != 0 || r.PublisherUnavailable) ThrowHelper.ThrowInvalidOperationException("Dispatch retried with a null publisher.");
                Interlocked.Add(ref dispatched, r.Acknowledged);
                if (r.Acquired == 0) await Task.Delay(10); // ponytail: fixed poll gap instead of the notifier; same for every arm
            }
        }

        async Task Cleanup()
        {
            // The library's cleanup statement, on a cadence scaled down with the run; cutoff = now - retention.
            while (!stop.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(s.CleanupSeconds), stop.Token); }
                catch (OperationCanceledException) { return; }
                int n;
                do
                {
                    await using var cmd = cleanupSource.CreateCommand(DeleteProcessedSql);
                    cmd.Parameters.AddWithValue(now - s.Retention + Stopwatch.GetElapsedTime(started));
                    cmd.Parameters.AddWithValue(1000);
                    n = await cmd.ExecuteNonQueryAsync();
                    Interlocked.Add(ref deleted, n);
                } while (n == 1000 && !stop.IsCancellationRequested);
            }
        }

        async Task Pin()
        {
            // Holds the xmin horizon as a long report or an idle-in-transaction session would: an xid kept for PinSeconds.
            if (s.PinSeconds <= 0) return;
            try { await Task.Delay(TimeSpan.FromSeconds(s.DurationSeconds / 3.0), stop.Token); }
            catch (OperationCanceledException) { return; }
            await using var connection = await pinSource.OpenConnectionAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await using (var cmd = new NpgsqlCommand("SELECT txid_current()", connection, tx)) await cmd.ExecuteScalarAsync();
            Volatile.Write(ref pinStart, Stopwatch.GetElapsedTime(started).TotalSeconds);
            Console.WriteLine($"[e5 {arm}#{index}] pin start t={pinStart:F1}s for {s.PinSeconds}s");
            try { await Task.Delay(TimeSpan.FromSeconds(s.PinSeconds), stop.Token); }
            catch (OperationCanceledException) { } // the run ended inside the pin: release it now
            await tx.RollbackAsync();
            Volatile.Write(ref pinEnd, Stopwatch.GetElapsedTime(started).TotalSeconds);
            Console.WriteLine($"[e5 {arm}#{index}] pin end t={pinEnd:F1}s");
        }

        var workers = Enumerable.Range(0, s.Producers).Select(_ => Task.Run(Produce))
            .Append(Task.Run(Dispatch)).Append(Task.Run(Cleanup)).Append(Task.Run(Pin)).ToArray();
        var windows = new List<Window>();
        var all = new List<double>();
        using (var timer = new PeriodicTimer(TimeSpan.FromSeconds(s.SampleSeconds)))
        {
            while (await timer.WaitForNextTickAsync())
            {
                var faulted = workers.FirstOrDefault(w => w.IsFaulted);
                if (faulted is not null) await faulted;
                var reads = new List<double>();
                while (window.TryDequeue(out var v)) reads.Add(v);
                reads.Sort();
                all.AddRange(reads);
                var (t, p, d, x) = (Stopwatch.GetElapsedTime(started).TotalSeconds, Interlocked.Read(ref produced), Interlocked.Read(ref dispatched), Interlocked.Read(ref deleted));
                var pinned = !double.IsNaN(Volatile.Read(ref pinStart)) && double.IsNaN(Volatile.Read(ref pinEnd));
                var claim = await Explain(admin, "");
                var bounded = s.Claim == "after-last" ? await Explain(admin, await AfterLastBound(admin)) : null;
                windows.Add(await Sample(admin, t, reads, pgstattuple, p, d, x, claim, bounded, pinned));
                var w = windows[^1];
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"[e5 {arm}#{index}] t={w.T:F0}s p99={w.P99:F2}ms pendingIdx={w.PendingIndexBytes / 1024}KiB dead={w.DeadTup} av={w.Autovacuums - avBase} claim={w.Claim.Ms:F3}ms hit={w.Claim.HitBlocks} read={w.Claim.ReadBlocks} rows={w.Claim.Rows}") +
                    (bounded is null ? "" : string.Create(CultureInfo.InvariantCulture, $" bounded={bounded.Ms:F3}ms hit={bounded.HitBlocks} read={bounded.ReadBlocks} rows={bounded.Rows}")) +
                    (pinned ? " PINNED" : ""));
                if (Stopwatch.GetElapsedTime(started).TotalSeconds >= s.DurationSeconds) break;
            }
        }
        await stop.CancelAsync();
        await Task.WhenAll(workers);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;

        double? exactDead = null, exactFree = null;
        if (pgstattuple)
        {
            await using var cmd = admin.CreateCommand("SELECT dead_tuple_percent, free_percent FROM pgstattuple('outbox.outbox_messages')");
            await using var r = await cmd.ExecuteReaderAsync();
            await r.ReadAsync();
            (exactDead, exactFree) = (r.GetDouble(0), r.GetDouble(1));
        }
        var endPlan = await Explain(admin, "");
        await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(output, "statements.csv"), run);
        await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(output, "relations.csv"), run, "outbox");

        all.Sort();
        var p99s = windows.Where(w => w.T >= 10 && w.Reads > 0).Select(w => w.P99).ToArray();
        var third = p99s.Length / 3;
        double first = third > 0 ? Median(p99s[..third]) : double.NaN, last = third > 0 ? Median(p99s[^third..]) : double.NaN;
        var lastWindow = windows[^1];
        var summary = new RunSummary(arm, index, order, version, pg, produced / elapsed,
            (long)(s.Rate * elapsed) - produced, produced - dispatched,
            Percentile(all, .50), Percentile(all, .90), Percentile(all, .99), Percentile(all, .999), all.Count > 0 ? all[^1] : double.NaN, all.Count,
            last / first, first, last, windows.Max(w => w.PendingIndexBytes), lastWindow.PendingIndexBytes, lastWindow.TableBytes,
            lastWindow.DeadTup, lastWindow.Autovacuums - avBase, exactDead, exactFree, startPlan, endPlan, pgstattuple,
            windows.Select(w => w.P99).ToArray(), double.IsNaN(pinStart) ? null : pinStart, double.IsNaN(pinEnd) ? null : pinEnd,
            windows.Select(w => w.Claim.HitBlocks).ToArray(), s.Claim == "after-last" ? windows.Select(w => w.Bounded!.HitBlocks).ToArray() : null, reloptions, trigger, insertTrigger,
            windows.Select(w => w.Claim.Rows).ToArray(), s.Claim == "after-last" ? windows.Select(w => w.Bounded!.Rows).ToArray() : null);

        var name = Path.Combine(output, "runs", run);
        await File.WriteAllTextAsync(name + ".json", JsonSerializer.Serialize(summary, Json));
        var csv = new StringBuilder("order,arm,process,t_s,reads,read_p50_ms,read_p99_ms,read_max_ms,pending_rows,table_bytes,pending_index_bytes,indexes_bytes,n_live_tup,n_dead_tup,autovacuum_count,autoanalyze_count,vacuum_phase,approx_dead_pct,approx_free_pct,pending_leaf_density,pending_leaf_pages,produced,dispatched,deleted,claim_ms,claim_hit_blocks,claim_read_blocks,claim_rows,bounded_ms,bounded_hit_blocks,bounded_read_blocks,bounded_rows,pinned\n");
        foreach (var w in windows)
            csv.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{order},{arm},{index},{w.T:F1},{w.Reads},{w.P50:F3},{w.P99:F3},{w.Max:F3},{w.Pending},{w.TableBytes},{w.PendingIndexBytes},{w.IndexesBytes},{w.LiveTup},{w.DeadTup},{w.Autovacuums - avBase},{w.Autoanalyzes},{w.VacuumPhase},{w.ApproxDeadPct},{w.ApproxFreePct},{w.PendingLeafDensity},{w.PendingLeafPages},{w.Produced},{w.Dispatched},{w.Deleted},{w.Claim.Ms:F3},{w.Claim.HitBlocks},{w.Claim.ReadBlocks},{w.Claim.Rows},{w.Bounded?.Ms:F3},{w.Bounded?.HitBlocks},{w.Bounded?.ReadBlocks},{w.Bounded?.Rows},{(w.Pinned ? 1 : 0)}"));
        await File.WriteAllTextAsync(name + ".csv", csv.ToString());
    }

    private static async Task<Window> Sample(NpgsqlDataSource admin, double t, List<double> reads, bool pgstattuple, long produced, long dispatched, long deleted,
        PlanSample claim, PlanSample? bounded, bool pinned)
    {
        await using var cmd = admin.CreateCommand("""
            SELECT (SELECT count(*) FROM outbox.outbox_messages WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL),
                   pg_relation_size('outbox.outbox_messages'), pg_relation_size('outbox."IX_outbox_messages_fresh"') + pg_relation_size('outbox."IX_outbox_messages_due"'),
                   pg_indexes_size('outbox.outbox_messages'), s.n_live_tup, s.n_dead_tup, s.autovacuum_count, s.autoanalyze_count,
                   coalesce((SELECT phase FROM pg_stat_progress_vacuum WHERE relid = s.relid LIMIT 1), '')
            FROM pg_stat_user_tables s WHERE s.relid = 'outbox.outbox_messages'::regclass
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        var w = new Window(t, reads.Count, Percentile(reads, .50), Percentile(reads, .99), reads.Count > 0 ? reads[^1] : double.NaN,
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetString(8),
            null, null, null, null, produced, dispatched, deleted, claim, bounded, pinned);
        await r.DisposeAsync();
        if (!pgstattuple) return w;
        await using var stat = admin.CreateCommand("""
            SELECT a.dead_tuple_percent, a.approx_free_percent, i.avg_leaf_density, i.leaf_pages
            FROM pgstattuple_approx('outbox.outbox_messages') a, pgstatindex('outbox."IX_outbox_messages_fresh"') i
            """);
        await using var sr = await stat.ExecuteReaderAsync();
        await sr.ReadAsync();
        return w with { ApproxDeadPct = sr.GetDouble(0), ApproxFreePct = sr.GetDouble(1), PendingLeafDensity = sr.GetDouble(2), PendingLeafPages = sr.GetInt64(3) };
    }

    /// <summary>
    /// EXPLAIN ANALYZE of the fresh claim in a rolled-back transaction: time and the statement's shared blocks hit and read.
    /// <paramref name="bound"/> is empty for the claim as shipped, or an extra qual (see <see cref="AfterLastBound"/>).
    /// </summary>
    private static async Task<PlanSample> Explain(NpgsqlDataSource admin, string bound)
    {
        await using var connection = await admin.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + string.Format(CultureInfo.InvariantCulture, ReadSql, bound), connection, tx);
        using var doc = JsonDocument.Parse((string)(await cmd.ExecuteScalarAsync())!);
        await tx.RollbackAsync();
        var root = doc.RootElement[0];
        var plan = root.GetProperty("Plan");
        // "Actual Rows" of the top node (LockRows, one loop) is what the claim returned; PostgreSQL 18 prints it as a decimal.
        return new PlanSample(root.GetProperty("Execution Time").GetDouble(),
            plan.GetProperty("Shared Hit Blocks").GetInt64(), plan.GetProperty("Shared Read Blocks").GetInt64(),
            (long)plan.GetProperty("Actual Rows").GetDouble());
    }

    /// <summary>
    /// Diagnostic only (--claim after-last), the completed-prefix floor: the claim bounded below by the highest id whose row
    /// is processed. The proposal of ideas-review-2026-11-22-second-pass.md section 1 bounds by the highest claimed id
    /// instead, which sits at or above this floor, so this prices a looser bound than the proposal's.
    /// </summary>
    private static async Task<string> AfterLastBound(NpgsqlDataSource admin)
    {
        var floor = await Scalar(admin, "SELECT id FROM outbox.outbox_messages WHERE processed_on_utc IS NOT NULL ORDER BY id DESC LIMIT 1"); // no max(uuid) before PostgreSQL 18
        return $" AND id > '{(string.IsNullOrEmpty(floor) ? Guid.Empty.ToString() : Guid.Parse(floor).ToString())}'::uuid";
    }

    // ---------------- report ----------------

    private static string Markdown(Settings s, Dictionary<string, string> env, List<RunSummary> runs)
    {
        var md = new StringBuilder();
        string F(double v, string f = "F2") => double.IsNaN(v) ? "n/a" : v.ToString(f, CultureInfo.InvariantCulture);
        string Kib(double v) => F(v / 1024, "F0");
        md.AppendLine("# E5: sustained churn, per-table autovacuum: shipped vs threshold vs PostgreSQL defaults").AppendLine();
        md.AppendLine("## Environment").AppendLine();
        foreach (var (k, v) in env) md.AppendLine($"- {k}: {v}");
        if (runs.Count > 0)
        {
            md.AppendLine($"- postgres: {runs[0].ServerVersion}");
            md.AppendLine("- pg settings (first run): " + string.Join(", ", runs[0].PgSettings.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}")));
            if (runs.Any(r => !r.PgSettings.OrderBy(kv => kv.Key).SequenceEqual(runs[0].PgSettings.OrderBy(kv => kv.Key))))
                md.AppendLine("- WARNING: pg settings differ between runs; see runs/*.json");
            md.AppendLine($"- pgstattuple available: {runs.All(r => r.Pgstattuple)}");
        }
        md.AppendLine().AppendLine("## Workload").AppendLine();
        md.AppendLine($"Completion: `--completion {s.Completion}` ({s.CompletionMode}). With delete, and with inline at payloads up to about 2,000 B stored, the dispatcher deletes each row and the cleanup DELETE finds only the seeded history, so the table shrinks as the seed ages out; compare arms within one completion mode.").AppendLine();
        md.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Fresh `{s.Image}` container per process (fsync, synchronous_commit, full_page_writes on; autovacuum_naptime={s.NaptimeSeconds}s). " +
            $"Seed {s.SeedRows:N0} processed rows ({s.Payload + 40} B content) spread over a {s.Retention.TotalSeconds:F0} s retention window, VACUUM ANALYZE, CHECKPOINT. " +
            $"Then {s.DurationSeconds} s of {s.Rate} msg/s from {s.Producers} fixed-rate producers ({s.PerTx} msg/tx, Array writer), one dispatch loop " +
            $"(batch {s.Batch}, null publisher, 10 ms poll gap when empty) and the library's cleanup DELETE every {s.CleanupSeconds} s with cutoff now - retention. " +
            $"Arm `shipped`: the reloptions the migrations set, untouched. " +
            $"Arm `threshold`: `ALTER TABLE outbox.outbox_messages SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = {s.Threshold}, autovacuum_vacuum_insert_scale_factor = 0, autovacuum_vacuum_insert_threshold = {s.Threshold})`, the rest as shipped. " +
            $"Arm `pgdefault`: `ALTER TABLE outbox.outbox_messages RESET (...)` of every reloption the migrations set, i.e. PostgreSQL's defaults. The reloptions in effect per arm are under Vacuum cycles. " +
            $"Arms run: {string.Join(", ", s.Arms)}. {s.Processes} fresh processes per arm; process i runs the arms in that order when i is even and reversed when odd{(s.Processes % 2 == 0 ? "" : " (WARNING: an odd count, so the order is not balanced)")}. " +
            $"Shortened from the spec's 1-2 h: see the README."));
        if (s.PinSeconds > 0)
            md.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Pin: a separate session holds an xid (`BEGIN; SELECT txid_current();`) for {s.PinSeconds} s from one third of the run, then rolls back.");
        md.AppendLine().AppendLine("## Per run").AppendLine();
        md.AppendLine("| # | arm | proc | msg/s | backlog | autovac | read p50 | p90 | p99 | p99.9 | max | p99 first⅓ | p99 last⅓ | drift | pending idx peak KiB | final KiB | table KiB | n_dead_tup | dead % (exact) | free % | EXPLAIN start ms/hit/read | end ms/hit/read | pin s | p99 per window |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in runs)
            md.AppendLine(CultureInfo.InvariantCulture,
                $"| {r.Order} | {r.Arm} | {r.Index} | {F(r.AchievedRate, "F0")} | {r.Backlog} | {r.Autovacuums} | {F(r.ReadP50)} | {F(r.ReadP90)} | {F(r.ReadP99)} | {F(r.ReadP999)} | {F(r.ReadMax)} | {F(r.FirstThirdP99)} | {F(r.LastThirdP99)} | {F(r.DriftRatio)} | {Kib(r.PeakPendingIndexBytes)} | {Kib(r.FinalPendingIndexBytes)} | {Kib(r.FinalTableBytes)} | {r.FinalDeadTup} | {F(r.ExactDeadPct ?? double.NaN)} | {F(r.ExactFreePct ?? double.NaN)} | {Plan(r.StartPlan)} | {Plan(r.EndPlan)} | {(r.PinStart is { } a ? $"{F(a, "F0")}-{F(r.PinEnd ?? double.NaN, "F0")}" : "")} | {Spark(r.WindowP99)} |");
        md.AppendLine().AppendLine("## Claim buffers per window").AppendLine();
        md.AppendLine("Shared blocks hit by `EXPLAIN (ANALYZE, BUFFERS)` of the fresh claim, sampled every window, and the rows the claim returned " +
            "(LIMIT 100; raw.csv has hit, read and rows per window). " +
            "`bounded` is diagnostic only, the completed-prefix floor (`AND id >` the highest id with `processed_on_utc IS NOT NULL`): " +
            "the proposal's floor, the highest claimed id, differs. The two EXPLAINs run one after the other while producers and the dispatcher run " +
            "(SKIP LOCKED passes over the dispatcher's locked rows), so their row counts differ by timing; only bounded rows below claim rows over many windows suggest the bound skipped pending rows.").AppendLine();
        md.AppendLine("| # | arm | claim hit min / median / max | per window | claim rows min / median / max | bounded (diagnostic) hit min / median / max | per window | bounded (diagnostic) rows min / median / max |").AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var r in runs)
        {
            string Range(long[]? v) => v is not { Length: > 0 } ? "n/a" : $"{v.Min()} / {F(Median(v.Select(x => (double)x).ToArray()), "F0")} / {v.Max()}";
            string Bars(long[]? v) => v is null ? "" : Spark(v.Select(x => (double)x).ToArray());
            md.AppendLine($"| {r.Order} | {r.Arm} | {Range(r.WindowClaimHits)} | {Bars(r.WindowClaimHits)} | {Range(r.WindowClaimRows)} | {Range(r.WindowBoundedHits)} | {Bars(r.WindowBoundedHits)} | {Range(r.WindowBoundedRows)} |");
        }
        md.AppendLine().AppendLine("## Vacuum cycles").AppendLine();
        md.AppendLine("Autovacuum runs seen on outbox.outbox_messages per run: " + string.Join(", ", runs.Select(r => $"{r.Order} ({r.Arm}): {r.Autovacuums}"))).AppendLine();
        md.AppendLine("| arm | reloptions in effect (pg_class.reloptions) | dead-tuple trigger (at start) | insert trigger (at start) | autovacuums min / max over runs | verdict |").AppendLine("|---|---|---|---|---|---|");
        foreach (var arm in s.Arms)
        {
            var mine = runs.Where(r => r.Arm == arm).ToList();
            var verdict = HasEnoughVacuums(runs, arm) ? "yes" : $"not enough vacuum cycles (need {Settings.MinVacuumRuns} in every run): {Raise(arm)}";
            md.AppendLine(mine.Count == 0 ? $"| {arm} | n/a | n/a | n/a | n/a | no runs |" : string.Create(CultureInfo.InvariantCulture,
                $"| {arm} | {(mine[0].Reloptions.Length == 0 ? "(none)" : $"`{mine[0].Reloptions}`")} | {mine[0].TriggerDeadTuples:N0} (about {mine[0].TriggerDeadTuples / (2.0 * s.Rate):F0} s) | {mine[0].TriggerInserts:N0} (about {mine[0].TriggerInserts / (double)s.Rate:F0} s) | {mine.Min(r => r.Autovacuums)} / {mine.Max(r => r.Autovacuums)} | {verdict} |"));
        }
        md.AppendLine().AppendLine(string.Create(CultureInfo.InvariantCulture, $"Autovacuum vacuums the table when either trigger is crossed, checked every {s.NaptimeSeconds} s (autovacuum_naptime), " +
            $"so the one crossed sooner drives the cycles. Both are PostgreSQL 17's formulas over the reloptions above, else the server settings: " +
            $"dead tuples > autovacuum_vacuum_threshold + autovacuum_vacuum_scale_factor x reltuples, and inserts since the last vacuum > " +
            $"autovacuum_vacuum_insert_threshold + autovacuum_vacuum_insert_scale_factor x reltuples. The seconds assume about {2 * s.Rate} dead tuples/s " +
            $"(the dispatcher's UPDATE plus the cleanup DELETE) and {s.Rate} inserts/s; page pruning lowers n_dead_tup, so the dead-tuple time is a lower bound."));
        var judged = s.Arms.Where(a => HasEnoughVacuums(runs, a)).ToArray();
        if (judged.Length == 0)
        {
            md.AppendLine().AppendLine("No verdict for any arm: not enough vacuum cycles.");
            AppendFooter(md, s, runs);
            return md.ToString();
        }
        md.AppendLine().AppendLine("## Per arm (min / median / max over processes)").AppendLine();
        md.AppendLine("An arm with too few vacuum cycles shows `not enough vacuum cycles` instead of numbers. " +
            string.Create(CultureInfo.InvariantCulture, $"An arm enters the comparison only when every run kept the fixed rate (achieved within {Settings.RateTolerance * 100:F0}% of {s.Rate} msg/s) ") +
            string.Create(CultureInfo.InvariantCulture, $"and ended with a backlog of at most {Settings.MaxBacklogSeconds} s of production ({Settings.MaxBacklogSeconds * s.Rate} msgs); ") +
            "otherwise its numbers carry `not comparable: rate not kept`.").AppendLine();
        md.AppendLine("| metric | " + string.Join(" | ", s.Arms) + " |").AppendLine("|---|" + string.Concat(s.Arms.Select(_ => "---|")));
        (string Name, Func<RunSummary, double> Get, string Format)[] metrics =
        [
            ("read p99 ms (whole run)", r => r.ReadP99, "F2"), ("read p99.9 ms", r => r.ReadP999, "F2"),
            ("p99 drift (median window p99, last⅓ / first⅓)", r => r.DriftRatio, "F2"), ("p99 last⅓ ms", r => r.LastThirdP99, "F2"),
            ("pending index peak KiB", r => r.PeakPendingIndexBytes / 1024.0, "F0"), ("pending index final KiB", r => r.FinalPendingIndexBytes / 1024.0, "F0"),
            ("table final KiB", r => r.FinalTableBytes / 1024.0, "F0"), ("n_dead_tup final", r => r.FinalDeadTup, "F0"),
            ("dead tuple % (pgstattuple)", r => r.ExactDeadPct ?? double.NaN, "F2"), ("autovacuums during run", r => r.Autovacuums, "F0"),
            ("EXPLAIN claim shared blocks hit at end", r => r.EndPlan.HitBlocks, "F0"), ("EXPLAIN claim shared blocks read at end", r => r.EndPlan.ReadBlocks, "F0"),
            ("claim shared blocks hit, max window", r => r.WindowClaimHits.DefaultIfEmpty().Max(), "F0"),
            ("achieved msg/s", r => r.AchievedRate, "F0"), ("backlog at end", r => r.Backlog, "F0"),
        ];
        foreach (var (name, get, format) in metrics)
        {
            string Cell(string arm)
            {
                if (!judged.Contains(arm)) return "not enough vacuum cycles";
                var v = runs.Where(r => r.Arm == arm).Select(get).Order().ToArray();
                var numbers = $"{F(v[0], format)} / {F(Median(v), format)} / {F(v[^1], format)}";
                return runs.Where(r => r.Arm == arm).All(r => KeptRate(s, r)) ? numbers : "not comparable: rate not kept: " + numbers;
            }
            md.AppendLine($"| {name} | " + string.Join(" | ", s.Arms.Select(Cell)) + " |");
        }
        AppendFooter(md, s, runs);
        return md.ToString();
    }

    private static void AppendFooter(StringBuilder md, Settings s, List<RunSummary> runs)
    {
        md.AppendLine().AppendLine("## Validity checks").AppendLine();
        foreach (var r in runs.Where(r => r.Autovacuums < Settings.MinVacuumRuns))
            md.AppendLine($"- {r.Arm} run {r.Order} saw {r.Autovacuums} autovacuum runs (need {Settings.MinVacuumRuns}): {Raise(r.Arm)}.");
        foreach (var r in runs.Where(r => !KeptRate(s, r)))
            md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"- {r.Arm} run {r.Order}: not comparable: rate not kept: achieved {r.AchievedRate:F0} msg/s (target {s.Rate}, need within {Settings.RateTolerance * 100:F0}%), backlog {r.Backlog} (need at most {Settings.MaxBacklogSeconds * s.Rate}), producers lagged {r.ProduceLag} msgs."));
        md.AppendLine().AppendLine("Pending index = IX_outbox_messages_fresh + IX_outbox_messages_due bytes; leaf density/pages are of the fresh index. " +
            "statements.csv and relations.csv are written per run (pg_stat_statements reset at run start; relations at run end).");
        md.AppendLine().AppendLine("Window p99 sparkline is per run on its own scale (min to max). Raw per-window rows: raw.csv.");
    }

    /// <summary>
    /// True when the run kept the fixed rate (achieved within <see cref="Settings.RateTolerance"/> of --rate) and ended with a
    /// comparable backlog (produced - dispatched at most <see cref="Settings.MaxBacklogSeconds"/> s of --rate, the bound the
    /// validity check used before). Only an arm whose runs all pass enters the comparison.
    /// </summary>
    private static bool KeptRate(Settings s, RunSummary r) =>
        Math.Abs(r.AchievedRate - s.Rate) <= Settings.RateTolerance * s.Rate && r.Backlog <= (long)Settings.MaxBacklogSeconds * s.Rate;

    /// <summary>True when the arm has runs and every one of them saw at least <see cref="Settings.MinVacuumRuns"/> autovacuums.</summary>
    private static bool HasEnoughVacuums(List<RunSummary> runs, string arm) =>
        runs.Any(r => r.Arm == arm) && runs.Where(r => r.Arm == arm).All(r => r.Autovacuums >= Settings.MinVacuumRuns);

    /// <summary>What to change for an arm that vacuumed too rarely.</summary>
    private static string Raise(string arm) => arm switch
    {
        // Both triggers scale with reltuples (about --seed-rows): 600k seeded rows need about 120k dead tuples or 121k inserts.
        "pgdefault" => "the dead-tuple trigger (50 + 0.2 x reltuples) and the insert trigger (1000 + 0.2 x reltuples) both grow with reltuples, about --seed-rows: raise --duration or lower --seed-rows",
        // Only the dead-tuple trigger moves; the migrations' insert trigger of 1,000 still crosses within every naptime.
        "threshold" => "both triggers are --threshold (dead tuples and inserts): raise --duration, lower --naptime or lower --threshold",
        _ => "the migrations' dead-tuple and insert triggers (1,000 each) are crossed within every naptime: raise --duration or lower --naptime",
    };

    private static string Plan(PlanSample p) => string.Create(CultureInfo.InvariantCulture, $"{p.Ms:F3}/{p.HitBlocks}/{p.ReadBlocks}");

    private static string Spark(double[] values)
    {
        const string bars = "▁▂▃▄▅▆▇█";
        var v = values.Where(x => !double.IsNaN(x)).ToArray();
        if (v.Length == 0) return "";
        double lo = v.Min(), hi = v.Max();
        return new string(values.Select(x => double.IsNaN(x) ? ' ' : bars[hi > lo ? (int)((x - lo) / (hi - lo) * 7) : 0]).ToArray());
    }

    // ---------------- helpers ----------------

    private static double Percentile(List<double> sorted, double p) =>
        sorted.Count == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static double Median(double[] values)
    {
        var v = values.Order().ToArray();
        return v.Length == 0 ? double.NaN : v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    private static async Task Exec(NpgsqlDataSource source, string sql, int timeout = 30)
    {
        await using var cmd = source.CreateCommand(sql);
        cmd.CommandTimeout = timeout;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var cmd = source.CreateCommand(sql);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }
}
