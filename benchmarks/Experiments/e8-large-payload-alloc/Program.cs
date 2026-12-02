// E8: where do ~2x payload bytes per message go at 128 KiB? Dispatch alone, no receiver.
//
//   dotnet run -c Release --project benchmarks/Experiments/e8-large-payload-alloc [-- options]
//
// Options (defaults in brackets): --payload [131072] --batch [100] --rows [2000] --warmup [2] --waves [5] --trace-waves [2]
//   --rounds [5] --parallelism [4] --channels [4] --seed [8] --arms [all four] --output [<project>/results]
// Endpoints: OUTBOX_COMPARISON_CONNECTION and OUTBOX_COMPARISON_AMQP, the same disposable services as benchmarks/Outbox.Tuning.
// The harness TRUNCATEs outbox.outbox_messages.
//
// Every (round, arm) is a fresh child process; arms are shuffled within each round. A child seeds `rows` rows of `payload`
// bytes via SQL (no client allocation), warms up, then measures `waves` passes over them with GC.GetTotalAllocatedBytes(true)
// around the dispatch calls only (row resets happen outside the window). A second window with an in-process EventListener
// records GCAllocationTick (type, heap, object size) and System.Buffers.ArrayPoolEventSource (rent / allocate-with-reason /
// drop) to attribute the bytes; that window carries listener overhead and is reported apart from the clean one.
//
// Arms, which differ in one stage each, so differences attribute bytes:
//   read-proto-retained  same ReadSql + Npgsql GetStream path into one retained slab (harness prototype): Npgsql + transaction
//   read                 library NpgsqlPooledOutboxStore.ReadBatchAsync, then rollback: adds the OutboxMessageBatch slab policy
//   dispatch-noop        library OutboxDispatcher with a no-op publisher: adds dispatcher + outcome save
//   dispatch-rabbit      library OutboxDispatcher + RabbitMqOutboxPublisher to a queue with no consumer: adds the publisher
using CommunityToolkit.Diagnostics;
using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Numerics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Experiments.Shared;
using Npgsql;
using NpgsqlTypes;
using RabbitMQ.Client;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace E8LargePayloadAlloc;

internal sealed record Settings(int Payload, int Batch, int Rows, int Warmup, int Waves, int TraceWaves, int Rounds,
    int Parallelism, int Channels, int Seed, string[] Arms, string? Child, int Run, string Output)
{
    internal static readonly string[] AllArms = ["read-proto-retained", "read", "dispatch-noop", "dispatch-rabbit"];

    internal static Settings Parse(string[] args)
    {
        string A(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        int I(string name, int fallback) => int.Parse(A(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        var s = new Settings(I("--payload", 131072), I("--batch", 100), I("--rows", 2000), I("--warmup", 2), I("--waves", 5),
            I("--trace-waves", 2), I("--rounds", 5), I("--parallelism", 4), I("--channels", 4), I("--seed", 8),
            A("--arms", string.Join(',', AllArms)).Split(',', StringSplitOptions.RemoveEmptyEntries),
            Array.IndexOf(args, "--child") >= 0 ? A("--child", "") : null, I("--run", 0), A("--output", ""));
        if (s.Payload <= 0 || s.Batch <= 0 || s.Rows <= 0 || s.Rows % s.Batch != 0 || s.Waves <= 0 || s.TraceWaves < 0 || s.Rounds <= 0)
            ThrowHelper.ThrowArgumentException("Positive sizes required, and --rows must be a multiple of --batch.");
        if (s.Arms.Except(AllArms).FirstOrDefault() is { } bad) ThrowHelper.ThrowArgumentException($"Unknown arm {bad}.");
        return s;
    }
}

internal sealed record WaveRow(int Wave, int Messages, long Bytes, double Seconds, int Gen0, int Gen1, int Gen2);
internal sealed record TickRow(string Kind, string Type, string SizeBucket, long Bytes, long Ticks);
internal sealed record PoolRow(string Event, long BufferSize, string Reason, long Count);
internal sealed record ChildResult(string Arm, int Run, int Payload, int Batch, List<WaveRow> Waves,
    int TraceMessages, long TraceAllocatedBytes, List<TickRow> Ticks, List<PoolRow> Pool);
internal sealed record Process_(int Round, int Order, ChildResult Result)
{
    internal int Messages => Result.Waves.Sum(w => w.Messages);
    internal double BytesPerMessage => (double)Result.Waves.Sum(w => w.Bytes) / Messages;
    internal double MessagesPerSecond => Messages / Result.Waves.Sum(w => w.Seconds);
}

internal static class Program
{
    internal const int TypeId = 9108;
    private const string Marker = "E8RESULT ";
    internal static string Pg => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    internal static string Amqp => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> Main(string[] args)
    {
        var settings = Settings.Parse(args);
        if (settings.Child is { } arm)
        {
            var result = await Child.RunAsync(arm, settings);
            Console.WriteLine(Marker + JsonSerializer.Serialize(result));
            return 0;
        }
        return await OrchestrateAsync(args, settings);
    }

    private static async Task<int> OrchestrateAsync(string[] args, Settings s)
    {
        var project = ProjectDirectory();
        var output = Path.GetFullPath(s.Output.Length > 0 ? s.Output : Path.Combine(project, "results"));
        Directory.CreateDirectory(output);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Inv);

        await using (var admin = NpgsqlDataSource.Create(Pg))
        {
            // The library's own migrations, as in benchmarks/Outbox.Tuning/TuningDatabase.cs.
            await using var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(admin).Options);
            await context.Database.MigrateAsync();
            await using var command = admin.CreateCommand("INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ($1, 'E8.Payload') ON CONFLICT DO NOTHING");
            command.Parameters.AddWithValue(TypeId);
            await command.ExecuteNonQueryAsync();
        }
        var environment = await Probe.CollectAsync(project);
        await File.WriteAllTextAsync(Path.Combine(output, $"environment-{stamp}.json"), JsonSerializer.Serialize(environment, new JsonSerializerOptions { WriteIndented = true }));

        var random = new Random(s.Seed);
        var processes = new List<Process_>();
        var failures = new List<string>();
        var clock = Stopwatch.StartNew();
        for (var round = 1; round <= s.Rounds; round++)
        {
            var order = s.Arms.OrderBy(_ => random.Next()).ToArray();
            for (var i = 0; i < order.Length; i++)
            {
                Console.WriteLine($"[{clock.Elapsed:mm\\:ss}] round {round}/{s.Rounds} arm {order[i]}");
                try { processes.Add(new Process_(round, i, await RunChildAsync(args, order[i], round, output))); }
                catch (Exception ex) { failures.Add($"round {round} {order[i]}: {ex.Message}"); Console.Error.WriteLine(ex); }
            }
        }
        Report.Write(output, stamp, s, environment, processes, failures, clock.Elapsed);
        Console.WriteLine($"Wrote {Path.Combine(output, $"e8-{stamp}.md")} in {clock.Elapsed:mm\\:ss}.");
        return failures.Count == 0 ? 0 : 1;
    }

    private static async Task<ChildResult> RunChildAsync(string[] args, string arm, int run, string output)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(psi.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var a in new[] { "--child", arm, "--run", run.ToString(Inv), "--output", output }) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        ChildResult? result = null;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.StartsWith(Marker, StringComparison.Ordinal)) result = JsonSerializer.Deserialize<ChildResult>(line[Marker.Length..]);
                else Console.WriteLine($"  {line}");
            }
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            ThrowHelper.ThrowTimeoutException($"{arm} #{run} ran over 5 minutes.");
        }
        if (process.ExitCode != 0 || result is null) ThrowHelper.ThrowInvalidOperationException($"{arm} #{run} exited {process.ExitCode}: {await stderr}");
        return result;
    }

    private static string ProjectDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "e8-large-payload-alloc.csproj"))) return dir.FullName;
        return Directory.GetCurrentDirectory();
    }

    internal static async Task ExecAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task<string> ScalarAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return (await command.ExecuteScalarAsync())?.ToString() ?? "";
    }
}

internal static class Child
{
    internal static async Task<ChildResult> RunAsync(string arm, Settings s)
    {
        var admin = new NpgsqlDataSourceBuilder(Program.Pg);
        admin.ConnectionStringBuilder.ApplicationName = "e8-admin";
        await using var adminSource = admin.Build();
        await Program.ExecAsync(adminSource, "TRUNCATE outbox.outbox_messages");
        // Distinct repetitive text per row, like Outbox.Tuning's default payload; TOAST compresses it, the client sees full size.
        await using (var seed = adminSource.CreateCommand("""
            INSERT INTO outbox.outbox_messages(id, type_id, content, content_format, content_encoding)
            SELECT (lpad(to_hex(floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint), 12, '0') || substr(replace(gen_random_uuid()::text, '-', ''), 13))::uuid, $1, convert_to(rpad(md5(g::text), $2, 'order-product-customer-'), 'UTF8'), 4, 0
            FROM generate_series(1, $3) g
            """))
        {
            seed.Parameters.AddWithValue(Program.TypeId);
            seed.Parameters.AddWithValue(s.Payload);
            seed.Parameters.AddWithValue(s.Rows);
            await seed.ExecuteNonQueryAsync();
        }
        await Program.ExecAsync(adminSource, "VACUUM ANALYZE outbox.outbox_messages");

        var dispatchBuilder = new NpgsqlDataSourceBuilder(Program.Pg);
        dispatchBuilder.ConnectionStringBuilder.ApplicationName = "e8-dispatch";
        dispatchBuilder.UseOutboxDispatchSettings(concurrentBatches: 1, OutboxDispatchConnections.Pooled);
        await using var dispatchSource = dispatchBuilder.Build();
        // ResetAsync makes processed rows pending again, so this needs MarkProcessed, which is no longer the default.
        await using var store = new NpgsqlPooledOutboxStore(dispatchSource) { Completion = OutboxCompletion.MarkProcessed };

        IConnection? broker = null;
        IChannel? topology = null;
        string? queue = null;
        RabbitMqOutboxPublisher? rabbit = null;
        IOutboxPublisher publisher = new NoopPublisher();
        if (arm == "dispatch-rabbit")
        {
            broker = await new ConnectionFactory { Uri = new Uri(Program.Amqp) }.CreateConnectionAsync();
            topology = await broker.CreateChannelAsync();
            // No consumer: the broker keeps at most 200 messages and drops the oldest; confirms are unaffected.
            queue = (await topology.QueueDeclareAsync("e8-alloc-" + Guid.NewGuid().ToString("N"), durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic", ["x-max-length"] = 200, ["x-overflow"] = "drop-head" })).QueueName;
            rabbit = await RabbitMqOutboxPublisher.CreateAsync(broker, new RabbitMqOutboxPublisherOptions
            {
                RoutingKey = queue, ChannelCount = s.Channels, ContentType = "application/octet-stream"
            });
            publisher = rabbit;
        }
        var dispatcher = new OutboxDispatcher(store, publisher,
            Microsoft.Extensions.Options.Options.Create(new OutboxOptions { BatchSize = s.Batch, PublishParallelism = s.Parallelism }),
            NullLogger<OutboxDispatcher>.Instance);
        var proto = arm == "read-proto-retained" ? new RetainedSlabReader(dispatchSource, s.Batch, s.Payload) : null;
        var dispatches = arm.StartsWith("dispatch", StringComparison.Ordinal);
        var batches = s.Rows / s.Batch;

        async Task<int> WaveAsync()
        {
            var messages = 0;
            switch (arm)
            {
                case "read":
                    for (var i = 0; i < batches; i++)
                    {
                        await using var read = await store.ReadBatchAsync(s.Batch);
                        if (read.Messages.Count != s.Batch) ThrowHelper.ThrowInvalidOperationException($"Read {read.Messages.Count} rows.");
                        messages += read.Messages.Count;
                    }
                    break;
                case "read-proto-retained":
                    for (var i = 0; i < batches; i++) messages += await proto!.ReadAsync();
                    break;
                default:
                    while (messages < s.Rows)
                    {
                        var result = await dispatcher.DispatchAsync();
                        if (result.Acquired == 0 || result.Acknowledged != result.Acquired || result.PublisherUnavailable)
                            ThrowHelper.ThrowInvalidOperationException($"Dispatch broke the workload contract: {result}.");
                        messages += result.Acknowledged;
                    }
                    break;
            }
            return messages;
        }

        // Outside every window: makes the dispatched rows pending again. Reads roll back, so they need nothing.
        async Task ResetAsync()
        {
            if (!dispatches) return;
            await Program.ExecAsync(adminSource, "UPDATE outbox.outbox_messages SET processed_on_utc = NULL WHERE processed_on_utc IS NOT NULL");
            await Program.ExecAsync(adminSource, "VACUUM outbox.outbox_messages");
        }

        for (var i = 0; i < s.Warmup; i++) { await ResetAsync(); await WaveAsync(); }
        var statements = await PgDiagnostics.ResetStatementsAsync(adminSource);

        // Window A: clean. No listener, no induced GC (a gen2 GC would also trim ArrayPool.Shared).
        var waves = new List<WaveRow>();
        for (var w = 0; w < s.Waves; w++)
        {
            await ResetAsync();
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var started = Stopwatch.GetTimestamp();
            var messages = await WaveAsync();
            var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
            var bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
            waves.Add(new WaveRow(w, messages, bytes, seconds, GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2));
            Console.WriteLine($"{arm} #{s.Run} wave {w}: {(double)bytes / messages:N0} B/msg, {messages / seconds:N0} msg/s");
        }

        // Window B: attribution. Events are filtered by timestamp to the dispatch calls, since the listener delivers them late.
        var windows = new List<(DateTime From, DateTime To)>();
        long traceBytes = 0;
        var traceMessages = 0;
        if (s.TraceWaves > 0)
        {
            using var listener = new AllocationListener();
            await Task.Delay(500);
            for (var w = 0; w < s.TraceWaves; w++)
            {
                await ResetAsync();
                var from = DateTime.UtcNow;
                var before = GC.GetTotalAllocatedBytes(precise: true);
                traceMessages += await WaveAsync();
                traceBytes += GC.GetTotalAllocatedBytes(precise: true) - before;
                windows.Add((from, DateTime.UtcNow));
            }
            await Task.Delay(2000);
        }
        var events = AllocationListener.Events.Where(e => windows.Any(x => e.At >= x.From && e.At <= x.To)).ToArray();
        var ticks = events.Where(e => e.Tick).GroupBy(e => (e.Name, e.Detail, Bucket: Bucket(e.Size)))
            .Select(g => new TickRow(g.Key.Name, g.Key.Detail, g.Key.Bucket, g.Sum(e => e.Amount), g.LongCount())).ToList();
        var pool = events.Where(e => !e.Tick).GroupBy(e => (e.Name, e.Size, e.Detail))
            .Select(g => new PoolRow(g.Key.Name, g.Key.Size, g.Key.Detail, g.LongCount())).ToList();

        var label = $"round {s.Run} {arm}";
        await PgDiagnostics.DumpStatementsAsync(adminSource, statements, Path.Combine(s.Output, "statements.csv"), label);
        await PgDiagnostics.DumpRelationsAsync(adminSource, Path.Combine(s.Output, "relations.csv"), label, "outbox");

        if (rabbit is not null) await rabbit.DisposeAsync();
        if (topology is not null)
        {
            await topology.QueueDeleteAsync(queue!);
            await topology.DisposeAsync();
        }
        if (broker is not null) await broker.DisposeAsync();
        if (proto is not null) await proto.DisposeAsync();
        return new ChildResult(arm, s.Run, s.Payload, s.Batch, waves, traceMessages, traceBytes, ticks, pool);
    }

    /// <summary>Floor power of two of the object size, so a byte[131072] (131,096 B with header) lands in [128 KiB, 256 KiB).</summary>
    private static string Bucket(long size)
    {
        if (size <= 0) return "?";
        var floor = 1L << BitOperations.Log2((ulong)size);
        return floor >= 1 << 20 ? $"{floor >> 20} MiB" : floor >= 1 << 10 ? $"{floor >> 10} KiB" : $"{floor} B";
    }
}

internal sealed class NoopPublisher : IOutboxPublisher
{
    public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
}

/// <summary>
/// Prototype: the library's read (same SQL, SequentialAccess, GetStream into a slab, rollback) but with one slab sized for the
/// whole batch and kept for the process. What it allocates is Npgsql's and the transaction's share; the library read minus this
/// is the OutboxMessageBatch slab policy (regrowth by doubling, and giving slabs above RetainedPayloadBytes back to the pool).
/// Differences from the library: one reused unprepared command (the library prepares its pooled commands per connection).
/// </summary>
internal sealed class RetainedSlabReader(NpgsqlDataSource source, int batch, int payload) : IAsyncDisposable
{
    // Copied verbatim from NpgsqlOutboxStore.ReadSql (internal).
    private const string ReadSql = """
        SELECT id, type_id, retry_count, octet_length(content), content
        FROM outbox.outbox_messages
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
        ORDER BY id LIMIT $1 FOR UPDATE SKIP LOCKED
        """;
    private readonly byte[] _slab = GC.AllocateUninitializedArray<byte>(batch * payload);
    private readonly NpgsqlCommand _command = new(ReadSql) { Parameters = { new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = batch } } };

    internal async Task<int> ReadAsync()
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        _command.Connection = connection;
        _command.Transaction = transaction;
        var offset = 0;
        var count = 0;
        await using (var reader = await _command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
        {
            while (await reader.ReadAsync())
            {
                _ = reader.GetGuid(0);
                _ = reader.GetInt32(1);
                _ = reader.GetInt32(2);
                var size = reader.GetInt32(3);
                await using (var stream = reader.GetStream(4)) await stream.ReadExactlyAsync(_slab.AsMemory(offset, size));
                offset += size;
                count++;
            }
        }
        await transaction.RollbackAsync();
        if (count != batch) ThrowHelper.ThrowInvalidOperationException($"Read {count} rows.");
        return count;
    }

    public ValueTask DisposeAsync() => _command.DisposeAsync();
}

/// <summary>
/// GCAllocationTick (about one event per 100 KB allocated per heap kind; the event's amount is the bytes since the previous tick,
/// so summing it estimates bytes by type) and ArrayPoolEventSource (BufferRented / BufferAllocated with reason / BufferReturned /
/// BufferDropped / BufferTrimmed). ArrayPool sizes are element counts for every T; for byte[] that is bytes.
/// </summary>
internal sealed class AllocationListener : EventListener
{
    internal readonly record struct Event(DateTime At, bool Tick, string Name, string Detail, long Size, long Amount);
    // Static: OnEventSourceCreated runs from the base constructor, before instance fields exist.
    internal static readonly ConcurrentQueue<Event> Events = new();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1); // GC keyword
        else if (source.Name == "System.Buffers.ArrayPoolEventSource") EnableEvents(source, EventLevel.Verbose);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName is not { } name || e.Payload is null) return;
        if (name.StartsWith("GCAllocationTick", StringComparison.Ordinal))
        {
            var kind = Long(e, "AllocationKind") switch { 0 => "SOH", 1 => "LOH", 2 => "POH", var k => $"kind{k}" };
            var amount = Long(e, "AllocationAmount64") is var a and > 0 ? a : Long(e, "AllocationAmount");
            Events.Enqueue(new Event(e.TimeStamp.ToUniversalTime(), true, kind, Get(e, "TypeName")?.ToString() ?? "?", Long(e, "ObjectSize"), amount));
        }
        else if (e.EventSource.Name == "System.Buffers.ArrayPoolEventSource" && name != "BufferTrimPoll")
        {
            var reason = Get(e, "reason") is { } r ? (name, Convert.ToInt32(r, CultureInfo.InvariantCulture)) switch
            {
                ("BufferAllocated", 0) => "Pooled", ("BufferAllocated", 1) => "OverMaximumSize", ("BufferAllocated", 2) => "PoolExhausted",
                ("BufferDropped", 0) => "Full", ("BufferDropped", 1) => "OverMaximumSize", var (_, n) => n.ToString(CultureInfo.InvariantCulture)
            } : "";
            Events.Enqueue(new Event(e.TimeStamp.ToUniversalTime(), false, name, reason, Long(e, "bufferSize"), 1));
        }
    }

    private static object? Get(EventWrittenEventArgs e, string name) => e.PayloadNames?.IndexOf(name) is >= 0 and var i ? e.Payload![i] : null;
    private static long Long(EventWrittenEventArgs e, string name) => Get(e, name) is { } v ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : -1;
}

internal static class Probe
{
    internal static async Task<SortedDictionary<string, string>> CollectAsync(string project)
    {
        var repo = Path.GetFullPath(Path.Combine(project, "..", "..", ".."));
        var env = new SortedDictionary<string, string>
        {
            ["utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["cpu"] = CpuModel(),
            ["logicalCores"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
            ["os"] = RuntimeInformation.OSDescription,
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["gc"] = $"server={GCSettings.IsServerGC}, concurrent={AppContext.GetData("System.GC.Concurrent") ?? "default(true)"},latency={GCSettings.LatencyMode}",
            ["tieredPgo"] = Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ?? "default",
            ["npgsql"] = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString() ?? "?",
            ["rabbitmqClient"] = typeof(ConnectionFactory).Assembly.GetName().Version?.ToString() ?? "?",
            ["libraryDllSha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(OutboxDispatcher).Assembly.Location))),
            ["gitHead"] = Run("git", $"-C \"{repo}\" rev-parse HEAD"),
            ["gitDirtyFiles"] = Run("git", $"-C \"{repo}\" status --porcelain").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ToString(CultureInfo.InvariantCulture),
            ["docker"] = Run("docker", "info --format \"{{.NCPU}} CPUs, {{.MemTotal}} B memory, server {{.ServerVersion}}, {{.OperatingSystem}}\""),
            ["dockerContainers"] = Run("docker", "ps --format \"{{.Image}} {{.Names}} {{.Ports}}\"").Replace('\n', ';'),
            ["powerPlan"] = OperatingSystem.IsWindows() ? Run("powercfg", "/getactivescheme") : "n/a",
        };
        try
        {
            await using var pg = NpgsqlDataSource.Create(Program.Pg);
            env["postgres"] = await Program.ScalarAsync(pg, "SELECT version()");
            foreach (var setting in new[] { "synchronous_commit", "fsync", "full_page_writes", "shared_buffers", "wal_level", "max_wal_size" })
                env["pg." + setting] = await Program.ScalarAsync(pg, "SHOW " + setting);
        }
        catch (Exception ex) { env["postgres"] = "unavailable: " + ex.Message; }
        try
        {
            await using var broker = await new ConnectionFactory { Uri = new Uri(Program.Amqp) }.CreateConnectionAsync();
            env["rabbitmq"] = broker.ServerProperties?.TryGetValue("version", out var v) == true && v is byte[] b ? Encoding.UTF8.GetString(b) : "?";
        }
        catch (Exception ex) { env["rabbitmq"] = "unavailable: " + ex.Message; }
        return env;
    }

    private static string CpuModel()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim() ?? "?";
            if (File.Exists("/proc/cpuinfo"))
                return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim() ?? "?";
        }
        catch (Exception ex) { return "unavailable: " + ex.Message; }
        return RuntimeInformation.ProcessArchitecture.ToString();
    }

    private static string Run(string file, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(10_000)) { p.Kill(true); return "timeout"; }
            return output.Result.Trim();
        }
        catch (Exception ex) { return "unavailable: " + ex.Message; }
    }
}

internal static class Report
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static double Median(IEnumerable<double> values)
    {
        var v = values.Order().ToArray();
        return v.Length == 0 ? double.NaN : v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    private static string Csv(params object[] cells) => string.Join(',', cells.Select(c => c switch
    {
        string s when s.Contains(',') || s.Contains('"') => "\"" + s.Replace("\"", "\"\"") + "\"",
        IFormattable f => f.ToString(null, Inv),
        _ => c.ToString()
    }));

    internal static void Write(string output, string stamp, Settings s, SortedDictionary<string, string> environment,
        List<Process_> processes, List<string> failures, TimeSpan wall)
    {
        var arms = s.Arms.Where(a => processes.Any(p => p.Result.Arm == a)).ToArray();
        var byArm = arms.ToDictionary(a => a, a => processes.Where(p => p.Result.Arm == a).ToList());

        // Raw CSV.
        var raw = new StringBuilder("round,order,arm,wave,messages,allocatedBytes,bytesPerMessage,xPayload,seconds,messagesPerSecond,gen0,gen1,gen2\n");
        foreach (var p in processes)
        foreach (var w in p.Result.Waves)
            raw.AppendLine(Csv(p.Round, p.Order, p.Result.Arm, w.Wave, w.Messages, w.Bytes, (double)w.Bytes / w.Messages,
                (double)w.Bytes / w.Messages / s.Payload, w.Seconds, w.Messages / w.Seconds, w.Gen0, w.Gen1, w.Gen2));
        File.WriteAllText(Path.Combine(output, $"e8-{stamp}-waves.csv"), raw.ToString());
        var ticks = new StringBuilder("round,arm,heap,type,objectSizeBucket,sampledBytes,ticks,bytesPerMessage,traceAllocatedBytes,traceMessages\n");
        foreach (var p in processes)
        foreach (var t in p.Result.Ticks)
            ticks.AppendLine(Csv(p.Round, p.Result.Arm, t.Kind, t.Type, t.SizeBucket, t.Bytes, t.Ticks,
                (double)t.Bytes / Math.Max(1, p.Result.TraceMessages), p.Result.TraceAllocatedBytes, p.Result.TraceMessages));
        File.WriteAllText(Path.Combine(output, $"e8-{stamp}-ticks.csv"), ticks.ToString());
        var pool = new StringBuilder("round,arm,event,bufferSize,reason,count,perThousandMessages\n");
        foreach (var p in processes)
        foreach (var r in p.Result.Pool)
            pool.AppendLine(Csv(p.Round, p.Result.Arm, r.Event, r.BufferSize, r.Reason, r.Count, 1000.0 * r.Count / Math.Max(1, p.Result.TraceMessages)));
        File.WriteAllText(Path.Combine(output, $"e8-{stamp}-arraypool.csv"), pool.ToString());

        var md = new StringBuilder();
        md.AppendLine(Inv, $"# E8: 128 KiB dispatch allocations ({stamp} UTC)").AppendLine();
        md.AppendLine(Inv, $"Payload {s.Payload:N0} B, batch {s.Batch}, parallelism {s.Parallelism}, channels {s.Channels}, {s.Rows:N0} rows per wave, " +
            $"{s.Warmup} warm-up + {s.Waves} measured + {s.TraceWaves} traced waves per process, {s.Rounds} rounds, arms shuffled per round (seed {s.Seed}). " +
            $"Wall time {wall:mm\\:ss}. Dispatch alone: no consumer on the queue.").AppendLine();
        md.AppendLine("## Environment").AppendLine();
        foreach (var (k, v) in environment) md.AppendLine(Inv, $"- {k}: {v.Replace('\n', ' ')}");
        md.AppendLine();
        if (failures.Count > 0)
        {
            md.AppendLine("## Failed processes").AppendLine();
            foreach (var f in failures) md.AppendLine("- " + f.Replace('\n', ' '));
            md.AppendLine();
        }

        md.AppendLine("## Allocated bytes per message (clean window, one value per process)").AppendLine();
        md.AppendLine("| arm | n | min | median | max | median x payload | spread (max-min)/median | waves min..max | gen0/gen1/gen2 per 1k msg (median) | msg/s median |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        var medians = new Dictionary<string, double>();
        foreach (var arm in arms)
        {
            var list = byArm[arm];
            var values = list.Select(p => p.BytesPerMessage).Order().ToArray();
            var median = medians[arm] = Median(values);
            var waves = list.SelectMany(p => p.Result.Waves).Select(w => (double)w.Bytes / w.Messages).ToArray();
            string Gc(Func<WaveRow, int> f) => Median(list.Select(p => 1000.0 * p.Result.Waves.Sum(f) / p.Messages)).ToString("F2", Inv);
            md.AppendLine(Inv, $"| {arm} | {values.Length} | {values[0]:N0} | {median:N0} | {values[^1]:N0} | {median / s.Payload:F3} | " +
                $"{(values[^1] - values[0]) / median:P0} | {waves.Min():N0}..{waves.Max():N0} | {Gc(w => w.Gen0)}/{Gc(w => w.Gen1)}/{Gc(w => w.Gen2)} | " +
                $"{Median(list.Select(p => p.MessagesPerSecond)):N0} |");
        }
        md.AppendLine().AppendLine("Per-process values, sorted (shape):").AppendLine();
        foreach (var arm in arms)
            md.AppendLine(Inv, $"- {arm}: {string.Join(", ", byArm[arm].Select(p => p.BytesPerMessage).Order().Select(v => v.ToString("N0", Inv)))}");
        md.AppendLine();

        if (Settings.AllArms.All(medians.ContainsKey))
        {
            md.AppendLine("## Attribution by difference of medians").AppendLine();
            md.AppendLine("| component | arms | B/msg | x payload |").AppendLine("|---|---|---|---|");
            void Row(string name, string how, double v) => md.AppendLine(Inv, $"| {name} | {how} | {v:N0} | {v / s.Payload:F3} |");
            Row("Npgsql read + transaction", "read-proto-retained", medians["read-proto-retained"]);
            Row("OutboxMessageBatch slab policy", "read - read-proto-retained", medians["read"] - medians["read-proto-retained"]);
            Row("dispatcher + outcome save", "dispatch-noop - read", medians["dispatch-noop"] - medians["read"]);
            Row("RabbitMqOutboxPublisher + RabbitMQ.Client", "dispatch-rabbit - dispatch-noop", medians["dispatch-rabbit"] - medians["dispatch-noop"]);
            md.AppendLine().AppendLine("A component is worth acting on only if it is large next to the spread of the arms it is computed from.").AppendLine();
        }

        md.AppendLine("## AllocationTick attribution (traced window, median B/msg across processes)").AppendLine();
        md.AppendLine("Sampled estimate: each tick carries the bytes since the previous one, so small types are noisy and LOH objects (>= 85 KB) are near exact. " +
            "The traced window includes the listener's own allocations. Coverage = sampled / GC-counted bytes in the same window.").AppendLine();
        md.AppendLine("| heap | type | object size | " + string.Join(" | ", arms) + " |");
        md.AppendLine("|---|---|---|" + string.Concat(arms.Select(_ => "---|")));
        var tickKeys = processes.SelectMany(p => p.Result.Ticks.Select(t => (t.Kind, t.Type, t.SizeBucket))).Distinct().ToArray();
        double TickMedian(string arm, (string Kind, string Type, string SizeBucket) key) => Median(byArm[arm].Select(p =>
            (double)p.Result.Ticks.Where(t => (t.Kind, t.Type, t.SizeBucket) == key).Sum(t => t.Bytes) / Math.Max(1, p.Result.TraceMessages)));
        foreach (var key in tickKeys.OrderByDescending(k => arms.Max(a => TickMedian(a, k))).Take(15))
            md.AppendLine(Inv, $"| {key.Kind} | {key.Type} | {key.SizeBucket} | {string.Join(" | ", arms.Select(a => TickMedian(a, key).ToString("N0", Inv)))} |");
        md.AppendLine(Inv, $"| | traced GC total | | {string.Join(" | ", arms.Select(a => Median(byArm[a].Select(p => (double)p.Result.TraceAllocatedBytes / Math.Max(1, p.Result.TraceMessages))).ToString("N0", Inv)))} |");
        md.AppendLine(Inv, $"| | coverage | | {string.Join(" | ", arms.Select(a => Median(byArm[a].Select(p => (double)p.Result.Ticks.Sum(t => t.Bytes) / Math.Max(1, p.Result.TraceAllocatedBytes))).ToString("P0", Inv)))} |");
        md.AppendLine();

        md.AppendLine("## ArrayPool events for buffers >= 16 Ki elements (traced window, median per 1,000 messages)").AppendLine();
        md.AppendLine("BufferAllocated with PoolExhausted means a pooled size missed the pool and allocated; OverMaximumSize means never pooled. " +
            "BufferDropped/Full means a returned buffer was discarded. Sizes are element counts of any ArrayPool<T>.Shared.").AppendLine();
        md.AppendLine("| event | size | reason | " + string.Join(" | ", arms) + " |");
        md.AppendLine("|---|---|---|" + string.Concat(arms.Select(_ => "---|")));
        var poolKeys = processes.SelectMany(p => p.Result.Pool.Where(r => r.BufferSize >= 16384).Select(r => (r.Event, r.BufferSize, r.Reason))).Distinct();
        double PoolMedian(string arm, (string Event, long BufferSize, string Reason) key) => Median(byArm[arm].Select(p =>
            1000.0 * p.Result.Pool.Where(r => (r.Event, r.BufferSize, r.Reason) == key).Sum(r => r.Count) / Math.Max(1, p.Result.TraceMessages)));
        foreach (var key in poolKeys.OrderBy(k => k.Event, StringComparer.Ordinal).ThenBy(k => k.BufferSize))
            md.AppendLine(Inv, $"| {key.Event} | {key.BufferSize:N0} | {key.Reason} | {string.Join(" | ", arms.Select(a => PoolMedian(a, key).ToString("N1", Inv)))} |");
        md.AppendLine();

        md.AppendLine("## Method notes").AppendLine();
        md.AppendLine("- Rows are seeded by SQL each process (repetitive text, distinct per row), so no producer or receiver allocation enters any window; row resets and VACUUM run outside the windows.");
        md.AppendLine("- Clean window: GC.GetTotalAllocatedBytes(precise) around the dispatch calls only, all managed threads (includes the RabbitMQ and Npgsql background loops). No GC is induced, because a gen2 GC trims ArrayPool.Shared and would change what is measured.");
        md.AppendLine("- read-proto-retained uses one reused unprepared command; the library prepares pooled commands per connection. Its slab is allocated once before the windows.");
        md.AppendLine("- One host runs client, PostgreSQL and RabbitMQ; the queue keeps 200 messages (drop-head) because nothing consumes it.");
        md.AppendLine("- statements.csv and relations.csv in the output directory are appended per process, run label \"round <n> <arm>\" (pg_stat_statements reset after warm-up; relations at run end). Rows from earlier invocations stay in the same files.");
        md.AppendLine(Inv, $"- Raw data: e8-{stamp}-waves.csv, e8-{stamp}-ticks.csv, e8-{stamp}-arraypool.csv, environment-{stamp}.json.");
        File.WriteAllText(Path.Combine(output, $"e8-{stamp}.md"), md.ToString());
    }
}
