// E1: index key for retry-waiting rows. Compares the library's pending index + ReadSql ("current") with an index on
// (coalesce(next_retry_at, '-infinity'), occurred_on_utc, id) and a matching ORDER BY/filter ("coalesce").
// The orchestrator runs every (arm, waiting level, repetition) in its own fresh child process, interleaved, against a
// freshly truncated and reseeded table, then writes results/summary.md plus raw CSV. See the header of summary.md.
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Storage;

namespace E1.RetryIndex;

internal sealed record Options(int[] Levels, int Backlog, int Seconds, int Workers, int Reps, double RetryRate, int Probes, bool FsyncTest);

internal sealed record Arm(string Name, string IndexSql, string ReadSql, string? AltName, string? AltReadSql);

internal sealed record Plan(double ExecMs, double Buffers, string Index, double RemovedByFilter, string Json);

/// <summary>One child process: one arm at one waiting level. NaN means "not applicable".</summary>
internal sealed class TrialResult
{
    public int Trial { get; set; }
    public string Arm { get; set; } = "";
    public int Waiting { get; set; }
    public int Rep { get; set; }
    public int Backlog { get; set; }
    public double SeedSeconds { get; set; }
    public double EmptyExecMs { get; set; }
    public double EmptyBuffers { get; set; }
    public double EmptyRemoved { get; set; }
    public string EmptyIndex { get; set; } = "";
    public double ClaimExecMs { get; set; }
    public double ClaimBuffers { get; set; }
    public double ClaimRemoved { get; set; }
    public string ClaimIndex { get; set; } = "";
    public double AltEmptyExecMs { get; set; } = double.NaN;
    public double AltEmptyBuffers { get; set; } = double.NaN;
    public double AltEmptyRemoved { get; set; } = double.NaN;
    public double AltClaimExecMs { get; set; } = double.NaN;
    public double AltClaimBuffers { get; set; } = double.NaN;
    public long Reads { get; set; }
    public long Completed { get; set; }
    public long Retried { get; set; }
    public double MsgPerSec { get; set; }
    public double ReadP50Ms { get; set; }
    public double ReadP99Ms { get; set; }
    public double ReadMaxMs { get; set; }
    public double SampledClaimBuffers { get; set; } = double.NaN;
    public double SampledClaimExecMs { get; set; } = double.NaN;
    public double WalBytesPerMsg { get; set; }
    public double DrainHotPct { get; set; } = double.NaN;
    public long ProbesServed { get; set; }
    public long ProbesUnserved { get; set; }
    public double ProbeLatencyP50Ms { get; set; } = double.NaN;
    public double ProbeLatencyMaxMs { get; set; } = double.NaN;
    public double RetryWalPass1 { get; set; }
    public double RetryHotPctPass1 { get; set; } = double.NaN;
    public double RetryWalPass2 { get; set; }
    public double RetryHotPctPass2 { get; set; } = double.NaN;
    public double TotalSeconds { get; set; }
}

internal static class Program
{
    private const int TypeId = 9201, ProbeTypeId = 9202, Batch = 100, MaxRetries = 10, PayloadBytes = 512, ExplainRepeats = 5;
    private const string DatabaseName = "outbox_e1_retry_index";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, WriteIndented = false
    };

    // The same server and credentials as benchmarks/Outbox.Tuning and Outbox.Comparisons; a separate database on it.
    private static string BaseConnection => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";

    // The library's own SQL, read from its internal constants so the baseline cannot drift from the shipped code.
    private static string LibraryConst(string type, string name) =>
        (string)typeof(NpgsqlOutboxStore).Assembly.GetType(type, throwOnError: true)!
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue()!;
    private static readonly string CurrentReadSql = LibraryConst("Princz.Outbox.Outbox.Storage.NpgsqlOutboxStore", "ReadSql");
    private static readonly string CompleteSql = LibraryConst("Princz.Outbox.Outbox.Storage.NpgsqlOutboxSaveCommand", "CompleteSql");
    private static readonly string RetrySql = LibraryConst("Princz.Outbox.Outbox.Storage.NpgsqlOutboxSaveCommand", "RetrySql");

    private const string Predicate = "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL";
    private const string Key = "coalesce(next_retry_at, '-infinity'::timestamptz)";
    private const string PendingIndexSql =
        $"""CREATE INDEX IF NOT EXISTS "IX_outbox_messages_pending" ON outbox.outbox_messages (occurred_on_utc, id) WHERE {Predicate}""";
    private const string CoalesceIndexSql =
        $"""CREATE INDEX IF NOT EXISTS "IX_e1_retry_key" ON outbox.outbox_messages (({Key}), occurred_on_utc, id) WHERE {Predicate}""";

    // A volatile clock_timestamp() cannot be an index condition, so the scan could not stop at the first not-yet-due key.
    // statement_timestamp() is stable and can. The clock_timestamp() form is EXPLAINed as well, to show the difference.
    private static string CoalesceReadSql(string now) => $"""
        SELECT id, type_id, retry_count, octet_length(content), content
        FROM outbox.outbox_messages
        WHERE {Predicate}
          AND {Key} <= {now}
        ORDER BY {Key}, occurred_on_utc, id LIMIT $1 FOR UPDATE SKIP LOCKED
        """;

    private static readonly Arm[] Arms =
    [
        new("current", PendingIndexSql, CurrentReadSql, null, null),
        new("coalesce", CoalesceIndexSql, CoalesceReadSql("statement_timestamp()"), "coalesce+clock_timestamp", CoalesceReadSql("clock_timestamp()")),
    ];

    private static string ProjectDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    public static async Task<int> Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = Inv; // decimal points in every report
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        var options = new Options(
            Arg("--levels", "0,1000,50000,200000").Split(',').Select(int.Parse).ToArray(),
            int.Parse(Arg("--backlog", "20000"), Inv), int.Parse(Arg("--seconds", "20"), Inv), int.Parse(Arg("--workers", "2"), Inv),
            int.Parse(Arg("--reps", "3"), Inv), double.Parse(Arg("--retry-rate", "0.01"), Inv), int.Parse(Arg("--probes", "200"), Inv),
            !args.Contains("--no-fsync-test"));
        if (options.Seconds < 6 || options.Workers < 1 || options.Reps < 1 || options.Backlog < Batch)
            throw new ArgumentOutOfRangeException(nameof(args), "Need --seconds >= 6, --workers >= 1, --reps >= 1, --backlog >= 100.");
        var results = Path.GetFullPath(Arg("--results", Path.Combine(ProjectDir(), "results")));
        Directory.CreateDirectory(Path.Combine(results, "plans"));
        var trial = Arg("--trial", "");
        return trial.Length > 0 ? await RunTrial(options, trial, results) : await Orchestrate(args, options, results);
    }

    // ---------------------------------------------------------------- orchestrator

    private static async Task<int> Orchestrate(string[] args, Options o, string results)
    {
        var started = Stopwatch.StartNew();
        var readsPath = Path.Combine(results, "reads.csv");
        await File.WriteAllTextAsync(readsPath, "trial,arm,waiting,rep,worker,t_s,read_ms,rows\n");
        File.Delete(Path.Combine(results, "trials.csv"));
        Dictionary<string, object?> environment;
        await using (var admin = await PrepareDatabase())
            environment = await CollectEnvironment(admin, o);
        await File.WriteAllTextAsync(Path.Combine(results, "environment.json"),
            JsonSerializer.Serialize(environment, new JsonSerializerOptions(Json) { WriteIndented = true }));

        // Interleaved: each repetition visits the levels in a shuffled order and, within a level, the arms in a shuffled order.
        var order = new Random(20261108);
        var plan = new List<(Arm Arm, int Level, int Rep)>();
        for (var rep = 0; rep < o.Reps; rep++)
            foreach (var level in o.Levels.OrderBy(_ => order.Next()))
                foreach (var arm in Arms.OrderBy(_ => order.Next()))
                    plan.Add((arm, level, rep));

        var all = new List<TrialResult>();
        try
        {
            for (var i = 0; i < plan.Count; i++)
            {
                var (arm, level, rep) = plan[i];
                var eta = i == 0 ? "?" : TimeSpan.FromSeconds(started.Elapsed.TotalSeconds / i * (plan.Count - i)).ToString(@"mm\:ss", Inv);
                Console.WriteLine($"[{i + 1}/{plan.Count}] arm={arm.Name} waiting={level} rep={rep} (ETA {eta})");
                var result = await RunChild(args, $"{arm.Name}:{level}:{rep}:{i}");
                all.Add(result);
                await AppendCsv(Path.Combine(results, "trials.csv"), result);
            }
        }
        finally
        {
            // Leave the database in the library's shape.
            await using var restore = NpgsqlDataSource.Create(Connection(2));
            await SetIndexes(restore, Arms[0]);
        }
        await File.WriteAllTextAsync(Path.Combine(results, "summary.md"),
            Summary(o, environment, all, await LoadReads(readsPath), started.Elapsed));
        Console.WriteLine($"Done in {started.Elapsed:mm\\:ss}. Wrote {results}");
        return 0;
    }

    private static async Task<TrialResult> RunChild(string[] args, string spec)
    {
        var host = Environment.ProcessPath!;
        var info = new ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--trial");
        info.ArgumentList.Add(spec);
        using var process = Process.Start(info)!;
        TrialResult? result = null;
        while (await process.StandardOutput.ReadLineAsync() is { } line)
            if (line.StartsWith("E1RESULT ", StringComparison.Ordinal)) result = JsonSerializer.Deserialize<TrialResult>(line[9..], Json);
            else Console.WriteLine("    " + line);
        await process.WaitForExitAsync();
        if (process.ExitCode != 0 || result is null)
            throw new InvalidOperationException($"Trial {spec} failed with exit code {process.ExitCode}.");
        return result;
    }

    private static string Connection(int maxPool, string? database = DatabaseName) =>
        new NpgsqlConnectionStringBuilder(BaseConnection)
        {
            Database = database, MaxPoolSize = maxPool, ApplicationName = "e1-retry-index", CommandTimeout = 300
        }.ConnectionString;

    private static async Task<NpgsqlDataSource> PrepareDatabase()
    {
        await using (var server = NpgsqlDataSource.Create(BaseConnection))
            if (await Scalar(server, "SELECT 1 FROM pg_database WHERE datname = $1", DatabaseName) is null)
                await Exec(server, $"CREATE DATABASE {DatabaseName}");
        var source = NpgsqlDataSource.Create(Connection(4));
        // The production migrations, as in benchmarks/Outbox.Tuning/TuningDatabase.cs.
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(source).Options))
            await context.Database.MigrateAsync();
        await Exec(source, """
            INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name)
            VALUES ($1, 'E1.RetryIndex.Event'), ($2, 'E1.RetryIndex.Probe') ON CONFLICT DO NOTHING
            """, TypeId, ProbeTypeId);
        return source;
    }

    private static async Task<Dictionary<string, object?>> CollectEnvironment(NpgsqlDataSource admin, Options o)
    {
        var settings = new Dictionary<string, string>();
        await using (var command = admin.CreateCommand("""
            SELECT name, setting || coalesce(' ' || unit, '') FROM pg_settings
            WHERE name IN ('synchronous_commit','fsync','full_page_writes','wal_level','wal_compression','shared_buffers',
              'effective_cache_size','work_mem','checkpoint_timeout','max_wal_size','random_page_cost','autovacuum',
              'jit','max_connections','huge_pages')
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
            ["dockerContainer"] = container,
            ["dockerContainerLimits"] = string.IsNullOrEmpty(container) ? null : (await Tool("docker", 15000, "inspect", "-f",
                "image={{.Config.Image}} nanoCpus={{.HostConfig.NanoCpus}} memory={{.HostConfig.Memory}} cpuset={{.HostConfig.CpusetCpus}}", container))?.Trim(),
            ["dockerEngine"] = (await Tool("docker", 15000, "info", "--format", "ncpu={{.NCPU}} memTotal={{.MemTotal}} os={{.OperatingSystem}} server={{.ServerVersion}}"))?.Trim(),
            ["pgTestFsync"] = fsyncTest,
            ["options"] = o,
            ["readSql"] = Arms.ToDictionary(a => a.Name, a => a.ReadSql),
            ["indexSql"] = Arms.ToDictionary(a => a.Name, a => a.IndexSql),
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

    // ---------------------------------------------------------------- one trial (child process)

    private static async Task<int> RunTrial(Options o, string spec, string results)
    {
        var total = Stopwatch.StartNew();
        var parts = spec.Split(':');
        var arm = Arms.Single(a => a.Name == parts[0]);
        var r = new TrialResult
        {
            Arm = arm.Name, Waiting = int.Parse(parts[1], Inv), Rep = int.Parse(parts[2], Inv), Trial = int.Parse(parts[3], Inv), Backlog = o.Backlog
        };
        var payload = new byte[PayloadBytes];
        new Random(r.Trial).NextBytes(payload);
        await using var admin = NpgsqlDataSource.Create(Connection(4));

        // 1. Fresh table, this arm's index, the waiting rows. They failed earlier, so they are older than the backlog and,
        //    under the current index, sit at its head.
        var seed = Stopwatch.StartNew();
        await Exec(admin, "TRUNCATE outbox.outbox_messages");
        await SetIndexes(admin, arm);
        await Exec(admin, """
            INSERT INTO outbox.outbox_messages(id, occurred_on_utc, type_id, content, retry_count, next_retry_at, error)
            SELECT gen_random_uuid(), now() - interval '2 hours' + g * interval '1 ms', $1, $2, 1, now() + interval '1 day', 'e1 seeded failure'
            FROM generate_series(1, $3) g
            """, TypeId, payload, r.Waiting);
        await Exec(admin, "VACUUM (ANALYZE) outbox.outbox_messages");

        // 2. Empty claim: nothing is due, only waiting rows exist.
        var empty = await Explain(admin, arm.ReadSql);
        (r.EmptyExecMs, r.EmptyBuffers, r.EmptyRemoved, r.EmptyIndex) = (empty.ExecMs, empty.Buffers, empty.RemovedByFilter, empty.Index);
        if (arm.AltReadSql is not null)
        {
            var alt = await Explain(admin, arm.AltReadSql);
            (r.AltEmptyExecMs, r.AltEmptyBuffers, r.AltEmptyRemoved) = (alt.ExecMs, alt.Buffers, alt.RemovedByFilter);
            if (r.Rep == 0) await SavePlan(results, arm.AltName!, r.Waiting, "empty", alt);
        }
        if (r.Rep == 0) await SavePlan(results, arm.Name, r.Waiting, "empty", empty);

        // 3. A ready backlog, spread over the last 10 minutes, then the claim with it present.
        await Exec(admin, """
            INSERT INTO outbox.outbox_messages(id, occurred_on_utc, type_id, content)
            SELECT gen_random_uuid(), now() - interval '10 minutes' + g * (interval '10 minutes' / $3), $1, $2
            FROM generate_series(1, $3) g
            """, TypeId, payload, o.Backlog);
        await Exec(admin, "VACUUM (ANALYZE) outbox.outbox_messages");
        r.SeedSeconds = seed.Elapsed.TotalSeconds;
        var claim = await Explain(admin, arm.ReadSql);
        (r.ClaimExecMs, r.ClaimBuffers, r.ClaimRemoved, r.ClaimIndex) = (claim.ExecMs, claim.Buffers, claim.RemovedByFilter, claim.Index);
        if (arm.AltReadSql is not null)
        {
            var alt = await Explain(admin, arm.AltReadSql);
            (r.AltClaimExecMs, r.AltClaimBuffers) = (alt.ExecMs, alt.Buffers);
            if (r.Rep == 0) await SavePlan(results, arm.AltName!, r.Waiting, "claim", alt);
        }
        if (r.Rep == 0) await SavePlan(results, arm.Name, r.Waiting, "claim", claim);

        // 4. Steady drain. Due-retry probes become due during the first half; their original occurred_on_utc lies inside the
        //    backlog's span. Every dispatched message is replaced by a new one, so the backlog never drains.
        await Exec(admin, """
            INSERT INTO outbox.outbox_messages(id, occurred_on_utc, type_id, content, retry_count, next_retry_at, error)
            SELECT gen_random_uuid(), now() - interval '10 minutes' + random() * interval '10 minutes', $1, $2, 1,
                   clock_timestamp() + make_interval(secs => 2 + random() * $4), 'e1 probe'
            FROM generate_series(1, $3) g
            """, ProbeTypeId, payload, o.Probes, o.Seconds / 2.0 - 2);
        await Checkpoint(admin);
        var (updatesBefore, hotBefore) = await TableUpdates(admin);
        var walBefore = await Lsn(admin);
        var clock = Stopwatch.StartNew();
        var stats = Enumerable.Range(0, o.Workers).Select(_ => new WorkerStats()).ToArray();
        await using (var workers = NpgsqlDataSource.Create(Connection(o.Workers)))
            await Task.WhenAll(stats.Select((s, w) => Worker(workers, arm, w, o, s, clock, payload)));
        var drainSeconds = clock.Elapsed.TotalSeconds;
        var walAfter = await Lsn(admin);
        await Task.Delay(1500); // worker backends flush their table statistics on exit
        var (updatesAfter, hotAfter) = await TableUpdates(admin);

        var reads = stats.SelectMany(s => s.Reads).Select(x => x.Ms).Order().ToArray();
        r.Reads = reads.Length;
        r.Completed = stats.Sum(s => s.Completed);
        r.Retried = stats.Sum(s => s.Retried);
        r.MsgPerSec = (r.Completed + r.Retried) / drainSeconds;
        r.ReadP50Ms = Quantile(reads, 0.5);
        r.ReadP99Ms = Quantile(reads, 0.99);
        r.ReadMaxMs = reads.Length == 0 ? double.NaN : reads[^1];
        r.SampledClaimBuffers = Median(stats[0].Samples.Select(x => x.Buffers).ToArray());
        r.SampledClaimExecMs = Median(stats[0].Samples.Select(x => x.Ms).ToArray());
        r.WalBytesPerMsg = (walAfter - walBefore) / Math.Max(1.0, r.Completed + r.Retried);
        if (updatesAfter > updatesBefore) r.DrainHotPct = 100.0 * (hotAfter - hotBefore) / (updatesAfter - updatesBefore);

        await using (var command = admin.CreateCommand("""
            SELECT count(*) FILTER (WHERE processed_on_utc IS NOT NULL),
                   count(*) FILTER (WHERE processed_on_utc IS NULL),
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY (extract(epoch FROM processed_on_utc - next_retry_at) * 1000)::float8)
                       FILTER (WHERE processed_on_utc IS NOT NULL),
                   max(extract(epoch FROM processed_on_utc - next_retry_at) * 1000)::float8
            FROM outbox.outbox_messages WHERE type_id = $1
            """))
        {
            command.Parameters.AddWithValue(ProbeTypeId);
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            r.ProbesServed = reader.GetInt64(0);
            r.ProbesUnserved = reader.GetInt64(1);
            r.ProbeLatencyP50Ms = reader.IsDBNull(2) ? double.NaN : reader.GetDouble(2);
            r.ProbeLatencyMaxMs = reader.IsDBNull(3) ? double.NaN : reader.GetDouble(3);
        }

        // 5. The retry UPDATE alone, isolated: WAL bytes per row and the HOT share. Pass 1 follows a checkpoint on densely
        //    seeded pages; pass 2 repeats on the same rows after a VACUUM freed room on their pages, which HOT needs.
        var ids = new List<Guid>();
        var counts = new List<int>();
        await using (var command = admin.CreateCommand($"""
            SELECT id, retry_count FROM outbox.outbox_messages
            WHERE type_id = $1 AND {Predicate} AND next_retry_at IS NULL LIMIT 2000
            """))
        {
            command.Parameters.AddWithValue(TypeId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { ids.Add(reader.GetGuid(0)); counts.Add(reader.GetInt32(1)); }
        }
        await Checkpoint(admin);
        (r.RetryWalPass1, r.RetryHotPctPass1) = await RetryPass(admin, ids, counts);
        await Exec(admin, "VACUUM outbox.outbox_messages");
        (r.RetryWalPass2, r.RetryHotPctPass2) = await RetryPass(admin, ids, counts.Select(c => c + 1).ToList());

        var csv = new StringBuilder();
        for (var w = 0; w < stats.Length; w++)
            foreach (var (t, ms, rows) in stats[w].Reads)
                csv.Append(Inv, $"{r.Trial},{r.Arm},{r.Waiting},{r.Rep},{w},{t:F3},{ms:F4},{rows}\n");
        await File.AppendAllTextAsync(Path.Combine(results, "reads.csv"), csv.ToString());

        r.TotalSeconds = total.Elapsed.TotalSeconds;
        Console.WriteLine("E1RESULT " + JsonSerializer.Serialize(r, Json));
        return 0;
    }

    private sealed class WorkerStats
    {
        public readonly List<(double T, double Ms, int Rows)> Reads = [];
        public readonly List<(double Buffers, double Ms)> Samples = [];
        public long Completed, Retried;
    }

    /// <summary>A dispatcher batch loop without the broker: claim, save outcomes with the library's SQL, commit, refill.</summary>
    private static async Task Worker(NpgsqlDataSource source, Arm arm, int worker, Options o, WorkerStats s, Stopwatch clock, byte[] payload)
    {
        var duration = TimeSpan.FromSeconds(o.Seconds);
        var random = new Random(1000 + worker);
        var buffer = new byte[PayloadBytes];
        await using var connection = await source.OpenConnectionAsync();
        await using var read = new NpgsqlCommand(arm.ReadSql, connection);
        read.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = Batch });
        await read.PrepareAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + arm.ReadSql, connection);
        explain.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = Batch });
        var completedIds = new NpgsqlParameter<Guid[]>("completed", NpgsqlDbType.Array | NpgsqlDbType.Uuid);
        await using var complete = new NpgsqlCommand(CompleteSql, connection) { Parameters = { completedIds } };
        await complete.PrepareAsync();
        var refillCount = new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer };
        await using var refill = new NpgsqlCommand("""
            INSERT INTO outbox.outbox_messages(id, occurred_on_utc, type_id, content)
            SELECT gen_random_uuid(), clock_timestamp(), $1, $2 FROM generate_series(1, $3)
            """, connection)
        {
            Parameters =
            {
                new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = TypeId },
                new NpgsqlParameter<byte[]> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = payload },
                refillCount,
            }
        };
        await refill.PrepareAsync();
        var completed = new List<Guid>(Batch);
        var retryIds = new List<Guid>();
        var retryCounts = new List<int>();

        for (long iteration = 1; clock.Elapsed < duration; iteration++)
        {
            if (worker == 0 && iteration % 20 == 0)
            {
                // A sampled claim's buffers in the steady state. It locks and rolls back, so it dispatches nothing.
                await using var sample = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                var plan = ParsePlan((string)(await explain.ExecuteScalarAsync())!);
                s.Samples.Add((plan.Buffers, plan.ExecMs));
                await sample.RollbackAsync();
                continue;
            }
            completed.Clear();
            retryIds.Clear();
            retryCounts.Clear();
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var start = Stopwatch.GetTimestamp();
            var rows = 0;
            await using (var reader = await read.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
                while (await reader.ReadAsync())
                {
                    var id = reader.GetGuid(0);
                    var type = reader.GetInt32(1);
                    var count = reader.GetInt32(2);
                    var size = reader.GetInt32(3);
                    reader.GetBytes(4, 0, buffer, 0, size);
                    rows++;
                    // Probes always complete, so their latency is never pushed out by a simulated failure.
                    if (type == TypeId && random.NextDouble() < o.RetryRate) { retryIds.Add(id); retryCounts.Add(count); }
                    else completed.Add(id);
                }
            s.Reads.Add((clock.Elapsed.TotalSeconds, Stopwatch.GetElapsedTime(start).TotalMilliseconds, rows));
            if (rows == 0)
            {
                await transaction.CommitAsync();
                await Task.Delay(50); // ponytail: fixed idle poll; the backlog is refilled, so this path is rare
                continue;
            }
            if (completed.Count > 0)
            {
                completedIds.TypedValue = completed.ToArray();
                await complete.ExecuteNonQueryAsync();
            }
            if (retryIds.Count > 0)
            {
                await using var retry = RetryCommand(connection, retryIds, retryCounts);
                await retry.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
            s.Completed += completed.Count;
            s.Retried += retryIds.Count;
            refillCount.TypedValue = rows;
            await refill.ExecuteNonQueryAsync();
        }
    }

    private static NpgsqlCommand RetryCommand(NpgsqlConnection connection, IReadOnlyList<Guid> ids, IReadOnlyList<int> counts) =>
        new(RetrySql, connection)
        {
            Parameters =
            {
                new NpgsqlParameter<int>("max_retries", NpgsqlDbType.Integer) { TypedValue = MaxRetries },
                new NpgsqlParameter<Guid[]>("retry_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { TypedValue = ids.ToArray() },
                new NpgsqlParameter<int[]>("retry_counts", NpgsqlDbType.Array | NpgsqlDbType.Integer) { TypedValue = counts.ToArray() },
                new NpgsqlParameter<string[]>("retry_errors", NpgsqlDbType.Array | NpgsqlDbType.Text)
                    { TypedValue = ids.Select(_ => "System.TimeoutException: e1 simulated broker failure while publishing").ToArray() },
                new NpgsqlParameter<TimeSpan[]>("retry_delays", NpgsqlDbType.Array | NpgsqlDbType.Interval)
                    { TypedValue = ids.Select(_ => TimeSpan.FromHours(1)).ToArray() },
            }
        };

    private static async Task<(double WalPerRow, double HotPct)> RetryPass(NpgsqlDataSource source, List<Guid> ids, List<int> counts)
    {
        if (ids.Count == 0) return (double.NaN, double.NaN);
        await using var connection = await source.OpenConnectionAsync();
        var before = await Lsn(connection);
        long updated = 0, hot = 0;
        for (var i = 0; i < ids.Count; i += Batch)
        {
            var n = Math.Min(Batch, ids.Count - i);
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var retry = RetryCommand(connection, ids.GetRange(i, n), counts.GetRange(i, n)))
                await retry.ExecuteNonQueryAsync();
            await using (var counters = new NpgsqlCommand("""
                SELECT pg_stat_get_xact_tuples_updated(c), pg_stat_get_xact_tuples_hot_updated(c)
                FROM (SELECT 'outbox.outbox_messages'::regclass::oid AS c) t
                """, connection))
            await using (var reader = await counters.ExecuteReaderAsync())
            {
                await reader.ReadAsync();
                updated += reader.GetInt64(0);
                hot += reader.GetInt64(1);
            }
            await transaction.CommitAsync();
        }
        var after = await Lsn(connection);
        return ((after - before) / (double)ids.Count, updated == 0 ? double.NaN : 100.0 * hot / updated);
    }

    private static async Task SetIndexes(NpgsqlDataSource source, Arm arm)
    {
        await Exec(source, """DROP INDEX IF EXISTS outbox."IX_outbox_messages_pending" """);
        await Exec(source, """DROP INDEX IF EXISTS outbox."IX_e1_retry_key" """);
        await Exec(source, arm.IndexSql);
    }

    /// <summary>Median (by value, each metric separately) of <see cref="ExplainRepeats"/> EXPLAIN ANALYZE runs, each rolled back.</summary>
    private static async Task<Plan> Explain(NpgsqlDataSource source, string sql)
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
        return new(Median(plans.Select(p => p.ExecMs).ToArray()), Median(plans.Select(p => p.Buffers).ToArray()),
            plans[^1].Index, Median(plans.Select(p => p.RemovedByFilter).ToArray()), plans[^1].Json);
    }

    private static Plan ParsePlan(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement[0];
        var top = root.GetProperty("Plan");
        var indexes = new SortedSet<string>(StringComparer.Ordinal);
        var removed = 0.0;
        Walk(top);
        return new(root.GetProperty("Execution Time").GetDouble(),
            top.GetProperty("Shared Hit Blocks").GetDouble() + top.GetProperty("Shared Read Blocks").GetDouble(),
            indexes.Count == 0 ? "seq scan" : string.Join('+', indexes), removed, json);

        void Walk(JsonElement node)
        {
            if (node.TryGetProperty("Index Name", out var index)) indexes.Add(index.GetString()!);
            if (node.TryGetProperty("Rows Removed by Filter", out var filtered)) removed += filtered.GetDouble();
            if (node.TryGetProperty("Plans", out var children))
                foreach (var child in children.EnumerateArray()) Walk(child);
        }
    }

    private static Task SavePlan(string results, string arm, int waiting, string phase, Plan plan) =>
        File.WriteAllTextAsync(Path.Combine(results, "plans", $"{arm}-w{waiting}-{phase}.json"), plan.Json);

    private static async Task Checkpoint(NpgsqlDataSource source)
    {
        try { await Exec(source, "CHECKPOINT"); }
        catch (PostgresException e) { Console.WriteLine($"CHECKPOINT not permitted ({e.SqlState}); WAL figures include full-page images at random points."); }
    }

    private static async Task<long> Lsn(NpgsqlDataSource source)
    {
        await using var connection = await source.OpenConnectionAsync();
        return await Lsn(connection);
    }

    private static async Task<long> Lsn(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(), '0/0')::bigint", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<(long Updated, long Hot)> TableUpdates(NpgsqlDataSource source)
    {
        await using var command = source.CreateCommand("""
            SELECT n_tup_upd, n_tup_hot_upd FROM pg_stat_user_tables WHERE schemaname = 'outbox' AND relname = 'outbox_messages'
            """);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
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

    private static async Task AppendCsv(string path, TrialResult result)
    {
        var properties = typeof(TrialResult).GetProperties();
        var text = new StringBuilder();
        if (!File.Exists(path)) text.AppendJoin(',', properties.Select(p => p.Name)).Append('\n');
        text.AppendJoin(',', properties.Select(p => Convert.ToString(p.GetValue(result), Inv)!.Replace(',', ';'))).Append('\n');
        await File.AppendAllTextAsync(path, text.ToString());
    }

    private static async Task<List<(string Arm, int Waiting, double Ms)>> LoadReads(string path)
    {
        var reads = new List<(string, int, double)>();
        foreach (var line in (await File.ReadAllLinesAsync(path)).Skip(1))
        {
            var f = line.Split(',');
            if (f.Length == 8) reads.Add((f[1], int.Parse(f[2], Inv), double.Parse(f[6], Inv)));
        }
        return reads;
    }

    private static string Mmm(IEnumerable<double> values, string format)
    {
        var v = values.Where(x => !double.IsNaN(x)).Order().ToArray();
        return v.Length == 0 ? "n/a" : $"{v[0].ToString(format, Inv)} / {Median(v).ToString(format, Inv)} / {v[^1].ToString(format, Inv)}";
    }

    private static string Summary(Options o, Dictionary<string, object?> env, List<TrialResult> all,
        List<(string Arm, int Waiting, double Ms)> reads, TimeSpan elapsed)
    {
        var md = new StringBuilder();
        void Line(string text = "") => md.Append(text).Append('\n');
        var groups = all.GroupBy(t => (t.Waiting, t.Arm)).OrderBy(g => g.Key.Waiting).ThenBy(g => g.Key.Arm).ToArray();
        var settings = (Dictionary<string, string>)env["pgSettings"]!;

        Line("# E1: index key for retry-waiting rows");
        Line();
        Line($"Generated {DateTimeOffset.UtcNow:u} by `dotnet run -c Release --project benchmarks/Experiments/e1-retry-index`, total wall time {elapsed:mm\\:ss}.");
        Line();
        Line("## Environment");
        Line();
        Line($"- CPU: {env["cpu"]}, {env["logicalCores"]} logical cores; host memory {(long)env["hostMemoryBytes"]! / (1 << 20)} MiB; OS: {env["os"]}; .NET {env["runtime"]}; Npgsql {env["npgsql"]}");
        Line($"- Commit: {env["gitHead"]} (working tree dirty: {env["gitDirty"]}); library {env["library"]}");
        Line($"- PostgreSQL: {env["postgres"]}");
        Line($"- Docker container: {env["dockerContainer"] ?? "not found"}; limits: {env["dockerContainerLimits"] ?? "n/a"} (nanoCpus/memory 0 = unlimited); engine: {env["dockerEngine"] ?? "n/a"}");
        Line($"- Settings: {string.Join(", ", settings.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"))}");
        Line("- pg_test_fsync: see `environment.json` (`pgTestFsync`).");
        Line();
        Line("## Method");
        Line();
        Line($"- Arms: `current` = library `IX_outbox_messages_pending (occurred_on_utc, id)` + the library's `ReadSql` (read by reflection). " +
             "`coalesce` = the pending index replaced by `IX_e1_retry_key ((coalesce(next_retry_at,'-infinity')), occurred_on_utc, id)` with the same partial predicate, " +
             "filter `coalesce(...) <= statement_timestamp()` and `ORDER BY coalesce(...), occurred_on_utc, id`. " +
             "`coalesce+clock_timestamp` (EXPLAIN only, same index and data as `coalesce`) keeps the library's volatile `clock_timestamp()`, which cannot be an index condition.");
        Line($"- Each trial is a fresh process on a truncated table: seed W waiting rows (occurred 2 h ago, next_retry_at +1 day), VACUUM ANALYZE, EXPLAIN (ANALYZE, BUFFERS) the empty claim; " +
             $"add a ready backlog of {o.Backlog:N0} rows, VACUUM ANALYZE, EXPLAIN the claim (LIMIT {Batch}); each EXPLAIN is the median of {ExplainRepeats} rolled-back runs.");
        Line($"- Steady drain for {o.Seconds} s with {o.Workers} workers (one connection each, prepared statements, batch {Batch}): claim, then the library's CompleteSql/RetrySql, COMMIT, then insert as many fresh rows, so the backlog never drains. " +
             $"{o.RetryRate:P1} of messages are retried with a 1 h delay (they join the waiting set). No broker: publishing costs nothing, which isolates the database. Read latency = client-side time of the claim statement including reading the rows.");
        Line($"- Starvation: {o.Probes} probe rows whose next_retry_at falls 2..{o.Seconds / 2} s into the drain and whose occurred_on_utc lies inside the backlog's span. Latency = processed_on_utc - next_retry_at; unserved = still pending at the end.");
        Line("- WAL B/msg = WAL insert LSN delta over the drain / dispatched messages; it includes the refill INSERTs, which are identical across arms. CHECKPOINT precedes the drain. Drain HOT % is from pg_stat_user_tables (completions are never HOT: processed_on_utc is in the partial predicate).");
        Line("- Retry write: the library's RetrySql on 2,000 ready rows in transactions of 100, alone on the server. Pass 1 right after CHECKPOINT on densely seeded pages; pass 2 on the same rows after VACUUM, which gives HOT room. HOT % from pg_stat_get_xact_tuples_hot_updated.");
        Line($"- Interleaving: per repetition, levels in shuffled order and arms shuffled within a level (seed 20261108). {o.Reps} processes per arm and level.");
        Line("- Deviation from the spec (docs/reviews/2026-11-08-research-corpus-vs-code.md section 3): 3 processes per arm instead of 5, and a 20 s drain, to fit the ~15 minute budget. Raise with `--reps 5 --seconds 40` for a confirmatory run.");
        Line();
        Line("Cells are min / median / max across processes.");
        Line();

        Line("## Claim plan (EXPLAIN ANALYZE, BUFFERS)");
        Line();
        Line("| Waiting | Arm | n | Empty claim ms | Empty claim buffers | Empty: rows removed by filter | Claim ms (backlog) | Claim buffers | Index |");
        Line("|---:|---|---:|---|---|---|---|---|---|");
        foreach (var g in groups)
        {
            Line($"| {g.Key.Waiting:N0} | {g.Key.Arm} | {g.Count()} | {Mmm(g.Select(t => t.EmptyExecMs), "F3")} | {Mmm(g.Select(t => t.EmptyBuffers), "F0")} | " +
                 $"{Mmm(g.Select(t => t.EmptyRemoved), "F0")} | {Mmm(g.Select(t => t.ClaimExecMs), "F3")} | {Mmm(g.Select(t => t.ClaimBuffers), "F0")} | {g.First().ClaimIndex} |");
            if (g.Any(t => !double.IsNaN(t.AltEmptyExecMs)))
                Line($"| {g.Key.Waiting:N0} | {g.Key.Arm}+clock_timestamp | {g.Count()} | {Mmm(g.Select(t => t.AltEmptyExecMs), "F3")} | {Mmm(g.Select(t => t.AltEmptyBuffers), "F0")} | " +
                     $"{Mmm(g.Select(t => t.AltEmptyRemoved), "F0")} | {Mmm(g.Select(t => t.AltClaimExecMs), "F3")} | {Mmm(g.Select(t => t.AltClaimBuffers), "F0")} | same |");
        }
        Line();

        Line("## Steady drain with waiting rows present");
        Line();
        Line("| Waiting | Arm | msg/s | Read p50 ms | Read p99 ms | Sampled claim buffers | WAL B/msg | Drain HOT % | Probes unserved | Probe latency p50 ms | Probe latency max ms |");
        Line("|---:|---|---|---|---|---|---|---|---|---|---|");
        foreach (var g in groups)
            Line($"| {g.Key.Waiting:N0} | {g.Key.Arm} | {Mmm(g.Select(t => t.MsgPerSec), "F0")} | {Mmm(g.Select(t => t.ReadP50Ms), "F3")} | {Mmm(g.Select(t => t.ReadP99Ms), "F3")} | " +
                 $"{Mmm(g.Select(t => t.SampledClaimBuffers), "F0")} | {Mmm(g.Select(t => t.WalBytesPerMsg), "F0")} | {Mmm(g.Select(t => t.DrainHotPct), "F1")} | " +
                 $"{Mmm(g.Select(t => (double)t.ProbesUnserved), "F0")} of {o.Probes} | {Mmm(g.Select(t => t.ProbeLatencyP50Ms), "F0")} | {Mmm(g.Select(t => t.ProbeLatencyMaxMs), "F0")} |");
        Line();

        Line("## Retry UPDATE alone");
        Line();
        Line("| Waiting | Arm | Pass 1 WAL B/row | Pass 1 HOT % | Pass 2 WAL B/row | Pass 2 HOT % |");
        Line("|---:|---|---|---|---|---|");
        foreach (var g in groups)
            Line($"| {g.Key.Waiting:N0} | {g.Key.Arm} | {Mmm(g.Select(t => t.RetryWalPass1), "F0")} | {Mmm(g.Select(t => t.RetryHotPctPass1), "F1")} | " +
                 $"{Mmm(g.Select(t => t.RetryWalPass2), "F0")} | {Mmm(g.Select(t => t.RetryHotPctPass2), "F1")} |");
        Line();

        Line("## Read latency distribution (all reads of all processes pooled)");
        Line();
        Line("Histogram buckets are ms upper bounds, powers of two from 0.125 to 64, then >64. Per-process p99 lists every process, sorted, to show spread and outliers.");
        Line();
        Line("| Waiting | Arm | Reads | p50 | p90 | p99 | p99.9 | max | Histogram (<=0.125 .. >64) | Per-process p99 |");
        Line("|---:|---|---:|---:|---:|---:|---:|---:|---|---|");
        foreach (var g in groups)
        {
            var v = reads.Where(x => x.Arm == g.Key.Arm && x.Waiting == g.Key.Waiting).Select(x => x.Ms).Order().ToArray();
            var buckets = new int[11];
            foreach (var ms in v) buckets[Math.Clamp((int)Math.Ceiling(Math.Log2(Math.Max(ms, 1e-9) / 0.125)), 0, 10)]++;
            Line($"| {g.Key.Waiting:N0} | {g.Key.Arm} | {v.Length:N0} | {Quantile(v, 0.5):F3} | {Quantile(v, 0.9):F3} | {Quantile(v, 0.99):F3} | {Quantile(v, 0.999):F3} | " +
                 $"{(v.Length == 0 ? double.NaN : v[^1]):F3} | {string.Join(' ', buckets)} | {string.Join(", ", g.Select(t => t.ReadP99Ms).Order().Select(x => x.ToString("F2", Inv)))} |");
        }
        Line();
        Line("Raw data: `trials.csv` (one row per process), `reads.csv` (every claim), `environment.json`, `plans/*.json` (EXPLAIN JSON of repetition 0).");
        return md.ToString();
    }
}
