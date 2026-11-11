// E5: sustained churn under default autovacuum vs per-table autovacuum_vacuum_scale_factor=0 + threshold.
// Parent mode (default) records the environment, then runs fresh child processes ABBA-interleaved and writes
// results/<stamp>/summary.md + raw.csv. Child mode (--child) runs one arm in one fresh PostgreSQL container.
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
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Experiments.Shared;
using Testcontainers.PostgreSql;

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
    int SeedRows, int Threshold, int NaptimeSeconds, int SampleSeconds, int Batch, int CleanupSeconds, string Image)
{
    public static Settings Parse(string[] args)
    {
        string A(string name, string fallback) => Array.LastIndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        int I(string name, int fallback) => int.Parse(A(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        return new(I("--processes", 3), I("--duration", 100), I("--rate", 500), I("--per-tx", 10), I("--producers", 4),
            I("--payload", 512), I("--seed-rows", 600_000), I("--threshold", 10_000), I("--naptime", 15), I("--sample", 5),
            I("--batch", 100), I("--cleanup", 20), A("--image", "postgres:17-alpine"));
    }
    // Retention such that the seeded history ages out at the production rate: cleanup deletes about as fast as producers insert.
    public TimeSpan Retention => TimeSpan.FromSeconds((double)SeedRows / Rate);
}

internal sealed record Window(double T, int Reads, double P50, double P99, double Max, long Pending, long TableBytes,
    long PendingIndexBytes, long IndexesBytes, long LiveTup, long DeadTup, long Autovacuums, long Autoanalyzes, string VacuumPhase,
    double? ApproxDeadPct, double? ApproxFreePct, double? PendingLeafDensity, long? PendingLeafPages, long Produced, long Dispatched, long Deleted);

internal sealed record PlanSample(double Ms, long SharedBlocks);

internal sealed record RunSummary(string Arm, int Index, int Order, string ServerVersion, Dictionary<string, string> PgSettings,
    double AchievedRate, long ProduceLag, long Backlog, double ReadP50, double ReadP90, double ReadP99, double ReadP999, double ReadMax,
    int ReadCount, double DriftRatio, double FirstThirdP99, double LastThirdP99, long PeakPendingIndexBytes, long FinalPendingIndexBytes,
    long FinalTableBytes, long FinalDeadTup, long Autovacuums, double? ExactDeadPct, double? ExactFreePct, PlanSample StartPlan,
    PlanSample EndPlan, bool Pgstattuple, double[] WindowP99);

internal static class Program
{
    private const int TypeId = 9105;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    // Mirrors NpgsqlOutboxStore.ReadSql (internal to the library) for the EXPLAIN probe.
    private const string ReadSql = """
        SELECT id, type_id, retry_count, octet_length(content), content
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY id LIMIT 100 FOR UPDATE SKIP LOCKED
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

        // ABBA interleave: process i runs default,tuned when i is even, tuned,default when odd.
        var order = 0;
        for (var i = 0; i < s.Processes; i++)
        foreach (var arm in i % 2 == 0 ? new[] { "default", "tuned" } : new[] { "tuned", "default" })
        {
            Console.WriteLine($"[e5] process {i} arm {arm} (run {order + 1}/{s.Processes * 2})");
            var exit = await RunChild(args, arm, i, order++, output);
            if (exit != 0) { Console.Error.WriteLine($"[e5] child failed with exit code {exit}; aborting."); return exit; }
        }

        var runs = Directory.GetFiles(Path.Combine(output, "runs"), "*.json").Order(StringComparer.Ordinal)
            .Select(f => JsonSerializer.Deserialize<RunSummary>(File.ReadAllText(f))!).OrderBy(r => r.Order).ToList();
        var raw = new StringBuilder();
        foreach (var file in Directory.GetFiles(Path.Combine(output, "runs"), "*.csv").Order(StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(file);
            if (raw.Length == 0) raw.AppendLine(lines[0]);
            foreach (var line in lines.Skip(1)) raw.AppendLine(line);
        }
        await File.WriteAllTextAsync(Path.Combine(output, "raw.csv"), raw.ToString());
        await File.WriteAllTextAsync(Path.Combine(output, "summary.md"), Markdown(s, environment, runs));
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
        if (arm is not ("default" or "tuned")) throw new ArgumentException("arm must be default or tuned");
        // The Testcontainers module defaults to fsync/synchronous_commit/full_page_writes off; later -c flags win, and SHOW checks it.
        var container = new PostgreSqlBuilder().WithImage(s.Image)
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
            throw new InvalidOperationException("E5 requires fsync=on and synchronous_commit=on.");
        if (pg["autovacuum_naptime"] != s.NaptimeSeconds + "s") throw new InvalidOperationException("autovacuum_naptime did not apply: " + pg["autovacuum_naptime"]);
        var version = (await Scalar(admin, "SELECT version()"))!;

        // Production migrations, so the pending/processed/dead-letter partial indexes are the real ones.
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options))
            await context.Database.MigrateAsync();
        await Exec(admin, $"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({TypeId}, 'E5.Autovacuum.Event')");

        // Retained history: processed rows spread over one retention window at the production rate. It sets the default arm's
        // trigger at 50 + 0.2 * SeedRows dead tuples, which the run must not reach (checked and reported as autovacuum count).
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
        if (arm == "tuned")
            await Exec(admin, $"ALTER TABLE outbox.outbox_messages SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = {s.Threshold})");
        var avBase = long.Parse((await Scalar(admin, "SELECT autovacuum_count FROM pg_stat_user_tables WHERE relid = 'outbox.outbox_messages'::regclass"))!, CultureInfo.InvariantCulture);
        var startPlan = await Explain(admin);

        MessageTypeHelper.Add(TypeId, typeof(Event));
        await using var producerSource = Source(cs, "e5-producer", s.Producers + 2);
        await using var dispatchSource = Source(cs, "e5-dispatch", 4);
        await using var cleanupSource = Source(cs, "e5-cleanup", 1);
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IOutboxSerializer>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        services.AddSingleton<IOutboxPublisher>(new NullPublisher());
        services.AddNpgsqlOutboxServices(producerSource, dispatchDataSource: dispatchSource, writerMode: OutboxWriterMode.Array);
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
                if (r.Retried != 0 || r.PublisherUnavailable) throw new InvalidOperationException("Dispatch retried with a null publisher.");
                Interlocked.Add(ref dispatched, r.Acknowledged);
                if (r.Acquired == 0) await Task.Delay(10); // ponytail: fixed poll gap instead of the notifier; same for both arms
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

        var workers = Enumerable.Range(0, s.Producers).Select(_ => Task.Run(Produce))
            .Append(Task.Run(Dispatch)).Append(Task.Run(Cleanup)).ToArray();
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
                windows.Add(await Sample(admin, t, reads, pgstattuple, p, d, x));
                Console.WriteLine($"[e5 {arm}#{index}] t={windows[^1].T:F0}s p99={windows[^1].P99:F2}ms pendingIdx={windows[^1].PendingIndexBytes / 1024}KiB dead={windows[^1].DeadTup} av={windows[^1].Autovacuums - avBase}");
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
        var endPlan = await Explain(admin);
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
            windows.Select(w => w.P99).ToArray());

        var name = Path.Combine(output, "runs", run);
        await File.WriteAllTextAsync(name + ".json", JsonSerializer.Serialize(summary, Json));
        var csv = new StringBuilder("order,arm,process,t_s,reads,read_p50_ms,read_p99_ms,read_max_ms,pending_rows,table_bytes,pending_index_bytes,indexes_bytes,n_live_tup,n_dead_tup,autovacuum_count,autoanalyze_count,vacuum_phase,approx_dead_pct,approx_free_pct,pending_leaf_density,pending_leaf_pages,produced,dispatched,deleted\n");
        foreach (var w in windows)
            csv.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{order},{arm},{index},{w.T:F1},{w.Reads},{w.P50:F3},{w.P99:F3},{w.Max:F3},{w.Pending},{w.TableBytes},{w.PendingIndexBytes},{w.IndexesBytes},{w.LiveTup},{w.DeadTup},{w.Autovacuums - avBase},{w.Autoanalyzes},{w.VacuumPhase},{w.ApproxDeadPct},{w.ApproxFreePct},{w.PendingLeafDensity},{w.PendingLeafPages},{w.Produced},{w.Dispatched},{w.Deleted}"));
        await File.WriteAllTextAsync(name + ".csv", csv.ToString());
    }

    private static async Task<Window> Sample(NpgsqlDataSource admin, double t, List<double> reads, bool pgstattuple, long produced, long dispatched, long deleted)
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
            null, null, null, null, produced, dispatched, deleted);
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

    /// <summary>EXPLAIN ANALYZE of the dispatch read in a rolled-back transaction: time and shared buffers touched.</summary>
    private static async Task<PlanSample> Explain(NpgsqlDataSource admin)
    {
        await using var connection = await admin.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + ReadSql, connection, tx);
        using var doc = JsonDocument.Parse((string)(await cmd.ExecuteScalarAsync())!);
        await tx.RollbackAsync();
        var root = doc.RootElement[0];
        var plan = root.GetProperty("Plan");
        return new PlanSample(root.GetProperty("Execution Time").GetDouble(),
            plan.GetProperty("Shared Hit Blocks").GetInt64() + plan.GetProperty("Shared Read Blocks").GetInt64());
    }

    // ---------------- report ----------------

    private static string Markdown(Settings s, Dictionary<string, string> env, List<RunSummary> runs)
    {
        var md = new StringBuilder();
        string F(double v, string f = "F2") => double.IsNaN(v) ? "n/a" : v.ToString(f, CultureInfo.InvariantCulture);
        string Kib(double v) => F(v / 1024, "F0");
        md.AppendLine("# E5: sustained churn, default autovacuum vs per-table scale_factor=0 + threshold").AppendLine();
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
        md.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Fresh `{s.Image}` container per process (fsync, synchronous_commit, full_page_writes on; autovacuum_naptime={s.NaptimeSeconds}s). " +
            $"Seed {s.SeedRows:N0} processed rows ({s.Payload + 40} B content) spread over a {s.Retention.TotalSeconds:F0} s retention window, VACUUM ANALYZE, CHECKPOINT. " +
            $"Then {s.DurationSeconds} s of {s.Rate} msg/s from {s.Producers} fixed-rate producers ({s.PerTx} msg/tx, Array writer), one dispatch loop " +
            $"(batch {s.Batch}, null publisher, 10 ms poll gap when empty) and the library's cleanup DELETE every {s.CleanupSeconds} s with cutoff now - retention. " +
            $"Arm `tuned`: `ALTER TABLE outbox.outbox_messages SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = {s.Threshold})`. " +
            $"Arm `default`: no reloptions, trigger at 50 + 0.2 x {s.SeedRows:N0} dead tuples. {s.Processes} fresh processes per arm, ABBA order. " +
            $"Shortened from the spec's 1-2 h: see the README."));
        md.AppendLine().AppendLine("## Per run").AppendLine();
        md.AppendLine("| # | arm | proc | msg/s | backlog | autovac | read p50 | p90 | p99 | p99.9 | max | p99 first⅓ | p99 last⅓ | drift | pending idx peak KiB | final KiB | table KiB | n_dead_tup | dead % (exact) | free % | EXPLAIN start ms/bufs | end ms/bufs | p99 per window |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in runs)
            md.AppendLine(CultureInfo.InvariantCulture,
                $"| {r.Order} | {r.Arm} | {r.Index} | {F(r.AchievedRate, "F0")} | {r.Backlog} | {r.Autovacuums} | {F(r.ReadP50)} | {F(r.ReadP90)} | {F(r.ReadP99)} | {F(r.ReadP999)} | {F(r.ReadMax)} | {F(r.FirstThirdP99)} | {F(r.LastThirdP99)} | {F(r.DriftRatio)} | {Kib(r.PeakPendingIndexBytes)} | {Kib(r.FinalPendingIndexBytes)} | {Kib(r.FinalTableBytes)} | {r.FinalDeadTup} | {F(r.ExactDeadPct ?? double.NaN)} | {F(r.ExactFreePct ?? double.NaN)} | {F(r.StartPlan.Ms, "F3")}/{r.StartPlan.SharedBlocks} | {F(r.EndPlan.Ms, "F3")}/{r.EndPlan.SharedBlocks} | {Spark(r.WindowP99)} |");
        md.AppendLine().AppendLine("## Per arm (min / median / max over processes)").AppendLine();
        md.AppendLine("| metric | default | tuned |").AppendLine("|---|---|---|");
        (string Name, Func<RunSummary, double> Get, string Format)[] metrics =
        [
            ("read p99 ms (whole run)", r => r.ReadP99, "F2"), ("read p99.9 ms", r => r.ReadP999, "F2"),
            ("p99 drift (median window p99, last⅓ / first⅓)", r => r.DriftRatio, "F2"), ("p99 last⅓ ms", r => r.LastThirdP99, "F2"),
            ("pending index peak KiB", r => r.PeakPendingIndexBytes / 1024.0, "F0"), ("pending index final KiB", r => r.FinalPendingIndexBytes / 1024.0, "F0"),
            ("table final KiB", r => r.FinalTableBytes / 1024.0, "F0"), ("n_dead_tup final", r => r.FinalDeadTup, "F0"),
            ("dead tuple % (pgstattuple)", r => r.ExactDeadPct ?? double.NaN, "F2"), ("autovacuums during run", r => r.Autovacuums, "F0"),
            ("EXPLAIN read shared buffers at end", r => r.EndPlan.SharedBlocks, "F0"), ("achieved msg/s", r => r.AchievedRate, "F0"),
            ("backlog at end", r => r.Backlog, "F0"),
        ];
        foreach (var (name, get, format) in metrics)
        {
            string Cell(string arm)
            {
                var v = runs.Where(r => r.Arm == arm).Select(get).Order().ToArray();
                return v.Length == 0 ? "n/a" : $"{F(v[0], format)} / {F(Median(v), format)} / {F(v[^1], format)}";
            }
            md.AppendLine($"| {name} | {Cell("default")} | {Cell("tuned")} |");
        }
        md.AppendLine().AppendLine("## Validity checks").AppendLine();
        foreach (var r in runs.Where(r => r.Arm == "default" && r.Autovacuums > 0))
            md.AppendLine($"- default run {r.Order} autovacuumed {r.Autovacuums}x: the seed was too small to model the gap between production vacuums; raise --seed-rows.");
        foreach (var r in runs.Where(r => r.Arm == "tuned" && r.Autovacuums == 0))
            md.AppendLine($"- tuned run {r.Order} never autovacuumed: lower --threshold or --naptime, or run longer.");
        foreach (var r in runs.Where(r => r.ProduceLag > s.Rate * 2 || r.Backlog > s.Rate * 2))
            md.AppendLine($"- run {r.Order}: producers lagged {r.ProduceLag} msgs or backlog {r.Backlog}; the rate was not fixed.");
        md.AppendLine().AppendLine("Pending index = IX_outbox_messages_fresh + IX_outbox_messages_due bytes; leaf density/pages are of the fresh index. " +
            "statements.csv and relations.csv are written per run (pg_stat_statements reset at run start; relations at run end).");
        md.AppendLine().AppendLine("Window p99 sparkline is per run on its own scale (min to max). Raw per-window rows: raw.csv.");
        return md.ToString();
    }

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
