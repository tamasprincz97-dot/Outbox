// E12: split layout against single table (design docs/design/2026-11-09-storage-layouts.md section 7, with REVISIONS 4-7).
// Every arm runs through the real registrations (AddNpgsqlOutboxServices + AddOutboxStorageLayout + AddOutboxCompletion, and
// AddOutboxPartitioning for the -P arms), the real dispatcher and an in-process publisher with failure injection. No prototype
// SQL: arms differ only by ALTER / CREATE TRIGGER / EnableSql / the L1-LP DDL applied to a fresh cell database.
//
//   dotnet run -c Release --project benchmarks/Experiments/e12-split-layout -- [--profile standard|full] [--smoke] [--dry-run]
//   options: --reps 3 --window 60 --warmup 20 --drain 20000 --per-commit 10 --arms L1-U,S-U --payloads 1k,M [--grid] --output <dir>
//            --soak <minutes> [--hold-snapshot] --apply-server-settings --pg-container outbox-comparisons-pg
//
// PostgreSQL: OUTBOX_COMPARISON_CONNECTION (default 127.0.0.1:55432). Databases e12_single_tpl, e12_split_tpl (templates, rebuilt
// at start) and e12_cell (one per cell, dropped after it). Writes environment.json, runs.csv, wal_records.csv, statements.csv,
// relations.csv, timeseries.csv, io.csv, plans/ and results.md; README.md has the method and the decision rules.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Experiments.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace E12.SplitLayout;

internal sealed record Settings(string Profile, int Reps, int Window, int Warmup, int Drain, int PerCommit, string Output, bool Smoke,
    int SoakMinutes, bool HoldSnapshot, bool ApplyServerSettings, string PgContainer)
{
    public const int TypeId = 1201;
    public static readonly TimeSpan ProcessedRetention = TimeSpan.FromSeconds(60);
}

internal sealed record RunResult(string Run, int Rep, int Order, string Arm, string Layout, string Completion, string Payload, double Retry,
    int Cb, string Writer, Dictionary<string, double> M, string Errors, string? Error)
{
    public string Key => $"{Arm}|{Payload}|r{Retry * 100:0}|cb{Cb}|{Writer}";
}

internal static class Program
{
    private const long RunLock = 0xE12_5_1A1;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private static string SourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
    private static string BaseConnection => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    private static string Db(string database) => new NpgsqlConnectionStringBuilder(BaseConnection) { Database = database }.ConnectionString;
    private const string Cell = "e12_cell";
    private static string Template(OutboxStorageLayout layout) => layout == OutboxStorageLayout.Split ? "e12_split_tpl" : "e12_single_tpl";

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        var smoke = args.Contains("--smoke");
        var soak = int.Parse(Arg("--soak", "0"), CultureInfo.InvariantCulture);
        // full = design §7's timings (60 s warm-up, 180 s window, 50k drain); standard = 20 s, 60 s, 20k.
        var full = Arg("--profile", "standard") == "full";
        var s = new Settings(
            Profile: Arg("--profile", "standard"),
            Reps: int.Parse(Arg("--reps", smoke || soak > 0 ? "1" : "3"), CultureInfo.InvariantCulture),
            Window: soak > 0 ? soak * 60 : int.Parse(Arg("--window", smoke ? "10" : full ? "180" : "60"), CultureInfo.InvariantCulture),
            Warmup: int.Parse(Arg("--warmup", smoke ? "5" : full ? "60" : "20"), CultureInfo.InvariantCulture),
            Drain: int.Parse(Arg("--drain", smoke ? "5000" : full ? "50000" : "20000"), CultureInfo.InvariantCulture),
            PerCommit: int.Parse(Arg("--per-commit", "10"), CultureInfo.InvariantCulture),
            Output: Path.GetFullPath(Arg("--output", Path.Combine(SourceDir(), "results"))), Smoke: smoke,
            SoakMinutes: soak, HoldSnapshot: args.Contains("--hold-snapshot"), ApplyServerSettings: args.Contains("--apply-server-settings"),
            PgContainer: Arg("--pg-container", "outbox-comparisons-pg"));
        if (s.Profile is not ("standard" or "full")) throw new ArgumentException("--profile takes standard or full.");
        MessageTypeHelper.Add(Settings.TypeId, typeof(E12Message));

        var arms = Arg("--arms", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var payloads = Arg("--payloads", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var a in arms.Where(a => Arms.All.All(x => x.Name != a))) throw new ArgumentException($"Unknown arm {a}; arms: {string.Join(", ", Arms.All.Select(x => x.Name))}.");
        List<Cell> cells = smoke ? [new(Arms.L1U, "1k", 0, 1, "array"), new(Arms.SU, "1k", 0, 1, "array")]
            : soak > 0 ? (arms.Length > 0 ? arms : ["L1-U", "L1-D", "S-U", "L1-U-IC", "S-U-IC"])
                .Select(a => new Cell(Arms.All.Single(x => x.Name == a), "M", 0, 1, "array")).ToList()
            : Arms.Matrix(s.Profile);
        if (args.Contains("--grid"))
        {
            // Every arm at every payload, 0% retries, ConcurrentBatches 1, array writer: the cells the profile matrix leaves out
            // (the fillfactor arms at 4 KiB and above, S-UF below profile M). Payload-major, so one payload's arms run side by side.
            if (smoke || soak > 0 || arms.Length == 0 || payloads.Length == 0)
                throw new ArgumentException("--grid needs --arms and --payloads, and no --smoke or --soak.");
            foreach (var p in payloads.Where(p => !Arms.AllPayloads.Contains(p)))
                throw new ArgumentException($"Unknown payload {p}; payloads: {string.Join(", ", Arms.AllPayloads)}.");
            cells = [.. payloads.SelectMany(p => arms.Select(a => new Cell(Arms.All.Single(x => x.Name == a), p, 0, 1, "array")))];
        }
        else if (!smoke && soak == 0)
            cells = cells.Where(c => (arms.Length == 0 || arms.Contains(c.Arm.Name)) && (payloads.Length == 0 || payloads.Contains(c.Payload))).ToList();

        // Each run: create the cell, warm-up, window, settle, drain, diagnostics (measured: ~5 s besides the warm-up, window and drain).
        var perRun = TimeSpan.FromSeconds(s.Warmup + s.Window + 5 + s.Drain / 5000.0);
        Console.WriteLine($"E12 {(smoke ? "smoke" : soak > 0 ? $"soak {soak} min" : s.Profile)}: {cells.Count} cells x {s.Reps} reps = {cells.Count * s.Reps} runs, " +
            $"estimated {perRun * cells.Count * s.Reps:hh\\:mm} (h:mm). Output {s.Output}");
        if (args.Contains("--dry-run"))
        {
            foreach (var c in cells) Console.WriteLine("  " + c.Key);
            return 0;
        }
        var results = await Orchestrate(s, cells);
        return results.Count > 0 && results.All(r => r.Error is null && r.M.GetValueOrDefault("lost") == 0 && r.M.GetValueOrDefault("foreign") == 0) ? 0 : 1;
    }

    // ---------------------------------------------------------------- orchestrator

    private static async Task<List<RunResult>> Orchestrate(Settings s, List<Cell> cells)
    {
        Directory.CreateDirectory(s.Output);
        foreach (var stale in new[] { "results.md", "runs.csv", "wal_records.csv", "statements.csv", "relations.csv", "timeseries.csv", "io.csv", "monitor.csv", "environment.json" })
            File.Delete(Path.Combine(s.Output, stale));
        if (Directory.Exists(Path.Combine(s.Output, "plans"))) Directory.Delete(Path.Combine(s.Output, "plans"), recursive: true);
        Directory.CreateDirectory(Path.Combine(s.Output, "plans"));
        var started = Stopwatch.GetTimestamp();

        // One E12 per server: a second run would share the cell database name and pollute the WAL range.
        await using var held = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(BaseConnection) { Pooling = false, ApplicationName = "e12-lock" }.ConnectionString);
        await held.OpenAsync();
        await using (var lockCommand = new NpgsqlCommand($"SELECT pg_try_advisory_lock({RunLock})", held))
            if (!(bool)(await lockCommand.ExecuteScalarAsync())!)
                throw new InvalidOperationException("Another E12 run holds the run lock on this server; aborting.");

        await using var root = NpgsqlDataSource.Create(BaseConnection);
        if (s.ApplyServerSettings)
        {
            // Only for a dedicated container: these are server-wide. The README gives the docker run line that sets them instead.
            foreach (var sql in new[] { "ALTER SYSTEM SET checkpoint_timeout = '30s'", "ALTER SYSTEM SET max_wal_size = '4GB'", "ALTER SYSTEM SET track_io_timing = on",
                         "ALTER SYSTEM SET wal_compression = off", "SELECT pg_reload_conf()" })
                await Exec(root, sql);
        }
        await BuildTemplate(root, OutboxStorageLayout.SingleTable);
        await BuildTemplate(root, OutboxStorageLayout.Split);
        var environment = await CaptureEnvironment(s, root, cells);
        await File.WriteAllTextAsync(Path.Combine(s.Output, "environment.json"), JsonSerializer.Serialize(environment, Json));
        if (s.Smoke || cells.Any(c => c.Arm.ListPartitioned)) environment["l1lpDdl"] = await CheckListPartitionDdl(root);
        await File.WriteAllTextAsync(Path.Combine(s.Output, "environment.json"), JsonSerializer.Serialize(environment, Json));

        var results = new List<RunResult>();
        var total = cells.Count * s.Reps;
        for (var rep = 1; rep <= s.Reps; rep++)
        {
            // Interleaved ABBA: every repetition runs every cell, in forward then reverse order, so drift hits arms evenly.
            var order = rep % 2 == 1 ? cells : Enumerable.Reverse(cells).ToList();
            for (var i = 0; i < order.Count; i++)
            {
                var result = await RunCell(s, root, order[i], rep, i + 1);
                results.Add(result);
                var elapsed = Stopwatch.GetElapsedTime(started);
                var m = result.M;
                Console.WriteLine($"[{results.Count}/{total}] {result.Run}: WAL {N(m.GetValueOrDefault("wal_bytes_per_msg", double.NaN))} B/msg, " +
                    $"claim p99 {N(m.GetValueOrDefault("claim_p99_ms", double.NaN))} ms, drain {N(m.GetValueOrDefault("drain_msg_s", double.NaN))} msg/s, " +
                    $"lost {N(m.GetValueOrDefault("lost", double.NaN))}, dup {N(m.GetValueOrDefault("duplicates", double.NaN))}" +
                    $"{(result.Error is null ? "" : " ERROR " + result.Error.Split('\n')[0])} | {elapsed:hh\\:mm\\:ss}, ETA {elapsed / results.Count * (total - results.Count):hh\\:mm\\:ss}");
                await Results.Write(s, environment, results);
            }
        }
        foreach (var database in new[] { Cell, Template(OutboxStorageLayout.SingleTable), Template(OutboxStorageLayout.Split) })
            await Exec(root, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        Console.WriteLine($"Done in {Stopwatch.GetElapsedTime(started):hh\\:mm\\:ss}. Results: {s.Output}");
        return results;
    }

    /// <summary>A template per layout, made by the library's own migration set, with the extensions the probes use.</summary>
    private static async Task BuildTemplate(NpgsqlDataSource root, OutboxStorageLayout layout)
    {
        var name = Template(layout);
        await Exec(root, $"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        await Exec(root, $"CREATE DATABASE {name}");
        await using (var source = NpgsqlDataSource.Create(Db(name)))
        {
            if (layout == OutboxStorageLayout.Split)
            {
                await using var context = new OutboxSplitDbContext(new DbContextOptionsBuilder<OutboxSplitDbContext>().UseNpgsql(source).Options);
                await context.Database.MigrateAsync();
            }
            else
            {
                await using var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(source).Options);
                await context.Database.MigrateAsync();
            }
            foreach (var extension in new[] { "pg_walinspect", "pg_stat_statements", "pgstattuple", "pg_buffercache" })
                try { await Exec(source, $"CREATE EXTENSION IF NOT EXISTS {extension}"); }
                catch (PostgresException e) { Console.WriteLine($"{name}: extension {extension} unavailable ({e.SqlState})."); }
            await Exec(source, $"INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ({Settings.TypeId}, 'E12Message') ON CONFLICT DO NOTHING");
        }
        NpgsqlConnection.ClearAllPools();
    }

    /// <summary>REVISION 7: proves the L1-LP DDL on this server (a row inserted pending, moved to processed by the library's Complete shape).</summary>
    private static async Task<string> CheckListPartitionDdl(NpgsqlDataSource root)
    {
        await Exec(root, $"DROP DATABASE IF EXISTS {Cell} WITH (FORCE)");
        await Exec(root, $"CREATE DATABASE {Cell} TEMPLATE {Template(OutboxStorageLayout.SingleTable)}");
        try
        {
            await using var cell = NpgsqlDataSource.Create(Db(Cell));
            await Exec(cell, HarnessSql.ListPartition);
            await Exec(cell, $"INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, content) VALUES ('{Guid.CreateVersion7()}', {Settings.TypeId}, 4, 0, '\\x00')");
            var before = await Scalar(cell, "SELECT tableoid::regclass::text FROM outbox.outbox_messages");
            await Exec(cell, "UPDATE outbox.outbox_messages SET processed_on_utc = now() WHERE processed_on_utc IS NULL");
            var after = await Scalar(cell, "SELECT tableoid::regclass::text FROM outbox.outbox_messages");
            var version = await Scalar(cell, "SHOW server_version");
            var verdict = $"accepted by PostgreSQL {version}: row inserted into {before}, moved to {after} by an UPDATE of processed_on_utc";
            Console.WriteLine("L1-LP DDL " + verdict);
            return verdict;
        }
        catch (PostgresException e)
        {
            Console.WriteLine($"L1-LP DDL rejected: {e.SqlState} {e.MessageText}");
            return $"rejected: {e.SqlState} {e.MessageText}";
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Exec(root, $"DROP DATABASE IF EXISTS {Cell} WITH (FORCE)");
        }
    }

    private static async Task<Dictionary<string, object?>> CaptureEnvironment(Settings s, NpgsqlDataSource root, List<Cell> cells)
    {
        async Task<string> Try(params string[] command) { try { return await Run(command[0], command[1..]); } catch (Exception ex) { return "unavailable: " + ex.Message; } }
        var settings = new SortedDictionary<string, string>();
        await using (var command = root.CreateCommand("SELECT name, setting || coalesce(' ' || unit, '') FROM pg_settings ORDER BY name"))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) settings[reader.GetString(0)] = reader.GetString(1);
        // design §7 Environment: what a timed run needs; results.md lists every mismatch.
        var expected = new Dictionary<string, string>
        {
            ["shared_preload_libraries"] = "pg_stat_statements", ["pg_stat_statements.track"] = "all", ["track_io_timing"] = "on",
            ["checkpoint_timeout"] = "30 s", ["max_wal_size"] = "4096 MB", ["wal_compression"] = "off", ["wal_level"] = "replica", ["autovacuum"] = "on",
        };
        return new Dictionary<string, object?>
        {
            ["utc"] = DateTimeOffset.UtcNow, ["cpu"] = CpuModel(), ["logicalCores"] = Environment.ProcessorCount,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription, ["runtime"] = Environment.Version.ToString(),
            ["npgsql"] = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString(),
            ["postgresVersion"] = await Scalar(root, "SELECT version()"),
            ["postgresContainer"] = await Try("docker", "inspect", "--format", "{{.Name}} {{.Config.Image}} {{.Image}} NanoCpus={{.HostConfig.NanoCpus}} Memory={{.HostConfig.Memory}} Cmd={{.Config.Cmd}}", s.PgContainer),
            ["gitHead"] = await Try("git", "-C", SourceDir(), "rev-parse", "HEAD"),
            ["gitDirtyFiles"] = (await Try("git", "-C", SourceDir(), "status", "--porcelain")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length,
            ["settingMismatches"] = expected.Where(e => !string.Equals(settings.GetValueOrDefault(e.Key), e.Value, StringComparison.Ordinal))
                .Select(e => $"{e.Key} = {settings.GetValueOrDefault(e.Key) ?? "missing"} (plan: {e.Value})").ToArray(),
            ["profile"] = s.Smoke ? "smoke" : s.SoakMinutes > 0 ? $"soak {s.SoakMinutes} min" : s.Profile,
            ["settings"] = s,
            ["cells"] = cells.Select(c => c.Key).ToArray(),
            ["pgSettings"] = settings,
        };
    }

    // ---------------------------------------------------------------- one cell

    private static async Task<RunResult> RunCell(Settings s, NpgsqlDataSource root, Cell c, int rep, int order)
    {
        var arm = c.Arm;
        var run = $"rep{rep}-{c.Key.Replace('|', '-')}";
        var m = new Dictionary<string, double>();
        var rec = new Rec();
        var ledger = new Ledger();
        string? error = null;
        var timeseries = new StringBuilder();
        Console.WriteLine($"  {run}: starting");

        NpgsqlConnection.ClearAllPools();
        await Exec(root, $"DROP DATABASE IF EXISTS {Cell} WITH (FORCE)");
        await Exec(root, $"CREATE DATABASE {Cell} TEMPLATE {Template(arm.Layout)}");
        await Exec(root, $"ALTER DATABASE {Cell} SET track_io_timing = on"); // per database: leaves the shared server's setting alone
        await using var admin = Source("e12-observer", 6);
        foreach (var ddl in arm.Ddl) await Exec(admin, ddl);
        if (arm.ListPartitioned) await Exec(admin, HarnessSql.ListPartition);
        if (arm.Interval is { } interval) await Exec(admin, OutboxPartitioning.EnableSql(arm.Layout, interval, arm.Ahead));
        await using var producer = Source("e12-producer", 40);
        var dispatchBuilder = new NpgsqlDataSourceBuilder(Db(Cell));
        dispatchBuilder.ConnectionStringBuilder.ApplicationName = "e12-dispatch";
        await using var dispatch = dispatchBuilder.UseOutboxDispatchSettings(c.Cb, OutboxDispatchConnections.Pooled).Build();
        var (bodies, format) = Payloads.For(c.Payload);
        var publisher = new FakePublisher(ledger, c.Retry);
        var churn = arm.ChurnTable;
        var t0 = Stopwatch.GetTimestamp();
        var phase = "warmup";

        Producer? production = null;
        // 1 Hz: table sizes and tuples, vacuums, dispatch locks, partitions, foreign activity; every 10 s the buffer cache.
        using var stopSampler = new CancellationTokenSource();
        var vacuumSeconds = 0; var lockMax = 0.0; double lockFast = 0, lockAll = 0; var foreignMax = 0.0; var partitionsMax = 0.0;
        async Task Sampler()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var tick = 0;
            try
            {
                while (await timer.WaitForNextTickAsync(stopSampler.Token))
                {
                    var t = F(Stopwatch.GetElapsedTime(t0).TotalSeconds);
                    var p = phase;
                    var rows = new StringBuilder();
                    void Row(string metric, string relation, double value) => rows.AppendLine($"{run},{p},{t},{metric},{relation},{F(value)}");
                    try
                    {
                        await using (var command = admin.CreateCommand("""
                            SELECT 'live_tup', relname, n_live_tup::float8 FROM pg_stat_user_tables WHERE schemaname = 'outbox'
                            UNION ALL SELECT 'dead_tup', relname, n_dead_tup::float8 FROM pg_stat_user_tables WHERE schemaname = 'outbox'
                            UNION ALL SELECT 'total_bytes', c.relname, pg_total_relation_size(c.oid)::float8 FROM pg_class c
                                WHERE c.relnamespace = 'outbox'::regnamespace AND c.relkind = 'r'
                            UNION ALL SELECT 'vacuum:' || v.phase, c.relname, 1 FROM pg_stat_progress_vacuum v JOIN pg_class c ON c.oid = v.relid
                                WHERE v.datname = current_database()
                            UNION ALL SELECT 'dispatch_locks', '', count(*)::float8 FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
                                WHERE a.application_name = 'e12-dispatch'
                            UNION ALL SELECT 'dispatch_locks_fastpath', '', count(*)::float8 FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
                                WHERE a.application_name = 'e12-dispatch' AND l.fastpath
                            UNION ALL SELECT 'foreign_active', '', count(*)::float8 FROM pg_stat_activity
                                WHERE backend_type = 'client backend' AND state = 'active' AND datname IS DISTINCT FROM current_database()
                            UNION ALL SELECT 'partitions', '', count(*)::float8 FROM pg_inherits i JOIN pg_class x ON x.oid = i.inhparent
                                WHERE x.relnamespace = 'outbox'::regnamespace
                            """))
                        await using (var reader = await command.ExecuteReaderAsync(stopSampler.Token))
                        {
                            var vacuuming = false; double locks = 0, fast = 0;
                            while (await reader.ReadAsync(stopSampler.Token))
                            {
                                var (metric, relation, value) = (reader.GetString(0), reader.GetString(1), reader.GetDouble(2));
                                Row(metric, relation, value);
                                if (metric.StartsWith("vacuum:", StringComparison.Ordinal)) vacuuming = true;
                                else if (metric == "dispatch_locks") locks = value;
                                else if (metric == "dispatch_locks_fastpath") fast = value;
                                else if (metric == "foreign_active" && p == "window") foreignMax = Math.Max(foreignMax, value);
                                else if (metric == "partitions") partitionsMax = Math.Max(partitionsMax, value);
                            }
                            if (p == "window")
                            {
                                if (vacuuming) vacuumSeconds++;
                                lockMax = Math.Max(lockMax, locks); lockAll += locks; lockFast += fast;
                            }
                        }
                        Row("committed", "", production is null ? 0 : Interlocked.Read(ref production.Committed));
                        Row("received", "", ledger.Received.Count);
                        if (++tick % 10 == 0)
                            foreach (var (relation, buffers, dirty) in await PgDiagnostics.BufferCacheAsync(admin))
                            {
                                Row("buffers", relation, buffers);
                                Row("dirty_buffers", relation, dirty);
                            }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { Row("sampler_error", ex.GetType().Name, 1); }
                    lock (timeseries) timeseries.Append(rows);
                }
            }
            catch (OperationCanceledException) { }
        }

        ServiceProvider? dispatcher = null, drainer = null;
        var purges = new List<(long Start, long End)>();
        var purged = new OutboxPurged();
        using var stopPurge = new CancellationTokenSource();
        using var stopProducer = new CancellationTokenSource();
        Task? sampler = null, purgeLoop = null, produce = null;
        var statements = false;
        try
        {
            dispatcher = Build(c, producer, dispatch, publisher, rec, format);
            var units = dispatcher.GetRequiredService<IOutboxUnitOfWorkProvider>();
            var options = dispatcher.GetRequiredService<IOptions<OutboxOptions>>().Value; // validates the arm's options
            production = new Producer(units, ledger, rec, bodies, c.Rate, s.PerCommit, maxInFlight: 32);
            sampler = Sampler();
            await StartAsync(dispatcher, arm);
            produce = production.RunAsync(stopProducer.Token);

            // Retention as design §7 / 4.12: PurgeAsync every 30 s (10 s partitioned; 5 s in the smoke), 60 s processed retention.
            var retention = dispatcher.GetRequiredService<IOutboxRetention>();
            var every = TimeSpan.FromSeconds(s.Smoke ? 5 : arm.Partitioned ? 10 : 30);
            purgeLoop = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(every);
                try
                {
                    while (await timer.WaitForNextTickAsync(stopPurge.Token))
                    {
                        var start = Stopwatch.GetTimestamp();
                        var now = DateTime.UtcNow;
                        try
                        {
                            var r = await retention.PurgeAsync(now - options.ProcessedRetentionDuration, now - options.FailedRetentionDuration,
                                now - options.InboxRetentionDuration, 1000, stopPurge.Token);
                            purged = new OutboxPurged(purged.Processed + r.Processed, purged.Failed + r.Failed, purged.Inbox + r.Inbox,
                                purged.PartitionsCreated + r.PartitionsCreated, purged.PartitionsDropped + r.PartitionsDropped);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { Console.WriteLine($"  {run}: purge failed: {ex.Message.Split('\n')[0]}"); }
                        lock (purges) purges.Add((start, Stopwatch.GetTimestamp()));
                    }
                }
                catch (OperationCanceledException) { }
            });

            await Task.Delay(TimeSpan.FromSeconds(s.Warmup));

            // ---- measured window
            NpgsqlConnection? snapshot = null;
            if (s.HoldSnapshot)
            {
                // Soak profile H: a second session pins the xmin horizon for the whole window.
                snapshot = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Db(Cell)) { Pooling = false, ApplicationName = "e12-snapshot" }.ConnectionString);
                await snapshot.OpenAsync();
                await using var hold = new NpgsqlCommand("BEGIN ISOLATION LEVEL REPEATABLE READ; SELECT 1", snapshot);
                await hold.ExecuteNonQueryAsync();
            }
            statements = await PgDiagnostics.ResetStatementsAsync(admin, currentDatabaseOnly: true);
            var io0 = await PgDiagnostics.SnapshotIoAsync(admin);
            var lsn0 = await PgDiagnostics.WalLsnAsync(admin);
            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var gc0 = GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2);
            var activity = new PgDiagnostics.ActivitySampler(Db(Cell), "e12-dispatch");
            var w0 = Stopwatch.GetTimestamp();
            phase = "window";
            await Task.Delay(TimeSpan.FromSeconds(s.Window));
            var w1 = Stopwatch.GetTimestamp();
            phase = "settle";
            var lsn1 = await PgDiagnostics.WalLsnAsync(admin);
            var alloc1 = GC.GetTotalAllocatedBytes(precise: true);
            var gc1 = GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2);
            var io1 = await PgDiagnostics.SnapshotIoAsync(admin);
            var act = await activity.StopAsync();
            await activity.DisposeAsync();
            if (snapshot is not null) await snapshot.DisposeAsync();
            await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(s.Output, "statements.csv"), run);
            await PgDiagnostics.DumpIoDeltaAsync(io0, io1, Path.Combine(s.Output, "io.csv"), run);
            var wal = await PgDiagnostics.DumpWalStatsAsync(admin, lsn0, lsn1, Path.Combine(s.Output, "wal_records.csv"), run);
            m["wal_bytes_lsn"] = double.Parse((await Scalar(admin, $"SELECT ('{lsn1}'::pg_lsn - '{lsn0}'::pg_lsn)::float8"))!, CultureInfo.InvariantCulture);
            m["wal_bytes_stat"] = io1.GetValueOrDefault("wal:wal_bytes") - io0.GetValueOrDefault("wal:wal_bytes");
            m["wal_bytes"] = wal.Count > 0 ? wal.Sum(r => r.CombinedBytes) : m["wal_bytes_lsn"];
            // 1 when pg_get_wal_stats returned nothing (segments removed: wal_keep_size too small), so wal_bytes is the LSN delta.
            m["wal_records_missing"] = wal.Count > 0 ? 0 : 1;
            // Checkpoints inside the window: requested ones are forced by WAL volume (max_wal_size), not by checkpoint_timeout.
            m["checkpoints_timed"] = io1.GetValueOrDefault("checkpointer:num_timed") - io0.GetValueOrDefault("checkpointer:num_timed");
            m["checkpoints_requested"] = io1.GetValueOrDefault("checkpointer:num_requested") - io0.GetValueOrDefault("checkpointer:num_requested");
            m["wal_fpi_bytes"] = wal.Sum(r => r.FpiBytes);
            m["wal_records"] = wal.Sum(r => r.Count);
            foreach (var group in wal.GroupBy(r => WalGroup(r.Record))) m["wal_" + group.Key + "_bytes"] = group.Sum(r => r.CombinedBytes);

            var samples = rec.Snapshot();
            bool InWindow(Sample x) => x.At >= w0 && x.At + x.Ticks <= w1;
            var windowMessages = samples.Where(x => x.Kind == Rec.Commit && InWindow(x)).Sum(x => x.Count);
            var seconds = Stopwatch.GetElapsedTime(w0, w1).TotalSeconds;
            m["window_s"] = seconds;
            m["rate_target"] = c.Rate;
            m["produced_per_s"] = windowMessages / seconds;
            m["producer_behind_end"] = production.Behind;
            m["published_per_s"] = ledger.Received.Values.Count(v => v >= w0 && v <= w1) / seconds;
            m["wal_bytes_per_msg"] = windowMessages > 0 ? m["wal_bytes"] / windowMessages : double.NaN;
            m["wal_fpi_bytes_per_msg"] = windowMessages > 0 ? m["wal_fpi_bytes"] / windowMessages : double.NaN;
            m["alloc_bytes_per_msg"] = windowMessages > 0 ? (double)(alloc1 - alloc0) / windowMessages : double.NaN;
            m["gc_collections"] = gc1 - gc0;
            double[] Ms(Func<Sample, bool> f) => samples.Where(x => f(x) && InWindow(x)).Select(x => Millis(x.Ticks)).ToArray();
            var claims = Ms(x => x.Kind == Rec.Fresh && x.Count > 0);
            m["claim_n"] = claims.Length; m["claim_p50_ms"] = Pct(claims, .5); m["claim_p99_ms"] = Pct(claims, .99);
            var due = Ms(x => x.Kind == Rec.Due && x.Count > 0);
            m["due_claim_n"] = due.Length; m["due_claim_p99_ms"] = Pct(due, .99);
            var saves = Ms(x => x.Kind == Rec.Save);
            m["save_p50_ms"] = Pct(saves, .5); m["save_p99_ms"] = Pct(saves, .99);
            var commits = Ms(x => x.Kind == Rec.Commit);
            m["insert_p50_ms"] = Pct(commits, .5); m["insert_p99_ms"] = Pct(commits, .99);
            (long Start, long End)[] maintenance;
            lock (purges) maintenance = purges.Where(p => p.End >= w0 && p.Start <= w1).ToArray();
            var duringMaintenance = samples.Where(x => x.Kind == Rec.Commit && InWindow(x) && maintenance.Any(p => x.At <= p.End && x.At + x.Ticks >= p.Start))
                .Select(x => Millis(x.Ticks)).ToArray();
            m["insert_n_maint"] = duringMaintenance.Length; m["insert_p99_maint_ms"] = Pct(duringMaintenance, .99);
            var claimsMaint = samples.Where(x => x.Kind == Rec.Fresh && x.Count > 0 && InWindow(x) && maintenance.Any(p => x.At <= p.End && x.At + x.Ticks >= p.Start))
                .Select(x => Millis(x.Ticks)).ToArray();
            m["claim_p99_maint_ms"] = Pct(claimsMaint, .99);
            m["purge_runs"] = maintenance.Length; m["purge_p99_ms"] = Pct(maintenance.Select(p => Millis(p.End - p.Start)).ToArray(), .99);
            var e2e = ledger.Received.Select(r => ledger.Sent.TryGetValue(r.Key, out var at) && at >= w0 && at <= w1 ? Millis(r.Value - at) : double.NaN)
                .Where(v => !double.IsNaN(v)).ToArray();
            m["e2e_p50_ms"] = Pct(e2e, .5); m["e2e_p99_ms"] = Pct(e2e, .99);
            m["autovacuum_s"] = vacuumSeconds;
            m["dispatch_locks_max"] = lockMax;
            m["dispatch_fastpath_share"] = lockAll > 0 ? lockFast / lockAll : double.NaN;
            m["foreign_active_max"] = foreignMax;
            m["activity_samples"] = act.Samples;
            m["lockmanager_share"] = act.LockManagerShare;
            m["lock_relation_samples"] = act.LockRelation;
            m["idle_in_tx_share"] = act.IdleInTransactionShare;
            m["max_xmin_age"] = act.MaxXminAge;

            // ---- settle: stop producing, let the dispatcher catch up, stop it.
            await stopProducer.CancelAsync();
            await produce;
            m["settle_timed_out"] = await WaitUntil(async () => await Count(admin, churn) == 0, TimeSpan.FromSeconds(180)) ? 0 : 1;
            await stopPurge.CancelAsync();
            await purgeLoop;
            m["purged_processed"] = purged.Processed; m["purged_failed"] = purged.Failed;
            m["partitions_created"] = purged.PartitionsCreated; m["partitions_dropped"] = purged.PartitionsDropped;
            m["partitions_max"] = partitionsMax;
            if (arm.Partitioned)
            {
                // 4.12 rule 5: expired partitions still attached at the end (kept by a dead letter or a pending row) vs dropped.
                var parent = arm.Split ? "outbox.outbox_message_state" : "outbox.outbox_messages";
                m["partitions_expired_kept"] = double.Parse((await Scalar(admin,
                    $"SELECT count(*)::float8 FROM outbox.partition_tables('{parent}') t WHERE t.attached AND outbox.message_time(t.hi) <= now() - interval '60 seconds'"))!, CultureInfo.InvariantCulture);
            }
            await StopAsync(dispatcher);

            // ---- drain: a backlog written with the dispatcher stopped, then a fresh dispatcher started on it.
            phase = "drain";
            drainer = Build(c, producer, dispatch, publisher, rec, format);
            var drainUnits = drainer.GetRequiredService<IOutboxUnitOfWorkProvider>();
            var drainIds = new List<Guid>(s.Drain);
            for (var written = 0; written < s.Drain;)
            {
                var count = Math.Min(500, s.Drain - written);
                var events = new E12Message[count];
                for (var i = 0; i < count; i++) events[i] = new E12Message { OutboxMessageId = Guid.CreateVersion7(), Body = bodies[(written + i) % bodies.Length] };
                foreach (var e in events) { ledger.Sent[e.OutboxMessageId] = Stopwatch.GetTimestamp(); drainIds.Add(e.OutboxMessageId); }
                await using (var unit = await drainUnits.CreateUnitOfWorkAsync())
                {
                    foreach (var e in events) unit.AddOutboxMessage(e);
                    await unit.CommitAsync();
                }
                written += count;
            }
            if (rep == 1) await CapturePlans(s, admin, c, run);
            var receivedBefore = ledger.Received.Count;
            var d0 = Stopwatch.GetTimestamp();
            await StartAsync(drainer, arm);
            // With injected failures some drain messages end as dead letters, so the drain is over when nothing is pending.
            var drained = await WaitUntil(async () => ledger.Received.Count - receivedBefore >= s.Drain || (c.Retry > 0 && await Count(admin, churn) == 0),
                TimeSpan.FromSeconds(600));
            var drainReceived = drainIds.Select(id => ledger.Received.TryGetValue(id, out var at) ? at : 0).Where(at => at != 0).ToArray();
            m["drain_timed_out"] = drained ? 0 : 1;
            m["drain_msg_s"] = drained && drainReceived.Length > 0 ? drainReceived.Length / Stopwatch.GetElapsedTime(d0, drainReceived.Max()).TotalSeconds : double.NaN;
            await WaitUntil(async () => await Count(admin, churn) == 0, TimeSpan.FromSeconds(120));
            await StopAsync(drainer);
            phase = "end";

            // ---- accounting: every committed id is received or dead-lettered; anything else is lost.
            await Task.Delay(200);
            var dead = new HashSet<Guid>();
            await using (var command = admin.CreateCommand($"SELECT id FROM {churn} WHERE failed_permanently_on_utc IS NOT NULL"))
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) dead.Add(reader.GetGuid(0));
            m["sent"] = ledger.Sent.Count;
            m["received"] = ledger.Received.Count;
            m["dead_lettered"] = dead.Count;
            m["lost"] = ledger.Sent.Keys.Count(id => !ledger.Received.ContainsKey(id) && !dead.Contains(id));
            m["duplicates"] = ledger.Duplicates;
            m["duplicates_unexplained"] = Math.Max(0, ledger.Duplicates - rec.MessagesInFailedSaves);
            m["foreign"] = ledger.Foreign.Count;
            m["pending_end"] = await Count(admin, churn);
            m["commit_failures"] = production.Failures;
            m["messages_in_failed_saves"] = rec.MessagesInFailedSaves;
            m["moved_row_failures"] = rec.MovedRowFailures;
            m["moved_row_messages"] = rec.MovedRowMessages;
            m["err_22012"] = rec.DivisionByZero;
            m["store_exceptions"] = rec.Errors.Where(e => !e.Key.StartsWith("log:", StringComparison.Ordinal)).Sum(e => e.Value);
            m["log_warnings"] = rec.Errors.Where(e => e.Key.StartsWith("log:", StringComparison.Ordinal)).Sum(e => e.Value);

            // ---- end-of-run sizes (heap, TOAST, indexes of the message tables) and relation details.
            await using (var command = admin.CreateCommand("""
                SELECT coalesce(sum(pg_relation_size(c.oid)), 0)::float8, coalesce(sum(pg_relation_size(nullif(c.reltoastrelid, 0))), 0)::float8,
                       coalesce(sum(pg_indexes_size(c.oid)), 0)::float8
                FROM pg_class c WHERE c.relnamespace = 'outbox'::regnamespace AND c.relkind = 'r'
                  AND c.relname LIKE 'outbox_message%' AND c.relname <> 'outbox_message_types'
                """))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                await reader.ReadAsync();
                m["heap_bytes"] = reader.GetDouble(0); m["toast_bytes"] = reader.GetDouble(1); m["index_bytes"] = reader.GetDouble(2);
                m["size_end_bytes"] = m["heap_bytes"] + m["toast_bytes"] + m["index_bytes"];
            }
            await PgDiagnostics.DumpRelationDetailsAsync(admin, Path.Combine(s.Output, "relations.csv"), run);
        }
        catch (Exception ex)
        {
            error = ex.ToString();
            Console.WriteLine($"  {run}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
        finally
        {
            await stopProducer.CancelAsync();
            await stopPurge.CancelAsync();
            foreach (var task in new[] { produce, purgeLoop }) if (task is not null) try { await task; } catch (Exception) { }
            foreach (var provider in new[] { dispatcher, drainer })
                if (provider is not null)
                {
                    try { await StopAsync(provider); } catch (Exception) { }
                    await provider.DisposeAsync();
                }
            await stopSampler.CancelAsync();
            if (sampler is not null) await sampler;
        }
        await File.AppendAllTextAsync(Path.Combine(s.Output, "timeseries.csv"),
            (File.Exists(Path.Combine(s.Output, "timeseries.csv")) ? "" : "run,phase,t_s,metric,relation,value\n") + timeseries);
        NpgsqlConnection.ClearAllPools();
        try { await Exec(root, $"DROP DATABASE IF EXISTS {Cell} WITH (FORCE)"); } catch (Exception ex) { error ??= "drop: " + ex.Message; }
        var errors = string.Join("; ", rec.Errors.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}"));
        return new RunResult(run, rep, order, arm.Name, arm.Layout.ToString(), arm.Completion.ToString(), c.Payload, c.Retry, c.Cb, c.Writer, m, errors, error);
    }

    /// <summary>The real registrations for one cell; the store they build is wrapped in the timing decorator.</summary>
    private static ServiceProvider Build(Cell c, NpgsqlDataSource producer, NpgsqlDataSource dispatch, FakePublisher publisher, Rec rec, OutboxContentFormat format)
    {
        var arm = c.Arm;
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning).AddProvider(new LogCounter(rec)));
        services.AddSingleton<IOutboxSerializer>(new RawSerializer(format));
        services.AddSingleton<IOutboxPublisher>(publisher);
        var writer = c.Writer switch { "batch" => OutboxWriterMode.Batch, "copy" => OutboxWriterMode.Copy, _ => OutboxWriterMode.Array };
        services.AddNpgsqlOutboxServices(producer, writer, dispatchDataSource: dispatch);
        services.AddOutboxStorageLayout(arm.Layout);
        services.AddOutboxCompletion(arm.Completion);
        if (arm.Interval is { } interval) services.AddOutboxPartitioning(interval, arm.Ahead, runCleanupService: false);
        var built = services.Single(d => d.ServiceType == typeof(IOutboxStore));
        services.Replace(ServiceDescriptor.Singleton<IOutboxStore>(sp => new TimedStore((NpgsqlOutboxStore)built.ImplementationFactory!(sp), rec)));
        if (c.Writer == "ef")
        {
            if (arm.Split) AddEf<OutboxSplitDbContext>(services, producer);
            else AddEf<OutboxDbContext>(services, producer);
        }
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.BatchSize = 100;
            o.ConcurrentBatches = c.Cb;
            o.PollInterval = TimeSpan.FromSeconds(1);
            // design §7: RetryIntervals [1 s]; 4.12 -DL: [1 s] with MaxRetries 2, FailedRetention 300 s.
            o.RetryIntervals = arm.DeadLetters ? [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)] : [TimeSpan.FromSeconds(1)];
            o.ProcessedRetentionDuration = Settings.ProcessedRetention;
            o.FailedRetentionDuration = TimeSpan.FromSeconds(arm.DeadLetters ? 300 : 60);
            o.InboxRetentionDuration = TimeSpan.FromSeconds(300);
            o.MaxIdClockSkew = TimeSpan.FromSeconds(5);
            if (arm.Partitioned) o.MaxIdAge = TimeSpan.FromSeconds(30);
        });
        var provider = services.BuildServiceProvider();
        var store = ((TimedStore)provider.GetRequiredService<IOutboxStore>()).Inner;
        // L1-LP: the list-partitioned table would otherwise be taken for REVISION 4's range partitioning, and PurgeAsync would try
        // to create range partitions. Pin the store's cached mode to Plain so retention runs the library's row purge unchanged.
        if (arm.ListPartitioned)
            (typeof(NpgsqlOutboxStore).GetField("_mode", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new MissingFieldException("NpgsqlOutboxStore._mode is gone; update the L1-LP arm."))
                .SetValue(store, (int)OutboxPartitioning.Mode.Plain);
        return provider;
    }

    private static void AddEf<T>(IServiceCollection services, NpgsqlDataSource producer) where T : DbContext, IOutboxDbContext
    {
        services.AddPooledDbContextFactory<T>(o => o.UseNpgsql(producer));
        services.Replace(ServiceDescriptor.Singleton<IOutboxUnitOfWorkProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<OutboxOptions>>().Value;
            return new EFCoreOutboxUnitOfWorkProvider<T>(sp.GetRequiredService<IDbContextFactory<T>>(), sp.GetRequiredService<IOutboxSerializer>(),
                TimeProvider.System, sp.GetRequiredService<IOutboxNotifier>(), options.MaxIdClockSkew, options.MaxIdAge);
        }));
    }

    // The schema check skips itself here: the decorated store is not an NpgsqlOutboxStore, so OutboxSchemaCheck returns at once.
    private static async Task StartAsync(ServiceProvider provider, Arm arm)
    {
        foreach (var service in provider.GetServices<IHostedService>()) await service.StartAsync(CancellationToken.None);
    }

    private static async Task StopAsync(ServiceProvider provider)
    {
        foreach (var service in provider.GetServices<IHostedService>().Reverse()) await service.StopAsync(CancellationToken.None);
    }

    /// <summary>EXPLAIN (ANALYZE, BUFFERS, WAL, SETTINGS) of both claims on the drain backlog, in a rolled-back transaction.</summary>
    private static async Task CapturePlans(Settings s, NpgsqlDataSource admin, Cell c, string run)
    {
        var sql = OutboxLayoutSql.For(c.Arm.Layout);
        var text = new StringBuilder();
        foreach (var (lane, statement) in new[] { ("fresh", sql.FreshRead), ("due", sql.DueRead) })
        {
            await using var connection = await admin.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, WAL, SETTINGS) " + statement, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 100 });
            text.AppendLine($"-- {lane} claim, limit 100, {c.Key}");
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) text.AppendLine(reader.GetString(0));
            text.AppendLine();
            await transaction.RollbackAsync();
        }
        await File.WriteAllTextAsync(Path.Combine(s.Output, "plans", run + ".txt"), text.ToString());
    }

    /// <summary>pg_walinspect record types grouped as design §7 names them.</summary>
    private static string WalGroup(string record) => record switch
    {
        "Heap/INSERT" or "Heap/INSERT+INIT" => "heap_insert",
        "Heap/UPDATE" or "Heap/UPDATE+INIT" => "heap_update",
        "Heap/HOT_UPDATE" or "Heap/HOT_UPDATE+INIT" => "heap_hot_update",
        "Heap/DELETE" => "heap_delete",
        "Heap/LOCK" => "heap_lock",
        _ when record.StartsWith("Heap2/PRUNE", StringComparison.Ordinal) => "heap2_prune",
        "Heap2/VACUUM" => "heap2_vacuum",
        _ when record.StartsWith("Heap2/MULTI_INSERT", StringComparison.Ordinal) => "heap2_multi_insert",
        _ when record.StartsWith("Heap2/", StringComparison.Ordinal) => "heap2_other",
        _ when record.StartsWith("Heap/", StringComparison.Ordinal) => "heap_other",
        _ when record.StartsWith("Btree/", StringComparison.Ordinal) => "btree",
        _ when record.StartsWith("MultiXact/", StringComparison.Ordinal) => "multixact",
        _ when record.StartsWith("Transaction/", StringComparison.Ordinal) => "transaction",
        _ when record.StartsWith("XLOG/FPI", StringComparison.Ordinal) => "xlog_fpi",
        _ => "other",
    };

    // ---------------------------------------------------------------- helpers

    private static NpgsqlDataSource Source(string application, int pool)
    {
        var builder = new NpgsqlDataSourceBuilder(Db(Cell));
        builder.ConnectionStringBuilder.ApplicationName = application;
        builder.ConnectionStringBuilder.MaxPoolSize = pool;
        return builder.Build();
    }

    private static async Task<double> Count(NpgsqlDataSource source, string table) =>
        double.Parse((await Scalar(source, $"SELECT count(*)::float8 FROM {table} WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL"))!,
            CultureInfo.InvariantCulture);

    private static async Task<bool> WaitUntil(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < timeout)
        {
            if (await condition()) return true;
            await Task.Delay(20);
        }
        return false;
    }

    private static async Task Exec(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<string> Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"{file} {string.Join(' ', args)}: {(await stderr).Trim()}");
        return (await stdout).Trim();
    }

    private static string CpuModel()
    {
        if (OperatingSystem.IsWindows() && Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) is string name)
            return name.Trim();
        if (File.Exists("/proc/cpuinfo") && File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal)) is { } line)
            return line.Split(':', 2)[1].Trim();
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown";
    }

    internal static double Millis(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    internal static double Pct(double[] values, double p)
    {
        if (values.Length == 0) return double.NaN;
        Array.Sort(values);
        return values[Math.Clamp((int)Math.Ceiling(p * values.Length) - 1, 0, values.Length - 1)];
    }

    internal static string N(double v) => double.IsNaN(v) ? "-" : double.IsInfinity(v) ? "inf"
        : Math.Abs(v) >= 100 ? v.ToString("N0", CultureInfo.InvariantCulture) : v.ToString("0.###", CultureInfo.InvariantCulture);

    internal static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.###", CultureInfo.InvariantCulture);
}
