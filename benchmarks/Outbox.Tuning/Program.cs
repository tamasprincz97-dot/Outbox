using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using MemoryPack;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Utils;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Outbox.DispatchComparison;

namespace Outbox.Tuning;

[MessagePackObject, MemoryPackable]
public partial class Event : IOutboxEvent
{
    [Key(0)] public Guid OutboxMessageId { get; set; }
    [Key(1)] public string Text { get; set; } = "";
}

internal sealed record Configuration(string Name, OutboxWriterMode Writer = OutboxWriterMode.Compatibility,
    int Batch = 100, int Parallelism = 4, int Channels = 4, string Codec = "json",
    bool AsyncCommit = false, bool Single = false, int ConcurrentBatches = 1, bool CommandPool = false, int WorkBatches = 1,
    bool RowLock = false, string? Preparation = null, int ConnectionLimit = 0);

internal sealed record Result(string Name, int PayloadBytes, bool RandomPayload, int Batch, int WorkBatches, int Sample,
    int Iterations, double MessagesPerSecond, double SaveMilliseconds, double DispatchMilliseconds, double P50Milliseconds,
    double P95Milliseconds, double P99Milliseconds, double AllocatedBytesPerMessage, double CpuMillisecondsPerMessage,
    double WalBytesPerMessage, Dictionary<string, double> StageMilliseconds, double[] OperationMilliseconds,
    int? RetainedPreparedConnections = null, int? DatabaseSessionsAfterRun = null);

internal static class Program
{
    private const int TypeId = 9102;
    private const int Warmups = 10;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static string ConnectionString => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    private static readonly ConcurrentDictionary<string, (double Total, int Count)> Stages = new();
    private static string QueueType = "classic";

    public static async Task Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        var samples = int.Parse(Arg("--samples", "3"));
        var iterations = int.Parse(Arg("--iterations", "20"));
        var output = Path.GetFullPath(Arg("--output", "artifacts/tuning"));
        var filter = Arg("--filter", "");
        var only = Arg("--only", "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stage = Arg("--stage", "all");
        var random = args.Contains("--random");
        var profile = args.Contains("--profile");
        QueueType = Arg("--queue-type", "classic");
        if (QueueType is not ("classic" or "quorum")) throw new ArgumentException("queue-type must be classic or quorum.");
        var payloads = Arg("--payloads", "512,8192").Split(',').Select(int.Parse).ToArray();
        if (samples <= 0 || iterations <= 0 || payloads.Any(p => p <= 0)) throw new ArgumentOutOfRangeException(nameof(args));
        Directory.CreateDirectory(output);
        MessageTypeHelper.Add(TypeId, typeof(Event));
        var adminSettings = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            MaxPoolSize = 1, MinPoolSize = 0, ApplicationName = "outbox-tuning-observer"
        };
        await using var admin = NpgsqlDataSource.Create(adminSettings.ConnectionString);
        var database = await TuningDatabase.Prepare(admin, TypeId);
        if (args.Contains("--row-lock-check"))
        {
            var checks = await RowLockChecks.Run(admin, TypeId);
            await File.WriteAllTextAsync(Path.Combine(output, "row-lock-checks.json"), JsonSerializer.Serialize(checks, Json));
            Console.WriteLine(JsonSerializer.Serialize(checks, Json));
            return;
        }
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, listener) => { if (instrument.Meter.Name == "Princz.Outbox" && instrument.Name.EndsWith("duration")) listener.EnableMeasurementEvents(instrument); };
        metrics.SetMeasurementEventCallback<double>((instrument, measurement, _, _) =>
            Stages.AddOrUpdate(instrument.Name, (measurement, 1), (_, old) => (old.Total + measurement, old.Count + 1)));
        metrics.Start();
        var cases = Cases(stage).Where(c => (filter.Length == 0 || c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) && (only.Count == 0 || only.Contains(c.Name))).ToArray();
        if (cases.Length == 0) throw new ArgumentException("No matching benchmark cases.");
        var all = new List<Result>();
        using var observationLifetime = new CancellationTokenSource();
        var waits = new ConcurrentDictionary<string, long>();
        var observations = profile ? ObserveWaits(admin, waits, observationLifetime.Token) : Task.CompletedTask;
        var randomOrder = new Random(37);
        try
        {
        foreach (var payload in payloads)
        for (var sample = 0; sample < samples; sample++)
        foreach (var config in cases.OrderBy(_ => randomOrder.Next()))
        {
            var row = await Measure(admin, config, payload, random, sample, iterations);
            all.Add(row);
            Console.WriteLine(JsonSerializer.Serialize(row, Json));
            await File.WriteAllTextAsync(Path.Combine(output, "samples.json"), JsonSerializer.Serialize(all, Json));
        }
        }
        finally
        {
            await observationLifetime.CancelAsync();
            try { await observations; } catch (OperationCanceledException) when (observationLifetime.IsCancellationRequested) { }
        }
        if (profile)
        {
            await File.WriteAllTextAsync(Path.Combine(output, "wait-samples.json"), JsonSerializer.Serialize(waits, Json));
            await ProfileDatabase(admin, output);
        }
        var environment = new
        {
            Utc = DateTimeOffset.UtcNow, Runtime = Environment.Version.ToString(), CpuCount = Environment.ProcessorCount,
            Cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            Library = ((System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(typeof(OutboxDispatcher).Assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute)))?.InformationalVersion,
            Npgsql = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString(),
            RabbitMqClient = typeof(ConnectionFactory).Assembly.GetName().Version?.ToString(),
#if COMMAND_POOL
            CommandPool = ((System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(typeof(global::NpgsqlCommandPool.PreparedCommandPool<>).Assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute)))?.InformationalVersion,
#endif
            samples, iterations, stage, random, payloads, Warmups, QueueType, DurableQueues = true, Configurations = cases, Database = database,
            ObserverConnectionLimit = 1,
            Guarantees = "Logged durable producer commits, durable RabbitMQ queues, persistent mandatory confirmed publishes, exact consumer payload and identity verification. Claim rows use token fencing; row-lock rows retain the exact transaction through publication and return acknowledgements only after commit.",
            Limitations = "One host shared by client/database/broker; randomized case order; allocation includes harness and receiver work on all managed threads. Latencies cover a producer transaction group through receipt, not individual queue residence. WorkBatches must match when comparing latency. Row-lock is a per-batch benchmark prototype with unpooled outcome commands and the existing dispatcher's token/renewal scaffolding; it holds a connection and transaction during broker I/O. No sustained-load, session-network-failure or power-loss claim."
        };
        await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(environment, Json));
    }

    private static async Task ObserveWaits(NpgsqlDataSource source, ConcurrentDictionary<string, long> waits, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(15));
        while (await timer.WaitForNextTickAsync(ct))
        {
            await using var command = source.CreateCommand("""
                SELECT COALESCE(wait_event_type, 'Running') || '/' || COALESCE(wait_event, 'Running'), count(*)
                FROM pg_stat_activity WHERE application_name IN ('outbox-tuning-producer','outbox-tuning-dispatch') AND state = 'active'
                GROUP BY wait_event_type, wait_event
                """);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) waits.AddOrUpdate(reader.GetString(0), reader.GetInt64(1), (_, previous) => previous + reader.GetInt64(1));
        }
    }

    private static async Task ProfileDatabase(NpgsqlDataSource source, string output)
    {
        var footprint = await Scalar(source, """
            SELECT json_build_object('rows', count(*), 'wireBytes', avg(octet_length(content)),
              'storedBytes', avg(pg_column_size(content)), 'tableBytes', pg_table_size('outbox.outbox_messages'),
              'indexBytes', pg_indexes_size('outbox.outbox_messages'))::text FROM outbox.outbox_messages
            """);
        await File.WriteAllTextAsync(Path.Combine(output, "footprint.json"), footprint);
        await Sql(source, "UPDATE outbox.outbox_messages SET processed_on_utc=NULL; ANALYZE outbox.outbox_messages");
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, WAL, FORMAT JSON) " + NpgsqlOutboxStore.ClaimSql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = "profile" });
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { NpgsqlDbType = NpgsqlDbType.Interval, TypedValue = TimeSpan.FromMinutes(1) });
        command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = 100 });
        var plan = (string)(await command.ExecuteScalarAsync())!;
        await File.WriteAllTextAsync(Path.Combine(output, "claim-plan.json"), plan);
        await transaction.RollbackAsync();
    }

    private static IEnumerable<Configuration> Cases(string stage)
    {
        if (stage == "database-dispatch")
        foreach (var batch in new[] { 1, 100 })
        {
            yield return new($"db-current-b{batch}", Writer: OutboxWriterMode.Array, Batch: batch, Parallelism: 32, ConnectionLimit: 16);
            yield return new($"db-explicit-b{batch}", Writer: OutboxWriterMode.Array, Batch: batch, Parallelism: 32, Preparation: "explicit", ConnectionLimit: 16);
            yield return new($"db-auto-b{batch}", Writer: OutboxWriterMode.Array, Batch: batch, Parallelism: 32, Preparation: "auto", ConnectionLimit: 16);
#if COMMAND_POOL
            yield return new($"db-command-pool-b{batch}", Writer: OutboxWriterMode.Array, Batch: batch, Parallelism: 32, CommandPool: true, ConnectionLimit: 16);
#endif
        }
        if (stage is "all" or "dispatch" or "row-lock")
        foreach (var batch in new[] { 1, 100 })
        foreach (var parallelism in new[] { 4, 32 })
        foreach (var work in new[] { 1, 4 })
        {
            var suffix = $"p{parallelism}-b{batch}" + (work == 1 ? "" : "-group4");
            yield return new($"claim-{suffix}", Batch: batch, Parallelism: parallelism, WorkBatches: work);
            yield return new($"row-lock-{suffix}", Batch: batch, Parallelism: parallelism, WorkBatches: work, RowLock: true);
        }
        if (stage is "all" or "writers")
        foreach (var batch in new[] { 1, 100 })
        foreach (var writer in new[] { OutboxWriterMode.Compatibility, OutboxWriterMode.Prepared, OutboxWriterMode.Array, OutboxWriterMode.Copy })
            yield return new($"writer-{writer}-b{batch}", Writer: writer, Batch: batch);
        if (stage is "all" or "dispatch")
        {
            foreach (var batch in new[] { 16, 64, 256 }) yield return new($"batch-{batch}", Batch: batch);
            foreach (var p in new[] { 4, 16, 32, 64 }) yield return new($"parallel-{p}", Parallelism: p);
            foreach (var channels in new[] { 1, 8 }) yield return new($"channels-{channels}", Parallelism: 32, Channels: channels);
            yield return new("prepared-p32", Writer: OutboxWriterMode.Prepared, Parallelism: 32);
            yield return new("async-commit", Parallelism: 32, AsyncCommit: true);
            yield return new("single", Parallelism: 32, Single: true);
            yield return new("overlap-1", Parallelism: 32, WorkBatches: 2);
            yield return new("overlap-2", Parallelism: 32, WorkBatches: 2, ConcurrentBatches: 2);
            yield return new("overlap-4", Parallelism: 32, WorkBatches: 4, ConcurrentBatches: 4);
            yield return new("overlap-1x4", Parallelism: 32, WorkBatches: 4);
            foreach (var batch in new[] { 1, 100 }) yield return new($"after-commit-b{batch}", Writer: OutboxWriterMode.PublishAfterCommit, Batch: batch, Parallelism: 32);
#if COMMAND_POOL
            yield return new("command-pool", Parallelism: 32, CommandPool: true);
#endif
        }
        if (stage is "all" or "codecs")
        foreach (var codec in new[] { "json", "memorypack", "messagepack", "messagepack-lz4" })
            yield return new($"codec-{codec}", Parallelism: 32, Codec: codec);
        if (stage == "finalists")
        {
            foreach (var batch in new[] { 1, 100 })
            {
                yield return new($"baseline-b{batch}", Batch: batch);
                yield return new($"prepared-b{batch}", Writer: OutboxWriterMode.Prepared, Batch: batch, Parallelism: 32);
                yield return new($"array-b{batch}", Writer: OutboxWriterMode.Array, Batch: batch, Parallelism: 32);
                yield return new($"memory-b{batch}", Writer: OutboxWriterMode.PublishAfterCommit, Batch: batch, Parallelism: 32);
            }
            yield return new("group-baseline", WorkBatches: 4);
            yield return new("group-p32", Parallelism: 32, WorkBatches: 4);
            yield return new("group-p32-overlap", Parallelism: 32, WorkBatches: 4, ConcurrentBatches: 4);
            yield return new("group-array-overlap", Writer: OutboxWriterMode.Array, Parallelism: 32, WorkBatches: 4, ConcurrentBatches: 4);
            yield return new("group-memory", Writer: OutboxWriterMode.PublishAfterCommit, Parallelism: 32, WorkBatches: 4);
            yield return new("group-memory-overlap", Writer: OutboxWriterMode.PublishAfterCommit, Parallelism: 32, WorkBatches: 4, ConcurrentBatches: 4);
            yield return new("group-lz4", Parallelism: 32, WorkBatches: 4, ConcurrentBatches: 4, Codec: "messagepack-lz4");
            yield return new("group-memory-lz4", Writer: OutboxWriterMode.PublishAfterCommit, Parallelism: 32, WorkBatches: 4, ConcurrentBatches: 4, Codec: "messagepack-lz4");
            yield return new("group-memory-lz4-b256", Writer: OutboxWriterMode.PublishAfterCommit, Batch: 256, Parallelism: 32, WorkBatches: 4, ConcurrentBatches: 4, Codec: "messagepack-lz4");
        }
    }

    private static async Task<Result> Measure(NpgsqlDataSource admin, Configuration config, int bytes, bool random, int sample, int iterations)
    {
        if (config.RowLock && (config.Writer == OutboxWriterMode.PublishAfterCommit || config.Single || config.ConcurrentBatches != 1 || config.CommandPool || config.AsyncCommit))
            throw new ArgumentException("Row-lock prototype requires durable polling, no custom/single store and ConcurrentBatches=1.");
        await Sql(admin, "TRUNCATE outbox.outbox_messages");
        var sourceBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
        sourceBuilder.ConnectionStringBuilder.ApplicationName = "outbox-tuning-producer";
        sourceBuilder.ConnectionStringBuilder.Multiplexing = false;
        sourceBuilder.ConnectionStringBuilder.MaxAutoPrepare = 0;
        if (config.ConnectionLimit > 0) sourceBuilder.ConnectionStringBuilder.MaxPoolSize = config.ConnectionLimit;
        await using var source = sourceBuilder.Build();
        var dispatchBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
        dispatchBuilder.ConnectionStringBuilder.ApplicationName = "outbox-tuning-dispatch";
        dispatchBuilder.ConnectionStringBuilder.Multiplexing = false;
        dispatchBuilder.ConnectionStringBuilder.MaxAutoPrepare = 0;
        if (config.ConnectionLimit > 0) dispatchBuilder.ConnectionStringBuilder.MaxPoolSize = config.ConnectionLimit;
        if (config.Preparation == "auto")
        {
            dispatchBuilder.ConnectionStringBuilder.MaxAutoPrepare = 16;
            dispatchBuilder.ConnectionStringBuilder.AutoPrepareMinUsages = 1;
        }
        if (config.AsyncCommit) dispatchBuilder.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
        await using var dispatchSource = dispatchBuilder.Build();
        IOutboxSerializer serializer = config.Codec switch
        {
            "json" => new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "memorypack" => new MemoryPackOutboxSerializer(),
            "messagepack" => new MessagePackOutboxSerializer(false),
            "messagepack-lz4" => new MessagePackOutboxSerializer(true),
            _ => throw new ArgumentException(config.Codec)
        };
        await using var broker = await new ConnectionFactory
        {
            Uri = new Uri(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/")
        }.CreateConnectionAsync();
        await using var receiver = await broker.CreateChannelAsync();
        var queue = (await receiver.QueueDeclareAsync("outbox-tuning-" + Guid.NewGuid().ToString("N"),
            durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = QueueType })).QueueName;
        await using var topology = new QueueCleanup(receiver, queue);
        var receipts = Channel.CreateUnbounded<Guid>();
        var expectedPayloads = new Dictionary<Guid, string>();
        var consumer = new AsyncEventingBasicConsumer(receiver);
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            try
            {
                var message = (Event)serializer.DeserializeMemory(delivery.Body, typeof(Event))!;
                if (!expectedPayloads.TryGetValue(message.OutboxMessageId, out var expectedText) || message.Text != expectedText)
                    throw new InvalidOperationException("Consumer decoded the wrong payload.");
                await receiver.BasicAckAsync(delivery.DeliveryTag, false);
                receipts.Writer.TryWrite(message.OutboxMessageId);
            }
            catch (Exception ex) { receipts.Writer.TryComplete(ex); }
        };
        await receiver.BasicConsumeAsync(queue, false, consumer);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(broker,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ChannelCount = config.Channels, ContentType = config.Codec == "json" ? "application/json" : "application/octet-stream" });
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(serializer);
        services.AddSingleton<IOutboxPublisher>(publisher);
        await using var prepared = config.Preparation is null ? null : new NativePrepareStore(dispatchSource, config.Preparation == "explicit");
        if (prepared is not null) services.AddSingleton<IOutboxStore>(prepared);
#if COMMAND_POOL
        CommandPoolOutboxStore? commandPool = null;
        if (config.CommandPool) { commandPool = new CommandPoolOutboxStore(dispatchSource); services.AddSingleton<IOutboxStore>(commandPool); }
#endif
        // A custom store already selects the dispatch source; do not ask the helper to replace it.
        services.AddNpgsqlOutboxServices(source, dispatchDataSource: config.CommandPool || prepared is not null ? null : dispatchSource,
            singleDispatcher: config.Single, writerMode: config.Writer);
        services.Configure<OutboxOptions>(o =>
        {
            o.OutboxProcessorBatchSize = config.Batch; o.OutboxProcessorMaxParalleism = config.Parallelism;
            o.ConcurrentBatches = config.ConcurrentBatches;
        });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var producer = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        var pipeline = provider.GetRequiredService<OutboxPipeline>();
        var input = Enumerable.Range(0, config.Batch).Select(i => new Event { Text = Text(bytes, random, i) }).ToArray();
        var expected = new HashSet<Guid>();

        async Task<(double Save, double Dispatch)> Operation()
        {
            expected.Clear();
            expectedPayloads.Clear();
            var saveStart = Stopwatch.GetTimestamp();
            for (var group = 0; group < config.WorkBatches; group++)
            {
                await using var unit = await producer.CreateUnitOfWork();
                foreach (var message in input)
                {
                    message.OutboxMessageId = Guid.NewGuid();
                    expected.Add(message.OutboxMessageId);
                    expectedPayloads.Add(message.OutboxMessageId, message.Text);
                    unit.AddOutboxMessage(message);
                }
                await unit.CommitAsync();
            }
            var save = Stopwatch.GetElapsedTime(saveStart).TotalMilliseconds;
            var publishStart = Stopwatch.GetTimestamp();
            var completed = 0;
            while (completed < config.Batch * config.WorkBatches)
            {
                OutboxDispatchResult result;
                if (config.RowLock)
                {
                    // One store/transaction per batch; provisional results never escape a failed commit.
                    await using var locked = new RowLockOutboxStore(dispatchSource, provider.GetRequiredService<IOptions<OutboxOptions>>().Value);
                    var lockedDispatcher = new OutboxDispatcher(locked, publisher, provider.GetRequiredService<IOptions<OutboxOptions>>(),
                        provider.GetRequiredService<ILogger<OutboxDispatcher>>());
                    result = await lockedDispatcher.DispatchAsync("tuning-row-lock");
                    var completeStart = Stopwatch.GetTimestamp();
                    await locked.CommitAsync();
                    var finalizeMilliseconds = Stopwatch.GetElapsedTime(completeStart).TotalMilliseconds;
                    Stages.AddOrUpdate("outbox.row_lock_finalize_duration", (finalizeMilliseconds, 1),
                        (_, old) => (old.Total + finalizeMilliseconds, old.Count + 1));
                }
                else if (config.ConcurrentBatches == 1) result = await dispatcher.DispatchAsync("tuning");
                else
                {
                    // Measures the worker's real path, not the finite public wave.
                    var drained = await pipeline.DrainAsync("tuning", CancellationToken.None);
                    if (drained.Error is not null) throw drained.Error;
                    result = drained.Result;
                }
                if (result.Acquired == 0 || result.Retried != 0 || result.LostClaims != 0 || result.PublisherUnavailable)
                    throw new InvalidOperationException("Dispatch did not preserve the workload contract.");
                completed += result.Acknowledged;
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            for (var i = 0; i < config.Batch * config.WorkBatches; i++)
                if (!expected.Remove(await receipts.Reader.ReadAsync(deadline.Token))) throw new InvalidOperationException("Duplicate or wrong delivery.");
            if (expected.Count != 0 || receipts.Reader.TryRead(out _)) throw new InvalidOperationException("Missing or unexpected delivery.");
            return (save, Stopwatch.GetElapsedTime(publishStart).TotalMilliseconds);
        }

        for (var i = 0; i < Warmups; i++) await Operation();
        Stages.Clear();
        var wal = await Scalar(admin, "SELECT pg_current_wal_lsn()::text");
        var times = new double[iterations];
        var allocated = GC.GetTotalAllocatedBytes(true);
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        double saveTotal = 0, dispatchTotal = 0;
        for (var i = 0; i < iterations; i++)
        {
            var t = Stopwatch.GetTimestamp();
            var measured = await Operation();
            times[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            saveTotal += measured.Save; dispatchTotal += measured.Dispatch;
        }
        var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var allocatedTotal = GC.GetTotalAllocatedBytes(true) - allocated;
        var cpuTotal = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds;
        var walTotal = decimal.Parse((await Scalar(admin, "SELECT pg_wal_lsn_diff(pg_current_wal_lsn(), '" + wal + "'::pg_lsn)::text"))!);
        var count = long.Parse((await Scalar(admin, "SELECT count(*) FROM outbox.outbox_messages WHERE processed_on_utc IS NOT NULL"))!);
        var messages = iterations * config.Batch * config.WorkBatches;
        if (count != (iterations + (long)Warmups) * config.Batch * config.WorkBatches) throw new InvalidOperationException("Wrong completed row count.");
        Array.Sort(times);
        int? retainedPreparedConnections = null;
#if COMMAND_POOL
        if (commandPool is not null) retainedPreparedConnections = commandPool.RetainedConnectionCount;
#endif
        int? databaseSessions = config.ConnectionLimit > 0
            ? int.Parse((await Scalar(admin, "SELECT count(*)::text FROM pg_stat_activity WHERE application_name IN ('outbox-tuning-producer','outbox-tuning-dispatch')"))!)
            : null;
#if COMMAND_POOL
        if (commandPool is not null) await commandPool.DisposeAsync();
#endif
        return new Result(config.Name, bytes, random, config.Batch, config.WorkBatches, sample, iterations, messages / elapsed,
            saveTotal / iterations, dispatchTotal / iterations, Percentile(times, .50), Percentile(times, .95), Percentile(times, .99),
            (double)allocatedTotal / messages, cpuTotal / messages, (double)walTotal / messages,
            Stages.ToDictionary(kv => kv.Key, kv => kv.Value.Total / kv.Value.Count), times, retainedPreparedConnections, databaseSessions);
    }

    private static double Percentile(double[] sorted, double p) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];
    private sealed class QueueCleanup(IChannel channel, string queue) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (channel.IsOpen) await channel.QueueDeleteAsync(queue);
        }
    }
    private static string Text(int size, bool random, int seed)
    {
        if (!random) return string.Concat(Enumerable.Repeat("order-product-customer-", size / 23 + 1))[..size];
        var bytes = new byte[size]; new Random(seed + 99).NextBytes(bytes);
        return Convert.ToBase64String(bytes)[..size];
    }
    internal static async Task Sql(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql); await command.ExecuteNonQueryAsync();
    }
    internal static async Task<string?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql); return (await command.ExecuteScalarAsync())?.ToString();
    }
}
