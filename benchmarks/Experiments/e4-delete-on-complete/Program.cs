// E4: delete-on-complete vs UPDATE + cleanup.
//
//   dotnet run -c Release --project benchmarks/Experiments/e4-delete-on-complete [-- options]
//
// The parent process interleaves arms (ABBA per payload) and starts one fresh child process per run, then writes
// results/report.md, results/runs.csv, results/samples.csv, results/cleanup.csv and results/environment.json.
// Options (defaults): --reps 3 --payloads 512,8192 --arms update,delete --rate 1000 --warmup 10 --seconds 45
//   --backlog 10000 --cleanup-interval 10 --retention 0 --parallelism 32 --concurrent-batches 1 --output <project>/results
// Arms: update and delete run the harness prototype store (ExperimentStore.cs); lib-mark, lib-delete and lib-inline run
// the library's NpgsqlPooledOutboxStore with AddOutboxCompletion(MarkProcessed | DeleteMessage | DeleteInline).
// Connection strings: OUTBOX_COMPARISON_CONNECTION and OUTBOX_COMPARISON_AMQP, same defaults as benchmarks/Outbox.Tuning.
using CommunityToolkit.Diagnostics;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Experiments.Shared;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace E4;

public sealed class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    /// <summary>Stopwatch timestamp at which the open-loop schedule wanted this message written (coordinated-omission safe).</summary>
    public long Due { get; set; }
    public string Text { get; set; } = "";
}

internal sealed record Sample(double Seconds, string Phase, long LiveTup, long DeadTup, long ToastDeadTup,
    long TotalBytes, long IndexBytes, long Pending, long Autovacuums);

internal sealed record CleanupCycle(double Seconds, string Phase, double Ms, long Rows);

internal sealed record RunResult(string Arm, int PayloadBytes, int Rep, int Order, int WireBytes, double Rate,
    double WindowSeconds, long ProducedInWindow, double SustainedMsgPerSec, long ProducerMaxLag,
    double WalBytesPerMsg, double P50Ms, double P95Ms, double P99Ms, double MaxMs, long LatencySamples,
    long Received, long Duplicates,
    int BacklogMessages, double DrainSeconds, double DrainMsgPerSec, double DrainWalBytesPerMsg,
    int CleanupCycles, double CleanupMsTotal, double CleanupMsMax, long CleanupRows, double CleanupMsPer1kMsgs,
    long DeadTupEnd, long DeadTupMax, double DeadTupSlopePerSec, long ToastDeadTupEnd, long TotalBytesEnd, long Autovacuums,
    Sample[] Samples, CleanupCycle[] Cleanups, string? Error = null);

internal static class Program
{
    private const int TypeId = 9404;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private static string ConnectionString => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    private static string AmqpUri => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/";

    private const string CleanupSql = """
        WITH picked AS MATERIALIZED (SELECT id FROM outbox.outbox_messages
            WHERE processed_on_utc IS NOT NULL AND processed_on_utc < clock_timestamp() - $1 LIMIT $2 FOR UPDATE SKIP LOCKED)
        DELETE FROM outbox.outbox_messages m USING picked WHERE m.id = picked.id
        """;

    private const string SampleSql = """
        SELECT s.n_live_tup, s.n_dead_tup, coalesce(t.n_dead_tup, 0), pg_total_relation_size(s.relid), pg_indexes_size(s.relid),
               (SELECT count(*) FROM outbox.outbox_messages WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL),
               s.autovacuum_count
        FROM pg_stat_user_tables s JOIN pg_class c ON c.oid = s.relid LEFT JOIN pg_stat_all_tables t ON t.relid = c.reltoastrelid
        WHERE s.schemaname = 'outbox' AND s.relname = 'outbox_messages'
        """;

    private static string[] _args = [];
    private static string Arg(string name, string fallback) => Array.IndexOf(_args, name) is var i and >= 0 ? _args[i + 1] : fallback;
    private static int IntArg(string name, int fallback) => int.Parse(Arg(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
    private static string ProjectDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    public static async Task<int> Main(string[] args)
    {
        _args = args;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Contains("--child")) return await Child();
        await Parent();
        return 0;
    }

    // ---------------------------------------------------------------- parent: schedule, fresh processes, report

    private static async Task Parent()
    {
        var reps = IntArg("--reps", 3);
        var payloads = Arg("--payloads", "512,8192").Split(',').Select(int.Parse).ToArray();
        var arms = Arg("--arms", "update,delete").Split(',');
        foreach (var arm in arms) _ = ArmCompletion(arm); // reject an unknown arm before the first run
        var output = Path.GetFullPath(Arg("--output", Path.Combine(ProjectDirectory(), "results")));
        Directory.CreateDirectory(output);
        var perRun = IntArg("--warmup", 10) + IntArg("--seconds", 45) + 15;
        Console.WriteLine($"E4: {reps} reps x {payloads.Length} payloads x {arms.Length} arms, about {reps * payloads.Length * arms.Length * perRun / 60.0:F0} min.");

        await using (var admin = AdminSource()) await PrepareDatabase(admin);
        var environment = await CollectEnvironment();
        await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(environment, Json));

        var passThrough = new[] { "--rate", "--warmup", "--seconds", "--backlog", "--cleanup-interval", "--retention", "--parallelism", "--concurrent-batches" }
            .Where(a => _args.Contains(a)).SelectMany(a => new[] { a, Arg(a, "") }).ToArray();
        var runs = new List<RunResult>();
        var order = 0;
        for (var rep = 0; rep < reps; rep++)
        for (var p = 0; p < payloads.Length; p++)
        {
            // ABBA: the arm that goes first alternates per rep and per payload.
            var ordered = (rep + p) % 2 == 0 ? arms : Enumerable.Reverse(arms).ToArray();
            foreach (var arm in ordered)
            {
                var file = Path.Combine(output, $"run-{order:D2}-{arm}-{payloads[p]}.json");
                File.Delete(file);
                var childArgs = new List<string> { "--child", "--arm", arm, "--payload", payloads[p].ToString(CultureInfo.InvariantCulture),
                    "--rep", rep.ToString(CultureInfo.InvariantCulture), "--order", order.ToString(CultureInfo.InvariantCulture), "--out", file };
                childArgs.AddRange(passThrough);
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] run {order}: arm={arm} payload={payloads[p]} rep={rep}");
                var exit = await RunChild(childArgs);
                var result = File.Exists(file) ? JsonSerializer.Deserialize<RunResult>(await File.ReadAllTextAsync(file), Json) : null;
                result ??= Failed(arm, payloads[p], rep, order, $"child exited with {exit} and wrote no result");
                runs.Add(result);
                order++;
                await WriteOutputs(output, runs, environment, arms);
            }
        }
        Console.WriteLine($"Report: {Path.Combine(output, "report.md")}");
    }

    private static RunResult Failed(string arm, int payload, int rep, int order, string error) =>
        new(arm, payload, rep, order, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [], [], error);

    private static async Task<int> RunChild(List<string> args)
    {
        var self = Environment.ProcessPath!;
        var start = new ProcessStartInfo(self) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    // ---------------------------------------------------------------- child: one arm, one payload, one fresh process

    private static async Task<int> Child()
    {
        var arm = Arg("--arm", "update");
        _ = ArmCompletion(arm);
        var payload = IntArg("--payload", 512);
        var rep = IntArg("--rep", 0);
        var order = IntArg("--order", 0);
        var outFile = Arg("--out", "run.json");
        try
        {
            var result = await Measure(arm, payload, rep, order);
            await File.WriteAllTextAsync(outFile, JsonSerializer.Serialize(result, Json));
            Console.WriteLine($"  msg/s(drain)={result.DrainMsgPerSec:F0} WAL B/msg={result.WalBytesPerMsg:F0} p95={result.P95Ms:F1} ms dead_tup(end)={result.DeadTupEnd} cleanup={result.CleanupMsTotal:F0} ms");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            await File.WriteAllTextAsync(outFile, JsonSerializer.Serialize(Failed(arm, payload, rep, order, ex.Message), Json));
            return 1;
        }
    }

    /// <summary>null for the prototype arms (update, delete); the library completion mode for the lib-* arms.</summary>
    private static OutboxCompletion? ArmCompletion(string arm) => arm switch
    {
        "update" or "delete" => null,
        "lib-mark" => OutboxCompletion.MarkProcessed,
        "lib-delete" => OutboxCompletion.DeleteMessage,
        "lib-inline" => OutboxCompletion.DeleteInline,
        _ => ThrowHelper.ThrowArgumentException<OutboxCompletion?>($"Unknown arm '{arm}': use update, delete, lib-mark, lib-delete or lib-inline."),
    };

    private static async Task<RunResult> Measure(string arm, int payloadBytes, int rep, int order)
    {
        var rate = IntArg("--rate", 1000);
        var warmup = IntArg("--warmup", 10);
        var seconds = IntArg("--seconds", 45);
        var backlog = IntArg("--backlog", 10000);
        var cleanupInterval = TimeSpan.FromSeconds(IntArg("--cleanup-interval", 10));
        var retention = TimeSpan.FromSeconds(IntArg("--retention", 0));
        var parallelism = IntArg("--parallelism", 32);
        var concurrentBatches = IntArg("--concurrent-batches", 1);

        MessageTypeHelper.Add(TypeId, typeof(Event));
        await using var admin = AdminSource();
        await PrepareDatabase(admin);
        await Sql(admin, "TRUNCATE outbox.outbox_messages");
        await Sql(admin, """
            SELECT pg_stat_reset_single_table_counters(c.oid), pg_stat_reset_single_table_counters(c.reltoastrelid)
            FROM pg_class c WHERE c.oid = 'outbox.outbox_messages'::regclass
            """);
        await Sql(admin, "CHECKPOINT"); // both arms start right after a checkpoint, so full-page writes hit them alike

        await using var producerSource = Source("e4-producer");
        var dispatchBuilder = new NpgsqlDataSourceBuilder(ConnectionString).UseOutboxDispatchSettings(concurrentBatches, OutboxDispatchConnections.Pooled);
        dispatchBuilder.ConnectionStringBuilder.ApplicationName = "e4-dispatch";
        dispatchBuilder.ConnectionStringBuilder.MaxAutoPrepare = 16;
        await using var dispatchSource = dispatchBuilder.Build();
        await using var cleanupSource = Source("e4-cleanup");
        await using var sampleSource = Source("e4-sampler");

        var serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var text = RandomText(payloadBytes);
        var wireBytes = JsonSerializer.SerializeToUtf8Bytes(new Event { OutboxMessageId = Guid.NewGuid(), Due = long.MaxValue, Text = text },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length;

        // Receiver: per-message latency against the scheduled due time, duplicates, count. The schedule is fixed once
        // the dispatcher has started.
        long t0 = 0, measureStart = long.MaxValue, measureEnd = long.MaxValue;
        var latencies = new List<double>(rate * seconds + 1024);
        var seen = new HashSet<Guid>();
        long received = 0, duplicates = 0;
        var gate = new Lock();
        await using var broker = await new ConnectionFactory { Uri = new Uri(AmqpUri) }.CreateConnectionAsync();
        await using var receiver = await broker.CreateChannelAsync();
        var queue = (await receiver.QueueDeclareAsync("e4-" + Guid.NewGuid().ToString("N"), durable: true, exclusive: false,
            autoDelete: false, arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic" })).QueueName;
        try
        {
            var consumer = new AsyncEventingBasicConsumer(receiver);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                var now = Stopwatch.GetTimestamp();
                var message = (Event)serializer.Deserialize(delivery.Body.Span, typeof(Event), serializer.Format, delivery.BasicProperties.ContentEncoding is null ? OutboxContentEncoding.None : OutboxContentEncoding.MessagePackLz4BlockArray)!;
                lock (gate)
                {
                    if (!seen.Add(message.OutboxMessageId)) { duplicates++; return Task.CompletedTask; }
                    if (message.Due >= measureStart && message.Due < measureEnd)
                        latencies.Add((now - message.Due) * 1000.0 / Stopwatch.Frequency);
                    received++;
                }
                return Task.CompletedTask;
            };
            await receiver.BasicConsumeAsync(queue, autoAck: true, consumer);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(broker,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ChannelCount = 4, ContentType = "application/json" });

            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
            services.AddSingleton<IOutboxSerializer>(serializer);
            services.AddSingleton<IOutboxPublisher>(publisher);
            if (ArmCompletion(arm) is { } completion)
            {
                // The library's store, as an application registers it: NpgsqlPooledOutboxStore on the dispatch source,
                // with the completion mode set through AddOutboxCompletion.
                services.AddOutboxCompletion(completion);
                services.AddNpgsqlOutboxServices(producerSource, OutboxWriterMode.Array, dispatchSource, OutboxDispatchConnections.Pooled);
            }
            else
            {
                services.AddSingleton<IOutboxStore>(new ExperimentStore(dispatchSource, deleteOnComplete: arm == "delete"));
                services.AddNpgsqlOutboxServices(producerSource, OutboxWriterMode.Array);
            }
            services.AddOutboxProcessorBackgroundService();
            services.Configure<OutboxOptions>(o =>
            {
                o.BatchSize = 100;
                o.PublishParallelism = parallelism;
                o.ConcurrentBatches = concurrentBatches;
            });
            await using var provider = services.BuildServiceProvider();
            var hosted = provider.GetServices<IHostedService>().ToArray();
            foreach (var service in hosted) await service.StartAsync(CancellationToken.None);
            var unitOfWork = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
            t0 = Stopwatch.GetTimestamp();
            measureStart = t0 + warmup * Stopwatch.Frequency;
            measureEnd = measureStart + seconds * Stopwatch.Frequency;

            var phase = "warmup";
            double Elapsed() => (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
            using var stop = new CancellationTokenSource();

            // Fixed-rate open-loop producer: every wake-up writes all messages that are due, in one transaction.
            long produced = 0, maxLag = 0;
            using var stopProducer = new CancellationTokenSource();
            var ticksPerMessage = Stopwatch.Frequency / (double)rate;
            var producer = Task.Run(async () =>
            {
                await DelayUntil(t0, stopProducer.Token);
                while (!stopProducer.IsCancellationRequested)
                {
                    var due = (long)((Stopwatch.GetTimestamp() - t0) / ticksPerMessage);
                    var k = Volatile.Read(ref produced);
                    maxLag = Math.Max(maxLag, due - k);
                    if (due <= k)
                    {
                        try { await Task.Delay(1, stopProducer.Token); } catch (OperationCanceledException) { break; }
                        continue;
                    }
                    var n = Math.Min(due - k, 1000);
                    await using (var unit = await unitOfWork.CreateUnitOfWorkAsync())
                    {
                        for (var i = 0L; i < n; i++)
                            unit.AddOutboxMessage(new Event { OutboxMessageId = Guid.CreateVersion7(), Due = t0 + (long)((k + i) * ticksPerMessage), Text = text });
                        await unit.CommitAsync(CancellationToken.None);
                    }
                    Volatile.Write(ref produced, k + n);
                }
            });

            // UPDATE+cleanup: the library's processed-row cleanup statement on a shortened cadence. Run in both arms (it
            // finds nothing in the delete arm), as the library's cleanup service would.
            var cleanups = new List<CleanupCycle>();
            var cleaner = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(cleanupInterval);
                try
                {
                    while (await timer.WaitForNextTickAsync(stop.Token))
                    {
                        var at = Elapsed();
                        var started = Stopwatch.GetTimestamp();
                        long rows = 0;
                        int deleted;
                        do
                        {
                            await using var command = cleanupSource.CreateCommand(CleanupSql);
                            command.Parameters.Add(new NpgsqlParameter<TimeSpan> { NpgsqlDbType = NpgsqlDbType.Interval, TypedValue = retention });
                            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = 1000 });
                            deleted = await command.ExecuteNonQueryAsync(CancellationToken.None);
                            rows += deleted;
                        } while (deleted == 1000);
                        lock (cleanups) cleanups.Add(new CleanupCycle(at, phase, Stopwatch.GetElapsedTime(started).TotalMilliseconds, rows));
                    }
                }
                catch (OperationCanceledException) { }
            });

            // 1 Hz sampler: dead tuples (heap and TOAST), size, pending backlog, autovacuum runs.
            var samples = new List<Sample>();
            async Task TakeSample()
            {
                await using var command = sampleSource.CreateCommand(SampleSql);
                await using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                    lock (samples) samples.Add(new Sample(Elapsed(), phase, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                        reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6)));
            }
            var sampler = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                try { while (await timer.WaitForNextTickAsync(stop.Token)) await TakeSample(); }
                catch (OperationCanceledException) { }
            });

            // Sustained window.
            await DelayUntil(measureStart, CancellationToken.None);
            phase = "measure";
            var statements = await PgDiagnostics.ResetStatementsAsync(admin);
            var walStart = await Lsn(admin);
            var producedStart = Volatile.Read(ref produced);
            await DelayUntil(measureEnd, CancellationToken.None);
            var walEnd = await Lsn(admin);
            var producedEnd = Volatile.Read(ref produced);
            phase = "tail";
            await stopProducer.CancelAsync();
            await producer;
            var total = Volatile.Read(ref produced);
            await WaitFor(() => Interlocked.Read(ref received) >= total, TimeSpan.FromSeconds(60), "tail");

            // Backlog drain at full speed, with the window's dead tuples and garbage still in the table.
            phase = "drain";
            var drainWalStart = await Lsn(admin);
            await using (var unit = await unitOfWork.CreateUnitOfWorkAsync())
            {
                var now = Stopwatch.GetTimestamp();
                for (var i = 0; i < backlog; i++) unit.AddOutboxMessage(new Event { OutboxMessageId = Guid.CreateVersion7(), Due = now, Text = text });
                await unit.CommitAsync(CancellationToken.None);
            }
            var drainStart = Stopwatch.GetTimestamp();
            await WaitFor(() => Interlocked.Read(ref received) >= total + backlog, TimeSpan.FromSeconds(300), "drain");
            var drainSeconds = Stopwatch.GetElapsedTime(drainStart).TotalSeconds;
            var drainWalEnd = await Lsn(admin);

            await stop.CancelAsync();
            await Task.WhenAll(cleaner, sampler);
            await TakeSample();
            foreach (var service in Enumerable.Reverse(hosted)) await service.StopAsync(CancellationToken.None);
            var outDir = Path.GetDirectoryName(Path.GetFullPath(Arg("--out", "run.json")))!;
            var run = $"{order:D2}-{arm}-{payloadBytes}";
            await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(outDir, "statements.csv"), run);
            await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(outDir, "relations.csv"), run, "outbox");

            double[] sorted;
            lock (gate) sorted = [.. latencies.Order()];
            var window = samples.Where(s => s.Phase == "measure").ToArray();
            var windowCleanups = cleanups.Where(c => c.Phase == "measure").ToArray();
            var producedInWindow = producedEnd - producedStart;
            var cleanupMs = windowCleanups.Sum(c => c.Ms);
            return new RunResult(arm, payloadBytes, rep, order, wireBytes, rate,
                seconds, producedInWindow, producedInWindow / (double)seconds, maxLag,
                (double)(walEnd - walStart) / producedInWindow,
                Percentile(sorted, .50), Percentile(sorted, .95), Percentile(sorted, .99), sorted.Length == 0 ? double.NaN : sorted[^1], sorted.Length,
                Interlocked.Read(ref received), duplicates,
                backlog, drainSeconds, backlog / drainSeconds, (double)(drainWalEnd - drainWalStart) / backlog,
                windowCleanups.Length, cleanupMs, windowCleanups.Select(c => c.Ms).DefaultIfEmpty().Max(), windowCleanups.Sum(c => c.Rows),
                cleanupMs / producedInWindow * 1000,
                window.LastOrDefault()?.DeadTup ?? 0, window.Select(s => s.DeadTup).DefaultIfEmpty().Max(), Slope(window),
                window.LastOrDefault()?.ToastDeadTup ?? 0, window.LastOrDefault()?.TotalBytes ?? 0,
                samples.Count == 0 ? 0 : samples[^1].Autovacuums,
                [.. samples], [.. cleanups]);
        }
        finally
        {
            if (receiver.IsOpen) await receiver.QueueDeleteAsync(queue);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static NpgsqlDataSource AdminSource() => Source("e4-admin");

    private static NpgsqlDataSource Source(string name)
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = name, Multiplexing = false };
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    private static async Task PrepareDatabase(NpgsqlDataSource source)
    {
        // The library's production migrations, including the pending and retention indexes (as Outbox.Tuning does).
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(source).Options))
            await context.Database.MigrateAsync();
        await using var command = source.CreateCommand(
            "INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ($1, 'E4.Event') ON CONFLICT DO NOTHING");
        command.Parameters.AddWithValue(TypeId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DelayUntil(long timestamp, CancellationToken ct)
    {
        var wait = timestamp - Stopwatch.GetTimestamp();
        if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait / (double)Stopwatch.Frequency), ct);
    }

    private static async Task WaitFor(Func<bool> condition, TimeSpan timeout, string what)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() > deadline) ThrowHelper.ThrowTimeoutException($"Not all messages arrived during {what}.");
            await Task.Delay(5);
        }
    }

    private static async Task<long> Lsn(NpgsqlDataSource source) =>
        long.Parse((await Scalar(source, "SELECT pg_wal_lsn_diff(pg_current_wal_lsn(), '0/0')::bigint::text"))!, CultureInfo.InvariantCulture);

    private static async Task Sql(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static double Percentile(double[] sorted, double p) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    /// <summary>Least-squares dead tuples per second over the window.</summary>
    private static double Slope(Sample[] s)
    {
        if (s.Length < 2) return 0;
        double mx = s.Average(x => x.Seconds), my = s.Average(x => (double)x.DeadTup);
        var den = s.Sum(x => (x.Seconds - mx) * (x.Seconds - mx));
        return den == 0 ? 0 : s.Sum(x => (x.Seconds - mx) * (x.DeadTup - my)) / den;
    }

    /// <summary>Incompressible text (seeded base64), so 8 KiB really is stored out of line in TOAST, not pglz-shrunk to ~200 B.</summary>
    private static string RandomText(int size)
    {
        var bytes = new byte[size];
        new Random(4242).NextBytes(bytes);
        return Convert.ToBase64String(bytes)[..size];
    }

    // ---------------------------------------------------------------- environment

    private static async Task<Dictionary<string, string?>> CollectEnvironment()
    {
        var env = new Dictionary<string, string?>
        {
            ["utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["cpu"] = CpuModel(),
            ["logicalCores"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
            ["hostMemoryBytes"] = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes.ToString(CultureInfo.InvariantCulture),
            ["os"] = RuntimeInformation.OSDescription,
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["npgsql"] = typeof(NpgsqlConnection).Assembly.GetName().Version?.ToString(),
            ["rabbitMqClient"] = typeof(ConnectionFactory).Assembly.GetName().Version?.ToString(),
            ["gitCommit"] = Run("git", "rev-parse HEAD"),
            ["gitUncommittedTrackedFiles"] = Run("git", "status --porcelain --untracked-files=no")?.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ToString(CultureInfo.InvariantCulture),
            ["docker"] = Run("docker", "info --format \"{{.ServerVersion}} {{.OperatingSystem}} NCPU={{.NCPU}} MemTotal={{.MemTotal}}\""),
            ["args"] = string.Join(' ', _args),
        };
        var pgPort = new NpgsqlConnectionStringBuilder(ConnectionString).Port;
        foreach (var port in new[] { pgPort, new Uri(AmqpUri).Port })
        {
            var names = Run("docker", $"ps --filter publish={port} --format {{{{.Names}}}}");
            foreach (var name in (names ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                env[$"container:{port}:{name.Trim()}"] = Run("docker", $"inspect -f \"{{{{.Config.Image}}}} NanoCpus={{{{.HostConfig.NanoCpus}}}} Memory={{{{.HostConfig.Memory}}}} CpusetCpus={{{{.HostConfig.CpusetCpus}}}} ShmSize={{{{.HostConfig.ShmSize}}}} Cmd={{{{.Config.Cmd}}}}\" {name.Trim()}");
        }
        await using var admin = AdminSource();
        env["postgres"] = await Scalar(admin, "SELECT version()");
        await using var command = admin.CreateCommand("""
            SELECT name, current_setting(name) FROM pg_settings WHERE name = ANY($1) ORDER BY name
            """);
        command.Parameters.AddWithValue(new[] { "synchronous_commit", "fsync", "full_page_writes", "wal_level", "wal_compression",
            "shared_buffers", "checkpoint_timeout", "max_wal_size", "autovacuum", "autovacuum_naptime", "autovacuum_vacuum_threshold",
            "autovacuum_vacuum_scale_factor", "autovacuum_vacuum_insert_scale_factor", "autovacuum_vacuum_cost_limit",
            "autovacuum_vacuum_cost_delay", "default_toast_compression", "track_counts" });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) env["pg:" + reader.GetString(0)] = reader.GetString(1);
        return env;
    }

    private static string? CpuModel()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim();
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim();
        }
        catch { return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"); }
    }

    private static string? Run(string file, string arguments)
    {
        try
        {
            var start = new ProcessStartInfo(file, arguments)
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = ProjectDirectory() };
            using var process = Process.Start(start)!;
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit(30_000);
            return process.ExitCode == 0 ? text.Trim() : null;
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- outputs

    private static readonly (string Name, string Unit, Func<RunResult, double> Get)[] Metrics =
    [
        ("WAL per message, sustained window (incl. cleanup)", "B/msg", r => r.WalBytesPerMsg),
        ("Latency p95, due time to receipt", "ms", r => r.P95Ms),
        ("Latency p99", "ms", r => r.P99Ms),
        ("Latency p50", "ms", r => r.P50Ms),
        ("Sustained rate achieved", "msg/s", r => r.SustainedMsgPerSec),
        ("Backlog drain throughput", "msg/s", r => r.DrainMsgPerSec),
        ("WAL per message, backlog drain (insert+dispatch)", "B/msg", r => r.DrainWalBytesPerMsg),
        ("n_dead_tup at window end", "tuples", r => r.DeadTupEnd),
        ("n_dead_tup max in window", "tuples", r => r.DeadTupMax),
        ("n_dead_tup trend (least squares)", "tuples/s", r => r.DeadTupSlopePerSec),
        ("TOAST n_dead_tup at window end", "tuples", r => r.ToastDeadTupEnd),
        ("Table+TOAST+index size at window end", "bytes", r => r.TotalBytesEnd),
        ("Cleanup time in window, total", "ms", r => r.CleanupMsTotal),
        ("Cleanup time per 1k messages", "ms", r => r.CleanupMsPer1kMsgs),
        ("Cleanup cycle, slowest", "ms", r => r.CleanupMsMax),
        ("Autovacuum runs during the run", "runs", r => r.Autovacuums),
    ];

    private static async Task WriteOutputs(string output, List<RunResult> runs, Dictionary<string, string?> environment, string[] arms)
    {
        static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.###", CultureInfo.InvariantCulture);
        var csv = new StringBuilder("order,rep,arm,payload_bytes,wire_bytes,rate,window_s,produced_in_window,sustained_msg_s,producer_max_lag," +
            "wal_b_per_msg,p50_ms,p95_ms,p99_ms,max_ms,latency_samples,received,duplicates,backlog,drain_s,drain_msg_s,drain_wal_b_per_msg," +
            "cleanup_cycles,cleanup_ms_total,cleanup_ms_max,cleanup_rows,cleanup_ms_per_1k,dead_tup_end,dead_tup_max,dead_tup_slope_s," +
            "toast_dead_tup_end,total_bytes_end,autovacuums,error\n");
        foreach (var r in runs)
            csv.AppendLine(string.Join(',', r.Order, r.Rep, r.Arm, r.PayloadBytes, r.WireBytes, F(r.Rate), F(r.WindowSeconds), r.ProducedInWindow,
                F(r.SustainedMsgPerSec), r.ProducerMaxLag, F(r.WalBytesPerMsg), F(r.P50Ms), F(r.P95Ms), F(r.P99Ms), F(r.MaxMs), r.LatencySamples,
                r.Received, r.Duplicates, r.BacklogMessages, F(r.DrainSeconds), F(r.DrainMsgPerSec), F(r.DrainWalBytesPerMsg), r.CleanupCycles,
                F(r.CleanupMsTotal), F(r.CleanupMsMax), r.CleanupRows, F(r.CleanupMsPer1kMsgs), r.DeadTupEnd, r.DeadTupMax, F(r.DeadTupSlopePerSec),
                r.ToastDeadTupEnd, r.TotalBytesEnd, r.Autovacuums, Quote(r.Error)));
        await File.WriteAllTextAsync(Path.Combine(output, "runs.csv"), csv.ToString());

        var samples = new StringBuilder("order,arm,payload_bytes,rep,seconds,phase,live_tup,dead_tup,toast_dead_tup,total_bytes,index_bytes,pending,autovacuums\n");
        foreach (var r in runs)
        foreach (var s in r.Samples)
            samples.AppendLine(string.Join(',', r.Order, r.Arm, r.PayloadBytes, r.Rep, F(s.Seconds), s.Phase, s.LiveTup, s.DeadTup, s.ToastDeadTup,
                s.TotalBytes, s.IndexBytes, s.Pending, s.Autovacuums));
        await File.WriteAllTextAsync(Path.Combine(output, "samples.csv"), samples.ToString());

        var cleanup = new StringBuilder("order,arm,payload_bytes,rep,seconds,phase,ms,rows\n");
        foreach (var r in runs)
        foreach (var c in r.Cleanups)
            cleanup.AppendLine(string.Join(',', r.Order, r.Arm, r.PayloadBytes, r.Rep, F(c.Seconds), c.Phase, F(c.Ms), c.Rows));
        await File.WriteAllTextAsync(Path.Combine(output, "cleanup.csv"), cleanup.ToString());

        var md = new StringBuilder();
        md.AppendLine("# E4: delete-on-complete vs UPDATE + cleanup").AppendLine();
        md.AppendLine("Arms `update` and `delete` run the same harness store (ExperimentStore.cs) and differ only in the completion statement: `update` sets processed_on_utc and a cleanup loop deletes processed rows; `delete` deletes the row on completion. Arms `lib-mark`, `lib-delete` and `lib-inline` run the library's NpgsqlPooledOutboxStore with AddOutboxCompletion(MarkProcessed), (DeleteMessage) and (DeleteInline). The cleanup loop runs in every arm and finds nothing where rows are deleted on completion.").AppendLine();
        var reference = arms[0];
        md.AppendLine($"Each cell is min / **median** / max over fresh processes; the per-process values (sorted) follow the table. Ratio = arm median / {reference} median ({reference} is the first arm in --arms).").AppendLine();
        md.AppendLine("## Environment").AppendLine().AppendLine("| Item | Value |").AppendLine("|---|---|");
        foreach (var (key, value) in environment) md.AppendLine($"| {key} | {(value ?? "n/a").Replace("|", "\\|").Replace("\n", " ")} |");
        md.AppendLine();
        var ok = runs.Where(r => r.Error is null).ToList();
        foreach (var payload in ok.Select(r => r.PayloadBytes).Distinct().Order())
        {
            var byArm = arms.Select(a => (Arm: a, Runs: ok.Where(r => r.PayloadBytes == payload && r.Arm == a).ToList())).Where(x => x.Runs.Count > 0).ToList();
            var wire = ok.First(r => r.PayloadBytes == payload).WireBytes;
            md.AppendLine($"## {payload} B text ({wire} B JSON per message), {string.Join(", ", byArm.Select(x => $"{x.Arm} n={x.Runs.Count}"))}").AppendLine();
            var others = byArm.Where(x => x.Arm != reference).ToList();
            var refRuns = byArm.Where(x => x.Arm == reference).SelectMany(x => x.Runs).ToList();
            md.AppendLine($"| Metric | Unit | {string.Join(" | ", byArm.Select(x => $"{x.Arm} (min / median / max)"))} |{string.Concat(others.Select(x => $" {x.Arm} / {reference} |"))}");
            md.AppendLine($"|---|---|{string.Concat(byArm.Select(_ => "---|"))}{string.Concat(others.Select(_ => "---:|"))}");
            var values = new StringBuilder();
            foreach (var (name, unit, get) in Metrics)
            {
                var sorted = byArm.Select(x => x.Runs.Select(get).Order().ToArray()).ToList();
                var refValues = refRuns.Select(get).Order().ToArray();
                var ratios = others.Select(x =>
                {
                    var v = x.Runs.Select(get).Order().ToArray();
                    return refValues.Length > 0 && v.Length > 0 && Median(refValues) != 0 ? F(Median(v) / Median(refValues)) : "";
                });
                md.AppendLine($"| {name} | {unit} | {string.Join(" | ", sorted.Select(Summary))} |{string.Concat(ratios.Select(r => $" {r} |"))}");
                values.AppendLine($"- {name} ({unit}): {string.Join("; ", byArm.Select((x, i) => $"{x.Arm} {string.Join(", ", sorted[i].Select(F))}"))}");
            }
            md.AppendLine().AppendLine("Per-process values:").AppendLine().Append(values).AppendLine();
            md.AppendLine("n_dead_tup during the window (median across processes, by second since producer start):").AppendLine();
            md.AppendLine($"| s | {string.Join(" | ", byArm.Select(x => x.Arm))} |").AppendLine($"|---:|{string.Concat(byArm.Select(_ => "---:|"))}");
            foreach (var second in byArm.SelectMany(x => x.Runs).SelectMany(r => r.Samples).Where(s => s.Phase == "measure").Select(s => (int)Math.Round(s.Seconds)).Distinct().Order().Where(s => s % 5 == 0))
            {
                string At(List<RunResult> arm) => arm.Count == 0 ? "" : F(Median([.. arm.Select(r => r.Samples.Where(s => (int)Math.Round(s.Seconds) == second).Select(s => (double)s.DeadTup).DefaultIfEmpty(double.NaN).First()).Where(v => !double.IsNaN(v)).Order()]));
                md.AppendLine($"| {second} | {string.Join(" | ", byArm.Select(x => At(x.Runs)))} |");
            }
            md.AppendLine();
        }
        var failed = runs.Where(r => r.Error is not null).ToList();
        if (failed.Count > 0)
        {
            md.AppendLine("## Failed runs").AppendLine();
            foreach (var r in failed) md.AppendLine($"- order {r.Order}, {r.Arm}, {r.PayloadBytes} B, rep {r.Rep}: {r.Error}");
            md.AppendLine();
        }
        var lagging = ok.Where(r => r.ProducerMaxLag > r.Rate).ToList();
        if (lagging.Count > 0)
            md.AppendLine($"Warning: in {lagging.Count} run(s) the producer fell more than 1 s behind schedule (producer_max_lag in runs.csv); latency there includes producer delay by design (due-time stamping).").AppendLine();
        if (ok.Any(r => r.Duplicates > 0)) md.AppendLine("Warning: duplicates were received (see runs.csv).").AppendLine();
        md.AppendLine("## Method and limits").AppendLine();
        md.AppendLine("""
            - Per run: TRUNCATE, reset table stats, CHECKPOINT, then a fixed-rate open-loop producer (Array writer, all due messages per wake-up in one transaction) for warm-up + window; the library's OutboxBackgroundService dispatches through RabbitMqOutboxPublisher (persistent, confirmed, durable classic queue) to an in-process consumer.
            - Latency = receipt time minus the message's scheduled due time (coordinated-omission safe); only messages due inside the window count.
            - WAL per message = pg_current_wal_lsn delta over the window / messages produced in the window. It is server-wide WAL: producer inserts, completion, cleanup and any autovacuum.
            - Backlog drain: after the window, one transaction inserts the backlog; throughput = backlog / (commit to last receipt). The window's dead tuples are still in the table.
            - Cleanup = the library's processed-row DELETE (batches of 1000, MATERIALIZED + SKIP LOCKED) with `processed_on_utc < clock_timestamp() - retention`, on a shortened cadence. The library default runs every 300 s with 7 d retention; this run shortens both (see args) so cleanup actually works inside the window.
            - Shortened from the spec's 1 h to the window in args to fit the ~15 min budget; autovacuum (naptime 60 s by default) may run zero or one time per run, so this measures the short-term trend, not steady-state bloat. The 128 KiB payload from the spec is not run by default (pass --payloads 512,8192,131072).
            - Payload text is seeded random base64 (incompressible), so 8 KiB values are TOASTed out of line rather than pglz-compressed.
            - The prototype store (update, delete) has no command pooling and copies payloads to byte[], so its absolute msg/s is below the library store's: compare update with delete, and the lib-* arms with each other. lib-inline deletes rows whose stored payload is at most 2,000 bytes and marks larger ones, which the cleanup loop then deletes.
            - One host shared by client, PostgreSQL and RabbitMQ.
            - statements.csv and relations.csv are written per run (run = order-arm-payload): pg_stat_statements is reset at the start of the window (covers window, tail and drain); pgstatindex/pgstattuple relations are read at run end.
            """);
        await File.WriteAllTextAsync(Path.Combine(output, "report.md"), md.ToString());
    }

    private static string Quote(string? s) => s is null ? "" : "\"" + s.Replace("\"", "\"\"").Replace('\n', ' ') + "\"";
    private static double Median(double[] sorted) => sorted.Length == 0 ? double.NaN
        : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    private static string Summary(double[] sorted) => sorted.Length == 0 ? "" :
        string.Create(CultureInfo.InvariantCulture, $"{sorted[0]:0.##} / **{Median(sorted):0.##}** / {sorted[^1]:0.##}");
}
