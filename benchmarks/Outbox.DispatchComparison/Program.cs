using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Outbox.Tuning;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
#if COMMAND_POOL
using global::NpgsqlCommandPool;
#endif

namespace Outbox.DispatchComparison;

internal static class ComparisonProgram
{
    private const int TypeId = 9102;
    private const int StorePoolBudget = 15;
    private const int AdminPoolBudget = 1;
    private const int RetentionBudget = 4;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var index && index >= 0 ? args[index + 1] : fallback;
        var mode = Arg("--mode", "core");
        if (mode is not ("core" or "paired-explicit" or "paired-auto" or "commandpool")) throw new ArgumentException("Unknown mode");
        var batchSize = int.Parse(Arg("--batch", "100"));
        var chars = int.Parse(Arg("--chars", "8192"));
        var concurrency = int.Parse(Arg("--concurrency", "1"));
        var iterations = int.Parse(Arg("--iterations", "30"));
        var warmups = int.Parse(Arg("--warmups", "20"));
        var sample = int.Parse(Arg("--sample", "0"));
        var empty = args.Contains("--empty");
        var randomPayload = args.Contains("--random");
        var checkOnly = args.Contains("--check-only");
        var output = Path.GetFullPath(Arg("--output", "artifacts/dispatch-comparison/result.json"));
        if (batchSize <= 0 || chars <= 0 || iterations <= 0 || warmups < 0 || concurrency is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(args));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var rawConnection = Environment.GetEnvironmentVariable("OUTBOX_DISPATCH_CONNECTION") ??
            "Host=127.0.0.1;Port=55432;Database=outbox_dispatch;Username=postgres;Password=outbox_compare";
        var connectionSettings = new NpgsqlConnectionStringBuilder(rawConnection);
        if (connectionSettings.Database?.StartsWith("outbox_dispatch", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Use a dedicated database named outbox_dispatch (or a name with that prefix); this harness truncates its outbox rows.");
        var appName = "dispatch-compare-" + Guid.NewGuid().ToString("N")[..12];
        await using var admin = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(rawConnection)
        { MaxPoolSize = AdminPoolBudget, MinPoolSize = 0, ApplicationName = appName + "-observer", MaxAutoPrepare = 0, Multiplexing = false }.ConnectionString);
        var database = await TuningDatabase.Prepare(admin, TypeId);
        var payload = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions()).Serialize(new Payload
        { Id = Guid.Parse("a1b2c3d4-e5f6-7890-abcd-ef1234567890"), Text = Text(chars, randomPayload), Number = 42 });
        var seedCount = empty ? 0 : checked(batchSize * concurrency);
        var skipped = (long)seedCount * payload.Length > 16 * 1024 * 1024;
        if (skipped)
        {
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            { mode, batchSize, chars, concurrency, empty, randomPayload, sample, skipped = true, reason = "Seeded payloads exceed 16 MiB per process cell", payloadBytes = payload.Length, seedCount }, Json));
            return;
        }
        var expected = Enumerable.Range(0, seedCount).Select(_ => Guid.NewGuid()).ToArray();
        var expectedSet = expected.ToHashSet();
        var seen = new HashSet<Guid>(seedCount);
        var ids = Enumerable.Range(0, concurrency).Select(_ => new Guid[batchSize]).ToArray();
        var tokens = Enumerable.Range(0, concurrency).Select(i => appName + "/" + i).ToArray();
        var counts = new int[concurrency];
        var jobs = new Task[concurrency];
        await Seed(admin, expected, payload);
        var builder = new NpgsqlConnectionStringBuilder(rawConnection)
        {
            MaxPoolSize = StorePoolBudget, MinPoolSize = 0, ApplicationName = appName, Multiplexing = false,
            MaxAutoPrepare = mode == "paired-auto" ? 16 : 0,
            AutoPrepareMinUsages = 1
        };
        await using var source = NpgsqlDataSource.Create(builder.ConnectionString);
        using var process = Process.GetCurrentProcess();
        var startupStart = Stopwatch.GetTimestamp();
        var store = CreateStore(source, mode);
        var constructionMs = Stopwatch.GetElapsedTime(startupStart).TotalMilliseconds;
        var checks = new List<string>();
        var observations = new List<Observation>(iterations);
        var before = MemorySnapshot();
        object? afterWarm = null, afterMeasure = null, afterStoreDispose = null, afterSourceDispose = null;
        object? warmConnections = null, measuredConnections = null, closedConnections = null;
        var wal = 0m;
        int? retainedSlots = null;
        var coldValidationMs = 0d;
        try
        {
            var cold = Stopwatch.GetTimestamp();
            await ValidateOwnedBytes();
            coldValidationMs = Stopwatch.GetElapsedTime(cold).TotalMilliseconds;
            checks.Add(empty ? "cold-empty-claim;empty-completion-short-circuit" : "cold-concurrent-claim-exact-id-type-retry-and-full-payload;complete-all-affected-rows");
            await Reset();
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                try { using var unexpected = await store.ClaimAsync(batchSize, "cancelled", Lease, cancellation.Token); throw new Exception("Pre-cancelled claim succeeded"); }
                catch (OperationCanceledException) { }
            }
            checks.Add("pre-cancelled-claim");
            if (!empty)
            {
                await ValidateFencing();
                checks.Add("wrong-token-completes-zero;right-token-completes-exact-count");
            }
            else checks.Add("fencing-not-applicable-no-seeded-rows");
            await Reset();
            for (var warm = 0; warm < warmups; warm++)
            {
                await Reset();
                await RunCycle();
                VerifyIdsAndCounts();
            }
            afterWarm = MemorySnapshot();
            warmConnections = await Connections(admin, appName);
            if (!checkOnly)
            {
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    await Reset();
                    var walBefore = await Lsn(admin);
                    process.Refresh();
                    var cpuBefore = process.TotalProcessorTime;
                    var allocatedBefore = GC.GetTotalAllocatedBytes(true);
                    var started = Stopwatch.GetTimestamp();
                    await RunCycle();
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
                    process.Refresh();
                    var cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
                    var walAfter = await Lsn(admin);
                    wal += walAfter - walBefore;
                    observations.Add(new(iteration, elapsed, allocated, cpu, walAfter - walBefore));
                    VerifyIdsAndCounts();
                    await VerifyDatabase();
                }
            }
            await Reset();
            await ValidateOwnedBytes();
            checks.Add(empty ? "post-measure-empty-claim" : "post-measure-exact-id-and-full-payload");
            await VerifyDatabase();
            checks.Add("all-seeded-rows-processed;no-locks-left");
            measuredConnections = await Connections(admin, appName);
            afterMeasure = MemorySnapshot();
            retainedSlots = RetainedSlots(store);
        }
        finally
        {
            await DisposeStore(store);
            afterStoreDispose = MemorySnapshot();
            await source.DisposeAsync();
            afterSourceDispose = MemorySnapshot();
            closedConnections = await Connections(admin, appName);
        }
        var times = observations.Select(x => x.Milliseconds).Order().ToArray();
        var totalMessages = observations.Count * seedCount;
        var totalCycles = observations.Count * concurrency;
        var elapsedTotal = observations.Sum(x => x.Milliseconds);
        var result = new
        {
            mode, batchSize, chars, payloadBytes = payload.Length, concurrency, empty, randomPayload, sample, checkOnly,
            iterations = observations.Count, warmups, checks, observations,
            messagesPerSecond = totalMessages == 0 ? (double?)null : totalMessages / (elapsedTotal / 1000),
            cyclesPerSecond = totalCycles == 0 ? (double?)null : totalCycles / (elapsedTotal / 1000),
            allocatedBytesPerMessage = totalMessages == 0 ? (double?)null : observations.Sum(x => x.AllocatedBytes) / (double)totalMessages,
            allocatedBytesPerCycle = totalCycles == 0 ? (double?)null : observations.Sum(x => x.AllocatedBytes) / (double)totalCycles,
            cpuMillisecondsPerMessage = totalMessages == 0 ? (double?)null : observations.Sum(x => x.CpuMilliseconds) / totalMessages,
            walBytesPerMessage = totalMessages == 0 ? (decimal?)null : wal / totalMessages,
            p50Milliseconds = Percentile(times, .50), p95Milliseconds = Percentile(times, .95), p99Milliseconds = Percentile(times, .99),
            constructionMs, coldValidationMs, before, afterWarm, afterMeasure, afterStoreDispose, afterSourceDispose,
            warmConnections, measuredConnections, closedConnections,
            storePoolBudget = StorePoolBudget, commonObserverPoolBudget = AdminPoolBudget, totalPoolBudget = StorePoolBudget + AdminPoolBudget,
            actualMaxAutoPrepare = builder.MaxAutoPrepare, actualAutoPrepareMinUsages = builder.AutoPrepareMinUsages,
            retainedPreparedSlotsAfterMeasurement = retainedSlots,
            runtime = RuntimeInformation.FrameworkDescription, processorCount = Environment.ProcessorCount,
            database, source = Sources(), assemblyHashes = AssemblyHashes(),
            limits = "Fresh-process single cell. Timing includes real claim, IDs copied to preallocated completion buffers, complete, batch disposal, and common async lane/Task.WhenAll harness; no broker/producer serialization/reset/seed/verification/observer SQL. Every measured cycle verifies identities, affected-row counts and database state afterward; full payload bytes are checked before and after measurements, outside counters. Parallelism is concurrency lanes with disjoint fenced claims; warmup uses the same burst concurrency. WAL uses LSN reads after reset and after measured work, but server background WAL remains possible. Percentiles cover a tiny finite sample, not reliable production tails. Connection snapshots are quiescent, not active peaks. pg_prepared_statements is session-local and not sampled because borrowing a connector would perturb warm state. CP idle logical slots differ from native idle physical pooled sessions; both counts matter. Paired stores share actual internal core SQL/cache/batch/read primitives; only claim/complete preparation changes, other operations delegate current core. AssemblyName=Outbox.Tuning reuses existing friend access in an isolated output directory; no production API/assembly changes. No automatic replay or broker callback."
        };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(result, Json));
        Console.WriteLine($"{mode} b{batchSize} chars{chars} c{concurrency} empty={empty}: {observations.Count} observations; {checks.Count} check groups passed");

        async Task Reset()
        {
            if (empty) return;
            await using var command = admin.CreateCommand("UPDATE outbox.outbox_messages SET processed_on_utc=NULL,locked_by=NULL,leased_until=NULL,retry_count=0,next_retry_at=NULL,failed_permanently_on_utc=NULL");
            await command.ExecuteNonQueryAsync();
        }
        async Task RunLane(int lane)
        {
            using var batch = await store.ClaimAsync(batchSize, tokens[lane], Lease);
            counts[lane] = batch.Count;
            for (var index = 0; index < batch.Count; index++) ids[lane][index] = batch[index].Id;
            var completed = await store.CompleteAsync(ids[lane].AsMemory(0, batch.Count), tokens[lane]);
            if (completed != batch.Count) throw new InvalidOperationException("Completion affected-row count mismatch");
        }
        async Task RunCycle()
        {
            if (concurrency == 1) await RunLane(0);
            else
            {
                for (var lane = 0; lane < concurrency; lane++) jobs[lane] = RunLane(lane);
                await Task.WhenAll(jobs);
            }
        }
        void VerifyIdsAndCounts()
        {
            seen.Clear();
            for (var lane = 0; lane < concurrency; lane++)
            {
                if (counts[lane] != (empty ? 0 : batchSize)) throw new Exception("Claim count mismatch");
                for (var index = 0; index < counts[lane]; index++)
                    if (!expectedSet.Contains(ids[lane][index]) || !seen.Add(ids[lane][index])) throw new Exception("Missing, unexpected or duplicate identity");
            }
            if (seen.Count != seedCount) throw new Exception("Not every seeded identity was completed");
        }
        async Task ValidateOwnedBytes()
        {
            await Reset();
            using (var batch = await store.ClaimAsync(Math.Max(1, seedCount), "verify", Lease))
            {
                if (batch.Count != seedCount) throw new Exception("Verification claim count");
                seen.Clear();
                var allIds = new Guid[batch.Count];
                for (var index = 0; index < batch.Count; index++)
                {
                    var item = batch[index];
                    if (!expectedSet.Contains(item.Id) || !seen.Add(item.Id) || item.TypeId != TypeId || item.RetryCount != 0 || !item.Content.Span.SequenceEqual(payload))
                        throw new Exception("Verification bytes/metadata mismatch");
                    allIds[index] = item.Id;
                }
                if (await store.CompleteAsync(allIds, "verify") != seedCount) throw new Exception("Verification completion count");
            }
            await Reset();
            await RunCycle();
            VerifyIdsAndCounts();
        }
        async Task ValidateFencing()
        {
            await Reset();
            using var batch = await store.ClaimAsync(Math.Max(1, seedCount), "owner", Lease);
            var allIds = batch.Select(item => item.Id).ToArray();
            if (await store.CompleteAsync(allIds, "other") != 0) throw new Exception("Stale owner completed rows");
            if (await store.CompleteAsync(allIds, "owner") != seedCount) throw new Exception("Correct owner failed completion");
        }
        async Task VerifyDatabase()
        {
            await using var command = admin.CreateCommand("SELECT count(*) FILTER(WHERE processed_on_utc IS NOT NULL),count(*) FILTER(WHERE locked_by IS NOT NULL OR leased_until IS NOT NULL) FROM outbox.outbox_messages");
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            if (reader.GetInt64(0) != seedCount || reader.GetInt64(1) != 0) throw new Exception("Persisted outcome/lock state mismatch");
        }
    }

    private static IOutboxStore CreateStore(NpgsqlDataSource source, string mode) => mode switch
    {
        "core" => new NpgsqlPooledOutboxStore(source),
        "paired-explicit" => new NativePrepareStore(source, true),
        "paired-auto" => new NativePrepareStore(source, false),
#if COMMAND_POOL
        "commandpool" => new CommandPoolOutboxStore(source, new CommandPoolOutboxStoreOptions
        { MaxRetainedPerCommand = 1, MinRetainedPerCommand = 0, RetentionBudget = new global::NpgsqlCommandPool.RetentionBudget(RetentionBudget), IdleTimeout = TimeSpan.FromMinutes(5) }),
#endif
        _ => throw new InvalidOperationException("CommandPool mode requires a build with CommandPoolFeed")
    };
    private static int? RetainedSlots(IOutboxStore store) => store switch
    {
#if COMMAND_POOL
        CommandPoolOutboxStore pool => pool.RetainedConnectionCount,
#endif
        _ => null
    };
    private static async ValueTask DisposeStore(IOutboxStore store)
    {
        if (store is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
        else if (store is IDisposable disposable) disposable.Dispose();
    }
    private static string Text(int chars, bool random)
    {
        if (!random) return new string('x', chars);
        var bytes = new byte[checked((chars * 3 + 3) / 4)];
        new Random(3749).NextBytes(bytes);
        return Convert.ToBase64String(bytes)[..chars];
    }
    private static async Task Seed(NpgsqlDataSource source, Guid[] ids, byte[] payload)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using (var clear = new NpgsqlCommand("TRUNCATE outbox.outbox_messages", connection)) await clear.ExecuteNonQueryAsync();
        if (ids.Length == 0) return;
        await using var importer = await connection.BeginBinaryImportAsync("COPY outbox.outbox_messages(id,occurred_on_utc,type_id,content) FROM STDIN (FORMAT BINARY)");
        foreach (var id in ids)
        {
            await importer.StartRowAsync();
            await importer.WriteAsync(id, NpgsqlDbType.Uuid);
            await importer.WriteAsync(DateTimeOffset.UtcNow, NpgsqlDbType.TimestampTz);
            await importer.WriteAsync(TypeId, NpgsqlDbType.Integer);
            await importer.WriteAsync(payload, NpgsqlDbType.Bytea);
        }
        await importer.CompleteAsync();
    }
    private static async Task<decimal> Lsn(NpgsqlDataSource source)
    {
        await using var command = source.CreateCommand("SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(),'0/0')::numeric");
        return (decimal)(await command.ExecuteScalarAsync())!;
    }
    private static async Task<object> Connections(NpgsqlDataSource source, string appName)
    {
        await using var command = source.CreateCommand("SELECT state,count(*) FROM pg_stat_activity WHERE application_name=$1 AND datname=current_database() GROUP BY state ORDER BY state");
        command.Parameters.AddWithValue(appName);
        var counts = new Dictionary<string, long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) counts[reader.IsDBNull(0) ? "null" : reader.GetString(0)] = reader.GetInt64(1);
        return counts;
    }
    private static object MemorySnapshot()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        using var process = Process.GetCurrentProcess();
        return new { liveManagedBytes = GC.GetTotalMemory(true), workingSetBytes = process.WorkingSet64, privateBytes = process.PrivateMemorySize64 };
    }
    private static double? Percentile(double[] sorted, double fraction) => sorted.Length == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * fraction) - 1, 0, sorted.Length - 1)];
    private static object Sources() => new
    {
        currentCoreExplicitlyPrepares = true,
        pairedDifference = "Claim/complete conditional PrepareAsync only; same actual core cache, SQL, owned batch and reader",
        preparationStats = "No pg_prepared_statements claim: it is session-local and no extra connector is borrowed for diagnostics"
    };
    private static Dictionary<string, string> AssemblyHashes()
    {
        var assemblies = new[] { typeof(ComparisonProgram).Assembly, typeof(NpgsqlOutboxStore).Assembly, typeof(NpgsqlConnection).Assembly };
        var result = assemblies.Distinct().ToDictionary(a => Path.GetFileName(a.Location), a => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(a.Location))));
#if COMMAND_POOL
        foreach (var assembly in new[] { typeof(CommandPoolOutboxStore).Assembly, typeof(PreparedCommandPool<>).Assembly })
            result[Path.GetFileName(assembly.Location)] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly.Location)));
#endif
        return result;
    }
    private sealed record Payload { public Guid Id { get; init; } public string Text { get; init; } = ""; public int Number { get; init; } }
    private sealed record Observation(int Index, double Milliseconds, long AllocatedBytes, double CpuMilliseconds, decimal WalBytes);
}
