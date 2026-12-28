using CommunityToolkit.Diagnostics;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using SlimMessageBus.Host.Outbox.PostgreSql;
using SlimMessageBus.Host.Outbox.PostgreSql.Configuration;
using SlimMessageBus.Host.Outbox.PostgreSql.Repositories;
using SlimMessageBus.Host.Outbox.PostgreSql.Services;
using SlimMessageBus.Host.Outbox.PostgreSql.Transactions;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization.MessagePack;
using EricksonMessage = EricksonLopez.Outbox.OutboxMessage;

namespace Outbox.Comparisons;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly SystemTextJsonOutboxSerializer JsonCodec = new(Json);
    internal static readonly MessagePackOutboxSerializer MessagePackCodec = MessagePackOutboxSerializer.CreateRabbitMqDefault();
    internal static string ConnectionString => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ?? "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    /// <summary>For dispatch writes only. Everything that saves a message stays on a durable source.</summary>
    internal static NpgsqlDataSource CreateAsyncCommitSource()
    {
        var builder = new NpgsqlDataSourceBuilder(ConnectionString); builder.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
        return builder.Build();
    }
    /// <summary>
    /// The dispatch data source README.md documents ("Faster dispatch commits"): <c>UseOutboxDispatchSettings</c> for one lane, so
    /// No Reset On Close and a warm pool. Only a Princz dispatcher's store uses it; writes, resets and checks stay on the shared source.
    /// </summary>
    internal static async Task<NpgsqlDataSource> CreateDispatchSource(bool asyncCommit, int readBufferSize = 0)
    {
        var builder = new NpgsqlDataSourceBuilder(ConnectionString).UseOutboxDispatchSettings(1, OutboxDispatchConnections.Pooled);
        if (asyncCommit) builder.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
        if (readBufferSize > 0) builder.ConnectionStringBuilder.ReadBufferSize = readBufferSize;
        var source = builder.Build();
        Assert(await Scalar(source, "show fsync") == "on", "fsync must be on");
        Assert(await Scalar(source, "show synchronous_commit") == (asyncCommit ? "off" : "on"), $"the dispatch source must have synchronous_commit={(asyncCommit ? "off" : "on")}");
        return source;
    }
    internal static async Task AssertDurable(NpgsqlDataSource db)
    {
        Assert(await Scalar(db, "show fsync") == "on", "fsync must be on");
        Assert(await Scalar(db, "show synchronous_commit") == "on", "synchronous_commit must be on");
    }

    /// <summary>A dropped option would make the async rows silently measure durable commits, and a tuned server would make every row meaningless.</summary>
    internal static async Task AssertCommitModes(NpgsqlDataSource durable, NpgsqlDataSource asynchronous)
    {
        await AssertDurable(durable);
        Assert(await Scalar(asynchronous, "show synchronous_commit") == "off", "the async-commit source must have synchronous_commit=off");
    }
    public static async Task Main(string[] args)
    {
        string Arg(string key, string fallback) => Array.IndexOf(args, key) is var i && i >= 0 ? args[i + 1] : fallback;
        var samples = int.Parse(Arg("--samples", "5"));
        var iterations = int.Parse(Arg("--iterations", "40"));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samples); ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
        var output = Path.GetFullPath(Arg("--output", "benchmarks/Outbox.Comparisons/results"));
        if (args.Contains("--publishers", StringComparer.Ordinal) || args.Contains("--publisher-messagepack", StringComparer.Ordinal))
        {
            await PublisherComparison.Run(samples, iterations, output, args.Contains("--publisher-messagepack", StringComparer.Ordinal));
            return;
        }
        if (args.Contains("--broker", StringComparer.Ordinal)) { await BrokerComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--storage", StringComparer.Ordinal)) { await StorageComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--process", StringComparer.Ordinal)) { await ProcessComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--inbox", StringComparer.Ordinal)) { await InboxComparison.Run(samples, iterations, output); return; }
        if (args.Contains("--serialization", StringComparer.Ordinal) || args.Contains("--db-rabbitmq-lz4", StringComparer.Ordinal))
        {
            await SerializationComparison.Run(samples, iterations, output, args.Contains("--db-rabbitmq-lz4", StringComparer.Ordinal));
            return;
        }
        if (args.Contains("--crash", StringComparer.Ordinal)) { await CrashComparison.Run(Arg("--postgres-container", "") is { Length: > 0 } container ? container : ThrowHelper.ThrowArgumentException<string>("--crash requires --postgres-container"), int.Parse(Arg("--rounds", "5")), output); return; }
        var messagePack = args.Contains("--producer-messagepack", StringComparer.Ordinal);
        var payloads = ReadSizes("OUTBOX_COMPARISON_PRODUCER_PAYLOADS", messagePack ? [4096] : [512, 8192], 512, 16384);
        var batchSizes = ReadSizes("OUTBOX_COMPARISON_PRODUCER_BATCH_SIZES", [1, 100], 1, OutboxOptions.MaxBatchSize);
        Directory.CreateDirectory(output);
        await using var database = await ComparisonDatabase.Open(messagePack);
        var db = database.Source;
        await AssertDurable(db);
        Adapter[] adapters = [new PrinczAdapter(db), new PrinczAdapter(db, array: true), new PrinczAdapter(db, copy: true), new PrinczAdapter(db, commitWithInsert: true, name: "PrinczOneTrip"), new PrinczAdapter(db, array: true, commitWithInsert: true, name: "PrinczArrayOneTrip"), new EricksonAdapter(db), new SlimAdapter(db), new CapAdapter(db), new WolverineAdapter(db), new MassTransitAdapter(db),
            new WolverineNativeAdapter(db, WolverineNativeMode.Publish, "Wolverine-native-publish"), new WolverineNativeAdapter(db, WolverineNativeMode.PublishThenEnlist, "Wolverine-native-publish-batched"), new WolverineNativeAdapter(db, WolverineNativeMode.StoreBatch, "Wolverine-native-store-batch")];
#if COMMAND_POOL_CANDIDATE
        adapters=[..adapters,new CommandPoolAdapter(db)];
#endif
        if (messagePack)
        {
            adapters =
            [
                new PrinczAdapter(db), new PrinczAdapter(db, array: true), new PrinczAdapter(db, copy: true),
                new PrinczAdapter(db, name: "Princz-messagepack", serializer: MessagePackCodec),
                new PrinczAdapter(db, array: true, name: "PrinczArray-messagepack", serializer: MessagePackCodec),
                new PrinczAdapter(db, copy: true, name: "PrinczCopy-messagepack", serializer: MessagePackCodec),
            ];
        }
        adapters = FilterAdapters(adapters);
        if (args.Contains("--retained", StringComparer.Ordinal)) { Assert(adapters.Length == 1, "Retained-memory runs require exactly one selected library per process"); await RetainedMemoryComparison.Run(adapters[0], iterations, output); return; }
        var raw = new List<Sample>();
        var checks = new List<object>();
        // One row at a time, as the broker lane does: a started Wolverine host allocates in the background, and GC.GetTotalAllocatedBytes
        // would charge that to whichever row is measuring.
        foreach (var a in adapters)
        {
            Console.WriteLine($"Initializing {a.Name}"); await a.Initialize();
            try
            {
                foreach (var payloadBytes in payloads)
                    foreach (var batchSize in batchSizes)
                    {
                        var input = CreateMessages(batchSize, payloadBytes, messagePack ? MessagePackCodec : null);
                        var serializedPayloadBytes = messagePack && a is PrinczAdapter rowAdapter
                            ? rowAdapter.SerializedBytes(input[0]) : payloadBytes;
                        await a.Reset(); await a.Write(input, false); await a.Verify(input, 0);
                        await a.Write(input, true); await a.Verify(input, batchSize);
                        checks.Add(new { a.Name, payloadBytes, batchSize, rollback = a.HasCallerTransaction, rowCount = true, payload = true });
                        // Warmed by time, not by a count: 30 calls make a method eligible for tier 1, but the promotion itself
                        // comes later, in the background. The table is emptied every 50 writes so the warm-up does not grow it.
                        await a.Reset(); var warmWrites = 0;
                        await Program.WarmUpAsync($"{a.Name} {payloadBytes} B x {batchSize}", async () => { if (++warmWrites % 50 == 0) await a.Reset(); await a.Write(input, true); });
                        await a.Reset();
                        for (var sample = 0; sample < samples; sample++)
                        {
                            await a.Reset(); var times = new double[iterations];
                            var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
                            for (var i = 0; i < iterations; i++)
                            {
                                var t = Stopwatch.GetTimestamp(); await a.Write(input, true); times[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                            }
                            var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
                            var allocated = GC.GetTotalAllocatedBytes(true) - before;
                            await a.Verify(input, iterations * batchSize); Array.Sort(times);
                            var row = new Sample(a.Name, "producer-transaction", payloadBytes, serializedPayloadBytes, batchSize, sample, iterations, elapsed, iterations * batchSize / elapsed, elapsed * 1000 / iterations, times[(int)Math.Ceiling(iterations * .95) - 1], (double)allocated / iterations, times);
                            raw.Add(row); Console.WriteLine($"{a.Name,-16} payload={payloadBytes,4} batch={batchSize,3} sample={sample} {row.MessagesPerSecond,9:N0} msg/s {row.MeanMilliseconds,7:N3} ms/op {row.AllocatedBytesPerOperation,12:N0} B/op");
                            await Save(output, "samples.json", raw);
                        }
                    }
            }
            finally { await a.DisposeAsync(); }
        }
        await Save(output, "environment.json", new { completedAtUtc = DateTimeOffset.UtcNow, runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription, processorCount = Environment.ProcessorCount, serverGC = System.Runtime.GCSettings.IsServerGC, machine = Environment.MachineName, postgres = await Scalar(db, "select version()"), synchronousCommit = await Scalar(db, "show synchronous_commit"), fsync = await Scalar(db, "show fsync"), samples, iterations, payloads, batchSizes, payloadBasis = messagePack ? "MessagePack-encoded bytes; JSON controls use the same event shape and data" : "JSON-encoded bytes", allocationMethod = "GC.GetTotalAllocatedBytes(precise:true) around sequential async operation loops; includes runtime/driver allocations on all threads; no forced GC, no background dispatchers, one row's adapter alive at a time", correctness = checks, limitations = ProducerLimitations, packages = LoadedFrameworks() });
        await Save(output, "summary.json", raw.GroupBy(x => (x.Library, x.PayloadBytes, x.SerializedPayloadBytes, x.BatchSize)).Select(g => new { g.Key.Library, g.Key.PayloadBytes, g.Key.SerializedPayloadBytes, g.Key.BatchSize, MedianMessagesPerSecond = Median(g.Select(x => x.MessagesPerSecond)), MedianMeanMilliseconds = Median(g.Select(x => x.MeanMilliseconds)), MedianP95Milliseconds = Median(g.Select(x => x.P95Milliseconds)), MedianAllocatedBytesPerOperation = Median(g.Select(x => x.AllocatedBytesPerOperation)), MinMessagesPerSecond = g.Min(x => x.MessagesPerSecond), MaxMessagesPerSecond = g.Max(x => x.MessagesPerSecond) }));
    }
    /// <summary>The framework assemblies this process really loaded and their informational versions, read from the assemblies
    /// and not from the build property, so a run built against Wolverine 6 and one built against Wolverine 7 tell themselves apart.</summary>
    internal static SortedDictionary<string, string?> LoadedFrameworks()
    {
        // The three named assemblies are listed even when no row of theirs ran in this process.
        string[] prefixes = ["Wolverine", "JasperFx", "Weasel", "MassTransit", "DotNetCore.CAP", "SlimMessageBus", "EricksonLopez", "RabbitMQ.Client", "Npgsql"];
        return new(AppDomain.CurrentDomain.GetAssemblies().Prepend(typeof(DotNetCore.CAP.ICapPublisher).Assembly).Prepend(typeof(IBus).Assembly).Prepend(typeof(WolverineOptions).Assembly).Where(a => a.GetName().Name is { } n && prefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal)))
            .GroupBy(a => a.GetName().Name!).ToDictionary(g => g.Key, g => g.First().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false) is [System.Reflection.AssemblyInformationalVersionAttribute v, ..] ? v.InformationalVersion : g.First().GetName().Version?.ToString()), StringComparer.Ordinal);
    }
    private const string ProducerLimitations = "Each row is initialized, measured over every cell and disposed before the next starts, in a fixed order after a correctness check and 50 warm-up writes per cell, so no other row's host runs during its samples. PrinczArray is the library's default writer (OutboxWriterMode.Array); the row named Princz is the Batch writer, and PrinczCopy the binary COPY writer. The rows differ in what they do for a batch. Wolverine: envelopes built by the harness, no routing, one command of one insert statement per row through StoreOutgoingAsync(tx, rows). Wolverine-native-publish: the real MessageContext enlisted in the caller's transaction first, so routing, System.Text.Json and one insert round trip per message, committed with no flush so nothing is sent. Wolverine-native-publish-batched: publishes buffer in the context and enlisting then writes them in that same StoreOutgoingAsync(tx, rows), which a handler gets when it publishes before enrolling its transaction. Wolverine-native-store-batch: IMessageOutbox.StoreOutgoingAsync(rows, owner), one UNNEST round trip on its own connection and implicit transaction. It cannot share a caller's transaction, so it is not an outbox save alongside business data and the rollback check does not apply to it. Wolverine-native-* hosts hold a RabbitMQ connection and send nothing. MassTransit additionally builds its transport envelope and outbox state. *OneTrip: the same writer with OutboxOptions.CommitWithInsert, so COMMIT goes in the insert's round trip.";
    /// <summary>Writes beside the file and moves over it, so a process killed while writing leaves the previous whole file, not a cut one.</summary>
    internal static async Task Save(string directory, string name, object value)
    {
        var path = Path.Combine(directory, name);
        await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }
    internal static void Assert(bool value, string message) { if (!value) ThrowHelper.ThrowInvalidOperationException(message); }
    /// <summary>For checks inside a clock: written as <c>if (!ok) Fail($"...")</c>, the message is built only when the check fails.</summary>
    [DoesNotReturn] internal static void Fail(string message) => ThrowHelper.ThrowInvalidOperationException(message);
    internal static Adapter[] FilterAdapters(Adapter[] adapters)
    {
        var filter = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_LIBRARIES"); if (string.IsNullOrWhiteSpace(filter)) return adapters;
        var names = filter.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries); var result = adapters.Where(x => names.Contains(x.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
        Assert(result.Length == names.Length, "Unknown or duplicated library filter"); return result;
    }
    internal static async Task<string> Scalar(NpgsqlDataSource db, string sql) { await using var cmd = db.CreateCommand(sql); return (string)(await cmd.ExecuteScalarAsync())!; }
    /// <summary>Warm-ups of the whole run that reached their cap.</summary>
    internal static int WarmUpCapsReached;

    /// <summary>
    /// OUTBOX_COMPARISON_MIN_WARMUP_SECONDS: a longer minimum warm-up per cell, in whole seconds (2 to 600). Unset, a cell
    /// warms up as before: at least 2 s, then until throughput is stable. Set, it also waits until the JIT has compiled no
    /// method for a whole second, and its cap grows to the minimum plus 10 s (review B15: lane A's 2 s warm-up ended
    /// inside tiering, so its CPU described start-up).
    /// </summary>
    internal static readonly int? MinWarmUpSeconds = ReadMinWarmUpSeconds();

    private static int? ReadMinWarmUpSeconds()
    {
        var setting = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_MIN_WARMUP_SECONDS");
        if (string.IsNullOrWhiteSpace(setting)) return null;
        if (!int.TryParse(setting, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds is < 2 or > 600)
            throw new ArgumentException($"OUTBOX_COMPARISON_MIN_WARMUP_SECONDS={setting}: a whole number of seconds from 2 to 600");
        return seconds;
    }

    /// <summary>
    /// Runs <paramref name="operation"/> for at least 2 s (or OUTBOX_COMPARISON_MIN_WARMUP_SECONDS), then until the
    /// operations of the last second are within 2% of the second before, so tiered compilation has optimized the cell's
    /// code; with the minimum set, the JIT must also have compiled no method in the last second. At most 10 s (or the
    /// minimum plus 10 s). On a noisy machine the 2% rule may never hold, so each cap reached is printed and counted.
    /// </summary>
    internal static async Task WarmUpAsync(string cell, Func<Task> operation)
    {
        var minimum = MinWarmUpSeconds ?? 2;
        var cap = TimeSpan.FromSeconds(MinWarmUpSeconds is { } set ? set + 10 : 10);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long previous = 0, current = 0;
        var second = 1;
        var compiled = System.Runtime.JitInfo.GetCompiledMethodCount();
        while (true)
        {
            await operation();
            current++;
            if (clock.Elapsed.TotalSeconds < second) continue;
            var compiledNow = System.Runtime.JitInfo.GetCompiledMethodCount();
            var jitQuiet = MinWarmUpSeconds is null || compiledNow == compiled;
            compiled = compiledNow;
            if (second >= minimum && previous > 0 && Math.Abs(current - previous) <= previous * 0.02 && jitQuiet) return;
            if (clock.Elapsed >= cap)
            {
                Interlocked.Increment(ref WarmUpCapsReached);
                Console.WriteLine($"Warm-up of {cell} reached its {cap.TotalSeconds:0} s cap: {current} operations in the last second, {previous} in the one before"
                    + (MinWarmUpSeconds is null ? "." : $", JIT {(jitQuiet ? "quiet" : "still compiling")}."));
                return;
            }
            (previous, current) = (current, 0);
            second++;
        }
    }

    internal static double Median(IEnumerable<double> values) { var a = values.Order().ToArray(); return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2; }
    internal static int[] ReadSizes(string variable, int[] defaults, int minimum, int maximum)
    {
        var setting = Environment.GetEnvironmentVariable(variable);
        if (setting is null) return defaults;
        var cells = setting.Split(',', StringSplitOptions.TrimEntries);
        var sizes = new int[cells.Length];
        for (var i = 0; i < cells.Length; i++)
        {
            if (!int.TryParse(cells[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out sizes[i]) || sizes[i] < minimum || sizes[i] > maximum)
                throw new ArgumentException($"{variable} must be a comma-separated list of integers from {minimum} to {maximum}.");
        }
        if (sizes.Distinct().Count() != sizes.Length)
            throw new ArgumentException($"{variable} contains duplicate sizes.");
        return sizes;
    }

    internal static ComparisonMessage[] CreateMessages(int count, int bytes, IOutboxSerializer? sizingCodec = null)
    {
        // Above 255 ASCII bytes, the MessagePack string header is constant throughout the 512 B to 16 KiB sweep.
        var probeText = sizingCodec is null ? "" : new string('x', 256);
        var overhead = BodySize(new ComparisonMessage(Guid.Empty, probeText)) - probeText.Length;
        var random = new Random(17893 + bytes);
        var text = new string(Enumerable.Range(0, bytes - overhead).Select(_ => "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"[random.Next(62)]).ToArray());
        var messages = Enumerable.Range(0, count).Select(_ => new ComparisonMessage(Guid.NewGuid(), text)).ToArray();
        Assert(BodySize(messages[0]) == bytes, "Payload size mismatch");
        return messages;

        int BodySize(ComparisonMessage message) => sizingCodec is null
            ? JsonSerializer.SerializeToUtf8Bytes(message, Json).Length
            : sizingCodec.Serialize(message).Content.Length;
    }
    private sealed record Sample(string Library, string Boundary, int PayloadBytes, int SerializedPayloadBytes, int BatchSize, int SampleNumber, int Iterations, double ElapsedSeconds, double MessagesPerSecond, double MeanMilliseconds, double P95Milliseconds, double AllocatedBytesPerOperation, double[] SortedLatencyMilliseconds);
}

internal sealed class ComparisonDatabase(NpgsqlDataSource source, NpgsqlDataSource? admin = null, string? name = null) : IAsyncDisposable
{
    internal NpgsqlDataSource Source { get; } = source;

    internal static async Task<ComparisonDatabase> Open(bool isolated)
    {
        if (!isolated) return new(NpgsqlDataSource.Create(Program.ConnectionString));

        var databaseName = $"outbox_comparison_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(Program.ConnectionString);
        var administration = NpgsqlDataSource.Create(settings.ConnectionString);
        settings.Database = databaseName;
        NpgsqlDataSource? scratch = null;
        try
        {
            scratch = NpgsqlDataSource.Create(settings.ConnectionString);
            // The name is generated here and contains only lower-case letters, underscores and hex digits.
            await using var create = administration.CreateCommand($"create database {databaseName}");
            await create.ExecuteNonQueryAsync();
            return new(scratch, administration, databaseName);
        }
        catch
        {
            if (scratch is not null) await scratch.DisposeAsync();
            await administration.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Source.DisposeAsync();
        if (admin is null) return;
        await using var administration = admin;
        await using var drop = administration.CreateCommand($"drop database {name}");
        await drop.ExecuteNonQueryAsync();
    }
}

public sealed record ComparisonMessage(Guid OutboxMessageId, string Data) : IOutboxEvent
{
    /// <summary>Settable so the Princz adapter can give each write a new id without copying the message inside the clock.</summary>
    public Guid OutboxMessageId { get; set; } = OutboxMessageId;
}

internal abstract class Adapter(NpgsqlDataSource db) : IAsyncDisposable
{
    protected NpgsqlDataSource Db { get; } = db;
    public abstract string Name { get; }
    /// <summary>False for a write that takes no caller transaction, so a write that must not commit is skipped rather than rolled back.</summary>
    public virtual bool HasCallerTransaction => true;
    public virtual string BrokerBoundary => "stored-rows-read-confirmed-rabbitmq-native-ack-and-consumer";
    protected abstract string Table { get; }
    protected abstract string PayloadSelect { get; }
    public abstract Task Initialize();
    public abstract Task Write(ComparisonMessage[] messages, bool commit);
    // The three calls inside a clock return ValueTask, and every override uses the pooling builder, so no row pays a Task per operation.
    public virtual ValueTask Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct) => ThrowHelper.ThrowNotSupportedException<ValueTask>(Name);
    /// <summary>The library's own read of pending rows. The result is only for <see cref="CompleteBatch"/>.</summary>
    public virtual ValueTask<object> ReadBatch(int batchSize, CancellationToken ct) => ThrowHelper.ThrowNotSupportedException<ValueTask<object>>(Name);
    public virtual ValueTask CompleteBatch(object batch, CancellationToken ct) => ThrowHelper.ThrowNotSupportedException<ValueTask>(Name);
    public virtual async Task VerifyDispatched(int expectedCount)
    {
        await using var cmd = Db.CreateCommand(PendingCountSql);
        Program.Assert((long)(await cmd.ExecuteScalarAsync())! == 0, $"{Name}: pending messages after broker dispatch");
    }
    protected virtual string PendingCountSql => $"select count(*) from {Table}";
    public virtual async Task Reset() { await using var cmd = Db.CreateCommand($"truncate table {Table} cascade"); await cmd.ExecuteNonQueryAsync(); }
    public virtual async Task Verify(ComparisonMessage[] messages, int expectedCount)
    {
        await using var cmd = Db.CreateCommand($"select count(*) from {Table}"); var count = (long)(await cmd.ExecuteScalarAsync())!;
        Program.Assert(count == expectedCount, $"{Name}: expected {expectedCount} rows, got {count}"); if (count == 0) return;
        await using var payloadCmd = Db.CreateCommand(PayloadSelect.Replace(" limit 1", "", StringComparison.Ordinal)); await using var reader = await payloadCmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            Program.Assert(MatchesPayload(reader.GetValue(0), messages[0].Data), $"{Name}: payload differs");
        }
    }
    protected virtual bool MatchesPayload(object payload, string expected)
    {
        var text = payload is byte[] bytes ? Encoding.UTF8.GetString(bytes) : payload as string;
        return text is not null && text.Contains(expected, StringComparison.Ordinal);
    }

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <param name="endpoint">A Kafka or NATS broker with its consumer, started in <see cref="Initialize"/> and disposed with the row.</param>
internal sealed class PrinczAdapter(NpgsqlDataSource db, bool array = false, bool copy = false, IOutboxStore? customStore = null, string? name = null, Func<IOutboxStore, int, OutboxDispatcher>? dispatcher = null, bool commitWithInsert = false, OutboxStorageLayout layout = OutboxStorageLayout.SingleTable, IComparisonEndpoint? endpoint = null, string? brokerBoundary = null, IOutboxSerializer? serializer = null) : Adapter(db)
{
    private NpgsqlOutboxUnitOfWorkProvider _provider = null!;
    private IOutboxStore _store = null!;
    private readonly IOutboxSerializer _serializer = serializer ?? Program.JsonCodec;

    internal int SerializedBytes(ComparisonMessage message) => _serializer.Serialize(message).Content.Length;

    protected override bool MatchesPayload(object payload, string expected) =>
        payload is byte[] body && _serializer.DeserializeMemory(body, typeof(ComparisonMessage), _serializer.Format, OutboxContentEncoding.None) is ComparisonMessage message
        && message.Data == expected;
    private bool Split => layout == OutboxStorageLayout.Split;
    public override string Name => name ?? (copy ? "PrinczCopy" : array ? "PrinczArray" : "Princz");
    public override string BrokerBoundary => brokerBoundary ?? base.BrokerBoundary;
    protected override string Table => Split ? "outbox.outbox_message_records" : "outbox.outbox_messages";
    protected override string PayloadSelect => $"select content from {Table} limit 1";
    public override async Task Initialize()
    {
        await using var ctx = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(Db).Options); await ctx.Database.MigrateAsync();
        if (Split)
        {
            // The split tables go beside the single-table ones. Both models own the type and inbox tables, so the Split
            // migration set cannot run in this database: its create script runs instead and skips what is already there.
            await using var split = new OutboxSplitDbContext(new DbContextOptionsBuilder<OutboxSplitDbContext>().UseNpgsql(Db).Options);
            await using var create = Db.CreateCommand(split.Database.GenerateCreateScript().Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ", StringComparison.Ordinal).Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ", StringComparison.Ordinal) + OutboxSchema.PostCreateSql(layout));
            await create.ExecuteNonQueryAsync();
        }
        await using var cmd = Db.CreateCommand("insert into outbox.outbox_message_types(id,assembly_qualified_type_name) values(1,$1) on conflict do nothing"); cmd.Parameters.Add(new NpgsqlParameter<string> { TypedValue = typeof(ComparisonMessage).AssemblyQualifiedName! }); await cmd.ExecuteNonQueryAsync();
        MessageTypeHelper.Add(1, typeof(ComparisonMessage)); _provider = new(Db, _serializer, TimeProvider.System, null, copy ? OutboxWriterMode.Copy : array ? OutboxWriterMode.Array : OutboxWriterMode.Batch, commitWithInsert: commitWithInsert, layout: layout);
        // MarkProcessed, the library default since 0.1.1; pinned so the row keeps its meaning if the default moves.
        _store = customStore ?? new NpgsqlPooledOutboxStore(Db) { Layout = layout, Completion = OutboxCompletion.MarkProcessed };
        if (endpoint is not null) await endpoint.StartAsync();
    }
    public override async Task Reset() { await base.Reset(); if (Split) { await using var cmd = Db.CreateCommand("truncate table outbox.outbox_message_state"); await cmd.ExecuteNonQueryAsync(); } }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        // The harness writes the same messages repeatedly, and an event's id is its row id, so each write needs fresh ids.
        // Set in place: the caller keeps the stored id, which the broker lane checks deliveries against, and a copy per
        // message (about 4 KB per batch of 100) is not charged to the library's write.
        await using var uow = await _provider.CreateUnitOfWorkAsync();
        foreach (var m in messages) { m.OutboxMessageId = Guid.CreateVersion7(); uow.AddOutboxMessage(m); }
        if (commit) await uow.CommitAsync();
    }
    private OutboxDispatcher? _dispatcher;
    private int _dispatcherBatchSize;
    // Confirmed ids, kept across operations as the dispatcher keeps its rented buffer, so the clock holds no array of the harness.
    private Guid[] _ids = [];
    // The read opens the transaction that holds the row locks; nothing is durable until SaveAsync commits, so the complete lane holds the only commit.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var batch = await _store.ReadBatchAsync(batchSize, ct: ct); var messages = batch.Messages;
        if (messages.Count != batchSize) { await batch.DisposeAsync(); Program.Fail($"{Name}: acquired count"); }
        if (_ids.Length < messages.Count) _ids = new Guid[messages.Count];
        for (var i = 0; i < messages.Count; i++) _ids[i] = messages[i].Id;
        return batch;
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask CompleteBatch(object read, CancellationToken ct)
    {
        var batch = (IOutboxReadBatch)read; var count = batch.Messages.Count;
        await using (batch) if ((await batch.SaveAsync(_ids.AsMemory(0, count), default, ct)).Completed != count) Program.Fail($"{Name}: completed count");
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        if (dispatcher is not null)
        {
            // Kept across operations: a worker has one dispatcher, and the dispatcher reuses its publish window between batches.
            if (_dispatcher is null || _dispatcherBatchSize != batchSize) (_dispatcher, _dispatcherBatchSize) = (dispatcher(_store, batchSize), batchSize);
            var result = await _dispatcher.DispatchAsync(ct);
            if (result.Acquired != batchSize || result.Acknowledged != batchSize) Program.Fail($"{Name}: dispatched {result}");
            return;
        }
        await using var batch = await _store.ReadBatchAsync(batchSize, ct: ct); var messages = batch.Messages;
        if (messages.Count != batchSize) Program.Fail($"{Name}: acquired count");
        if (_ids.Length < batchSize) _ids = new Guid[batchSize];
        for (var i = 0; i < messages.Count; i++) { _ids[i] = messages[i].Id; await publisher.Publish(JsonSerializer.Deserialize<ComparisonMessage>(messages[i].Content.Span, Program.Json)!, ct); }
        if ((await batch.SaveAsync(_ids.AsMemory(0, batchSize), default, ct)).Completed != batchSize) Program.Fail($"{Name}: completed count");
    }
    public override async ValueTask DisposeAsync()
    {
        (_store as IDisposable)?.Dispose();
        if (endpoint is not null) await endpoint.DisposeAsync();
    }
    protected override string PendingCountSql => $"select count(*) from {(Split ? "outbox.outbox_message_state" : Table)} where processed_on_utc is null";
}

internal sealed class EricksonAdapter(NpgsqlDataSource db) : Adapter(db)
{
    private EricksonLopez.Outbox.Storage.PostgreSql.PostgreSqlOutboxRepository _repository = null!;
    public override string Name => "EricksonLopez";
    protected override string Table => "erickson.messages";
    protected override string PayloadSelect => $"select payload::text from {Table} limit 1";
    public override async Task Initialize()
    {
        await using var cmd = Db.CreateCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "erickson-schema.sql"))); await cmd.ExecuteNonQueryAsync();
        _repository = new(Db, Options.Create(new EricksonLopez.Outbox.OutboxRuntimeOptions { SchemaName = "erickson", TableName = "messages" }));
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var conn = await Db.OpenConnectionAsync(); await using var tx = await conn.BeginTransactionAsync(); var rows = new EricksonMessage[messages.Length];
        for (var i = 0; i < rows.Length; i++) rows[i] = new(Guid.NewGuid(), "comparison.message", JsonSerializer.SerializeToUtf8Bytes(messages[i], Program.Json), null, null, "{}"u8.ToArray(), DateTimeOffset.UtcNow, null, null, EricksonLopez.Outbox.OutboxMessageStatus.Pending, 0, null);
        var context = new EricksonLopez.Outbox.Persistence.DbTransactionContext(tx); if (rows.Length == 1) await _repository.InsertAsync(rows[0], context); else await _repository.InsertBatchAsync(rows, context); if (commit) await tx.CommitAsync();
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var messages = await _repository.FetchPendingAsync(batchSize, ct); if (messages.Count != batchSize) Program.Fail($"{Name}: acquired count"); return messages;
    }
    public override ValueTask CompleteBatch(object batch, CancellationToken ct) => _repository.MarkAsDispatchedAsync((IReadOnlyList<EricksonMessage>)batch, ct);
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        var messages = await _repository.FetchPendingAsync(batchSize, ct); if (messages.Count != batchSize) Program.Fail($"{Name}: acquired count");
        foreach (var m in messages) await publisher.Publish(JsonSerializer.Deserialize<ComparisonMessage>(m.Payload.Span, Program.Json)!, ct);
        await _repository.MarkAsDispatchedAsync(messages, ct);
    }
}

internal sealed class SlimAdapter(NpgsqlDataSource db) : Adapter(db)
{
    private readonly PostgreSqlSettings _settings = new() { DatabaseSchemaName = "slim" }; private PostgreSqlOutboxTemplate _template = null!;
    public override string Name => "SlimMessageBus";
    protected override string Table => "slim.smb_outbox";
    protected override string PayloadSelect => $"select message_payload from {Table} limit 1";
    public override async Task Initialize()
    {
        await using (var create = Db.CreateCommand("create schema if not exists slim")) await create.ExecuteNonQueryAsync();
        _template = new(_settings); await using var conn = await Db.OpenConnectionAsync(); var svc = new PostgreSqlTransactionService(conn, _settings);
        var repo = new PostgreSqlOutboxMessageRepository(NullLogger.Instance, _settings, TimeProvider.System, _template, conn, svc);
        await new PostgreSqlOutboxMigrationService(NullLogger<PostgreSqlOutboxMigrationService>.Instance, new PostgreSqlOutboxSettings { PostgreSqlSettings = _settings }, repo, _template).Migrate(CancellationToken.None);
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var conn = await Db.OpenConnectionAsync(); var svc = new PostgreSqlTransactionService(conn, _settings); await svc.BeginTransaction();
        var repo = new PostgreSqlOutboxMessageRepository(NullLogger.Instance, _settings, TimeProvider.System, _template, conn, svc);
        try { foreach (var m in messages) await repo.Create("comparison", new Dictionary<string, object>(), "comparison", "comparison.message", JsonSerializer.SerializeToUtf8Bytes(m, Program.Json), CancellationToken.None); if (commit) await svc.CommitTransaction(); else await svc.RollbackTransaction(); }
        catch { await svc.RollbackTransaction(); throw; }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var conn = await Db.OpenConnectionAsync(ct); var svc = new PostgreSqlTransactionService(conn, _settings);
        var repo = new PostgreSqlOutboxMessageRepository(NullLogger.Instance, _settings, TimeProvider.System, _template, conn, svc);
        var messages = await repo.LockAndSelect("comparison", batchSize, false, TimeSpan.FromMinutes(5), ct); if (messages.Count != batchSize) Program.Fail($"{Name}: acquired count");
        return (conn, repo, messages);
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask CompleteBatch(object batch, CancellationToken ct)
    {
        var (conn, repo, messages) = ((NpgsqlConnection, PostgreSqlOutboxMessageRepository, IReadOnlyCollection<PostgreSqlOutboxMessage>))batch;
        await using (conn) await repo.UpdateToSent(messages, ct);
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        await using var conn = await Db.OpenConnectionAsync(ct); var svc = new PostgreSqlTransactionService(conn, _settings);
        var repo = new PostgreSqlOutboxMessageRepository(NullLogger.Instance, _settings, TimeProvider.System, _template, conn, svc);
        var messages = await repo.LockAndSelect("comparison", batchSize, false, TimeSpan.FromMinutes(5), ct); if (messages.Count != batchSize) Program.Fail($"{Name}: acquired count");
        foreach (var m in messages) await publisher.Publish(JsonSerializer.Deserialize<ComparisonMessage>(m.MessagePayload, Program.Json)!, ct);
        await repo.UpdateToSent(messages, ct);
    }
    protected override string PendingCountSql => $"select count(*) from {Table} where delivery_complete=false";
}

/// <summary>Wolverine's storage calls driven by hand. Saves stay on <c>db</c>; <c>storeDb</c>, when given, carries what its store itself writes.</summary>
internal sealed class WolverineAdapter(NpgsqlDataSource db, bool broker = false, string name = "Wolverine", NpgsqlDataSource? storeDb = null) : Adapter(db)
{
    // One instance, so no Wolverine row pays the harness a Uri per operation.
    internal static readonly Uri Destination = new("rabbitmq://localhost/comparison");
    private IHost _host = null!; private IMessageDatabase _store = null!;
    public override string Name => name;
    internal IMessageDatabase Store => _store;
    protected override string Table => "wolverine.wolverine_outgoing_envelopes";
    protected override string PayloadSelect => $"select body from {Table} limit 1";
    public override async Task Initialize()
    {
        _host = Host.CreateDefaultBuilder().ConfigureLogging(l => l.ClearProviders()).UseWolverine(o => { o.PersistMessagesWithPostgresql(storeDb ?? Db, "wolverine"); o.Durability.DurabilityAgentEnabled = false; if (broker) o.Durability.Mode = DurabilityMode.ServerlessWithOutbox; o.Discovery.DisableConventionalDiscovery(); }).Build();
        var runtime = _host.Services.GetRequiredService<IWolverineRuntime>(); _store = (IMessageDatabase)runtime.Storage; await _store.Admin.MigrateAsync();
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var conn = await Db.OpenConnectionAsync(); await using var tx = await conn.BeginTransactionAsync(); var rows = new Envelope[messages.Length];
        for (var i = 0; i < rows.Length; i++) rows[i] = new Envelope { Id = Guid.NewGuid(), Data = JsonSerializer.SerializeToUtf8Bytes(messages[i], Program.Json), MessageType = "comparison.message", ContentType = "application/json", Destination = Destination, SentAt = DateTimeOffset.UtcNow, OwnerId = 1 };
        await _store.StoreOutgoingAsync(tx, rows); if (commit) await tx.CommitAsync();
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var messages = await _store.Outbox.LoadOutgoingAsync(Destination); if (messages.Count != batchSize) Program.Fail($"{Name}: loaded count {messages.Count}"); return messages;
    }
    public override ValueTask CompleteBatch(object batch, CancellationToken ct) => new(_store.Outbox.DeleteOutgoingAsync(AsArray((IReadOnlyList<Envelope>)batch)));
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct)
    {
        var messages = await _store.Outbox.LoadOutgoingAsync(Destination); if (messages.Count != batchSize) Program.Fail($"{Name}: loaded count {messages.Count}, expected {batchSize}; store {_store.GetType().Name}");
        foreach (var m in messages) await publisher.Publish(JsonSerializer.Deserialize<ComparisonMessage>(m.Data, Program.Json)!, ct);
        await _store.Outbox.DeleteOutgoingAsync(AsArray(messages));
    }
    // DeleteOutgoingAsync takes an array; a loaded list that already is one goes through without a copy.
    private static Envelope[] AsArray(IReadOnlyList<Envelope> envelopes) => envelopes as Envelope[] ?? [.. envelopes];
    public override ValueTask DisposeAsync() { _host?.Dispose(); return ValueTask.CompletedTask; }
}

internal sealed class MassTransitAdapter(NpgsqlDataSource db, bool broker = false) : Adapter(db)
{
    private ServiceProvider _services = null!;
    public override string Name => "MassTransit";
    // Delivery finishes once the state row is gone. At its default limit of 100 that takes further transactions after the messages go.
    protected override string PendingCountSql => "select (select count(*) from masstransit.\"OutboxMessage\") + (select count(*) from masstransit.\"OutboxState\")";
    protected override string Table => "masstransit.\"OutboxMessage\"";
    protected override string PayloadSelect => $"select \"Body\" from {Table} limit 1";
    public override async Task Initialize()
    {
        var services = new ServiceCollection(); services.AddLogging(); services.AddDbContext<MassTransitContext>(o => o.UseNpgsql(Db));
        services.AddMassTransit(x =>
        {
            x.AddEntityFrameworkOutbox<MassTransitContext>(o => { o.UsePostgres(); o.QueryDelay = TimeSpan.FromMilliseconds(10); o.UseBusOutbox(b => { if (!broker) b.DisableDeliveryService(); }); });
            if (broker) x.UsingRabbitMq((context, cfg) => BrokerComparison.ConfigureHost(cfg)); else x.UsingInMemory((context, cfg) => { });
        });
        _services = services.BuildServiceProvider(); await using var scope = _services.CreateAsyncScope(); var ctx = scope.ServiceProvider.GetRequiredService<MassTransitContext>();
        await using var check = Db.CreateCommand("select to_regclass('masstransit.\"OutboxMessage\"') is not null");
        if (!(bool)(await check.ExecuteScalarAsync())!) { await using var cmd = Db.CreateCommand(ctx.Database.GenerateCreateScript()); await cmd.ExecuteNonQueryAsync(); }
        if (broker) { await Reset(); foreach (var hosted in _services.GetServices<IHostedService>()) await hosted.StartAsync(CancellationToken.None); }
    }
    public override async Task Write(ComparisonMessage[] messages, bool commit)
    {
        await using var scope = _services.CreateAsyncScope(); var ctx = scope.ServiceProvider.GetRequiredService<MassTransitContext>(); await using var tx = await ctx.Database.BeginTransactionAsync(); var endpoint = scope.ServiceProvider.GetRequiredService<IPublishEndpoint>();
        foreach (var m in messages) await endpoint.Publish(m); await ctx.SaveChangesAsync(); if (commit) await tx.CommitAsync();
    }
    // MassTransit has no public single poll, so this replays its delivery service's statements through its public entities.
    internal sealed record ReplicaRead(AsyncServiceScope Scope, MassTransitContext Context, IDbContextTransaction Transaction, OutboxState State, List<OutboxMessage> Messages);
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<object> ReadBatch(int batchSize, CancellationToken ct)
    {
        var scope = _services.CreateAsyncScope(); var ctx = scope.ServiceProvider.GetRequiredService<MassTransitContext>();
        var tx = await ctx.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var state = (await ctx.Set<OutboxState>().FromSqlRaw(new PostgresLockStatementProvider().GetOutboxStatement(ctx)).AsTracking().ToListAsync(ct)).Single();
        state.LockId = Guid.NewGuid(); ctx.Update(state); await ctx.SaveChangesAsync(ct);
        var last = state.LastSequenceNumber ?? 0;
        var messages = await ctx.Set<OutboxMessage>().Where(x => x.OutboxId == state.OutboxId && x.SequenceNumber > last).OrderBy(x => x.SequenceNumber).Take(batchSize).AsNoTracking().ToListAsync(ct);
        if (messages.Count != batchSize) Program.Fail($"{Name}: acquired count");
        return new ReplicaRead(scope, ctx, tx, state, messages);
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask CompleteBatch(object batch, CancellationToken ct)
    {
        var read = (ReplicaRead)batch;
        await using (read.Scope)
        {
            foreach (var message in read.Messages) read.Context.Remove((object)message);
            read.Context.Remove(read.State); await read.Context.SaveChangesAsync(ct); await read.Transaction.CommitAsync(ct);
        }
    }
    public override async Task Reset() { await using var cmd = Db.CreateCommand("truncate table masstransit.\"OutboxState\",masstransit.\"OutboxMessage\" cascade"); await cmd.ExecuteNonQueryAsync(); }
    public override ValueTask Dispatch(IPublishEndpoint publisher, int batchSize, CancellationToken ct) => default;
    public override async ValueTask DisposeAsync() { if (_services == null) return; if (broker) foreach (var hosted in _services.GetServices<IHostedService>().Reverse()) await hosted.StopAsync(CancellationToken.None); await _services.DisposeAsync(); }
}

internal sealed class MassTransitContext(DbContextOptions<MassTransitContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) { model.HasDefaultSchema("masstransit"); model.AddInboxStateEntity(); model.AddOutboxMessageEntity(); model.AddOutboxStateEntity(); }
}

/// <summary>
/// Process-wide counters read at the edges of a lane A sample, outside its allocation windows (review B15). None of the
/// reads allocates. Subtracting two readings gives the sample's deltas.
/// </summary>
internal readonly record struct ProcessCounters(long Timestamp, TimeSpan UserCpu, TimeSpan KernelCpu, TimeSpan JitTime,
    long JitMethods, int Gen0, int Gen1, int Gen2, TimeSpan GcPause, long ThreadPoolWorkItems, int ThreadPoolThreads,
    long LockContentions)
{
    public static ProcessCounters Take()
    {
        var cpu = Environment.CpuUsage;
        return new(Stopwatch.GetTimestamp(), cpu.UserTime, cpu.PrivilegedTime, System.Runtime.JitInfo.GetCompilationTime(),
            System.Runtime.JitInfo.GetCompiledMethodCount(), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            GC.GetTotalPauseDuration(), ThreadPool.CompletedWorkItemCount, ThreadPool.ThreadCount, Monitor.LockContentionCount);
    }

    /// <summary>The deltas from <paramref name="before"/> to <paramref name="after"/>; the thread count is the later reading.</summary>
    public static SampleCounters operator -(ProcessCounters after, ProcessCounters before) => new(
        Stopwatch.GetElapsedTime(before.Timestamp, after.Timestamp).TotalMilliseconds,
        (after.UserCpu - before.UserCpu).TotalMilliseconds, (after.KernelCpu - before.KernelCpu).TotalMilliseconds,
        (after.JitTime - before.JitTime).TotalMilliseconds, after.JitMethods - before.JitMethods,
        after.Gen0 - before.Gen0, after.Gen1 - before.Gen1, after.Gen2 - before.Gen2, (after.GcPause - before.GcPause).TotalMilliseconds,
        after.ThreadPoolWorkItems - before.ThreadPoolWorkItems, after.ThreadPoolThreads, after.LockContentions - before.LockContentions);
}

/// <summary>One lane A sample's process counters: whole-sample wall time and CPU split into user and kernel, JIT time and
/// methods compiled, collections per generation, GC pause, thread-pool work items, the thread-pool size at its end and
/// lock contentions. A sample with zero JIT methods and zero gen2 collections is free of tiering and full GCs.</summary>
internal sealed record SampleCounters(double ElapsedMilliseconds, double UserCpuMilliseconds, double KernelCpuMilliseconds,
    double JitMilliseconds, long JitMethods, int Gen0, int Gen1, int Gen2, double GcPauseMilliseconds, long ThreadPoolWorkItems,
    int ThreadPoolThreads, long LockContentions);
