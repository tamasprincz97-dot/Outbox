using CommunityToolkit.Diagnostics;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Experiments.Shared;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace Outbox.E6;

public sealed class Event : IOutboxEvent
{
    public Guid OutboxMessageId { get; set; }
    public int Seq { get; set; }
    /// <summary>Stopwatch ticks of the message's creation: its scheduled send time (open loop) or the moment it was added (closed loop).</summary>
    public long CreatedTicks { get; set; }
    public string Text { get; set; } = "";
}

internal sealed record Pct(double P50, double P99, double P999, double Max, double Mean);

internal sealed record ChildSummary(string Arm, string Mode, int Round, int Order, double TargetRate, double OfferedRate, double ReceivedRate,
    double CommitRate, long Measured, long Missing, long Duplicates, long Corrupted, long Failures, string? FirstError,
    double SchedulerMaxLagMs, double DrainSeconds, bool HitMessageCap,
    Pct? E2e, Pct? FromStart, Pct? Commit, Pct? Dispatch, Pct? Group, long[] Histogram);

internal static class Program
{
    private const int TypeId = 9106;
    // Dispatch shape of the Tuning "group-array-overlap" finalist: array writer, batch 100, 32 publishes in flight, 4 overlapping batches.
    private const int Batch = 100, Parallelism = 32, ConcurrentBatches = 4, Channels = 4, GroupTransactions = 4;
    /// <summary>Upper edges in ms of the latency histogram; the last bucket is open.</summary>
    private static readonly double[] Edges = [0.5, 1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static string ConnectionString => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ??
        "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare";
    private static string AmqpUri => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@127.0.0.1:55672/";
    private static double Freq => Stopwatch.Frequency;

    private static string[] _args = [];
    private static string Arg(string name, string fallback) => Array.IndexOf(_args, name) is var i and >= 0 && i + 1 < _args.Length ? _args[i + 1] : fallback;
    private static double Num(string name, double fallback) => double.Parse(Arg(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

    public static async Task<int> Main(string[] args)
    {
        _args = args;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        MessageTypeHelper.Add(TypeId, typeof(Event));
        var child = Arg("--child", "");
        if (child.Length > 0)
        {
            var summary = await RunChild(child);
            await File.WriteAllTextAsync(Arg("--out", "summary.json"), JsonSerializer.Serialize(summary, Json));
            return summary.Failures == 0 && summary.Missing == 0 && summary.Duplicates == 0 && summary.Corrupted == 0 ? 0 : 2;
        }
        return await Orchestrate();
    }

    // ---------------------------------------------------------------- orchestrator

    private static async Task<int> Orchestrate()
    {
        var rounds = (int)Num("--rounds", 3);
        var rates = Arg("--rates", "50,90,110").Split(',').Select(int.Parse).ToArray();
        var results = Path.GetFullPath(Arg("--results", Path.Combine(ProjectDir(), "results")));
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var runDir = Path.Combine(results, stamp);
        Directory.CreateDirectory(Path.Combine(runDir, "raw"));
        var wall = Stopwatch.StartNew();

        var admin = new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 1, ApplicationName = "e6-observer" };
        await using var adminSource = NpgsqlDataSource.Create(admin.ConnectionString);
        var environment = await Prepare(adminSource);
        await File.WriteAllTextAsync(Path.Combine(runDir, "environment.json"), JsonSerializer.Serialize(environment, Json));
        Console.WriteLine(JsonSerializer.Serialize(environment, Json));

        var all = new List<ChildSummary>();
        var order = 0;
        // 1) capacity: saturating closed-loop single-message producers, one fresh process each
        for (var r = 1; r <= rounds; r++) all.Add(await Spawn("capacity", "capacity", r, ++order, 0, runDir));
        var capacity = Median(all.Select(s => s.ReceivedRate).ToArray());
        Console.WriteLine($"Measured capacity (median of {rounds}): {capacity:F0} msg/s");

        // 2) arms, interleaved: every round runs each arm once in a seeded random order, each in a fresh process
        var arms = new List<(string Arm, string Mode, double Rate)> { ("closed-group", "closed", 0) };
        arms.AddRange(rates.Select(p => ($"open-{p}", "open", capacity * p / 100.0)));
        var shuffle = new Random(6);
        for (var r = 1; r <= rounds; r++)
            foreach (var (arm, mode, rate) in arms.OrderBy(_ => shuffle.Next()))
                all.Add(await Spawn(arm, mode, r, ++order, rate, runDir));

        await WriteReport(runDir, environment, all, capacity, wall.Elapsed);
        Console.WriteLine($"Done in {wall.Elapsed.TotalMinutes:F1} min: {Path.Combine(runDir, "results.md")}");
        return all.Any(s => s.Failures + s.Missing + s.Duplicates + s.Corrupted > 0) ? 2 : 0;
    }

    private static async Task<ChildSummary> Spawn(string arm, string mode, int round, int order, double rate, string runDir)
    {
        var name = $"{order:D2}-{arm}-r{round}";
        var output = Path.Combine(runDir, "raw", name + ".json");
        var exe = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var a in _args) psi.ArgumentList.Add(a);
        foreach (var a in new[] { "--child", mode, "--arm", arm, "--round", round.ToString(CultureInfo.InvariantCulture),
                     "--order", order.ToString(CultureInfo.InvariantCulture), "--rate", rate.ToString("R", CultureInfo.InvariantCulture),
                     "--out", output, "--raw", Path.Combine(runDir, "raw", name) })
            psi.ArgumentList.Add(a);
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {name} target={rate:F0} msg/s");
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(true); ThrowHelper.ThrowTimeoutException($"{name} did not finish in 5 minutes."); }
        await File.WriteAllTextAsync(Path.Combine(runDir, "raw", name + ".log"), await stdout + await stderr);
        if (!File.Exists(output)) ThrowHelper.ThrowInvalidOperationException($"{name} exited with {process.ExitCode} and no summary:\n{await stderr}");
        var summary = JsonSerializer.Deserialize<ChildSummary>(await File.ReadAllTextAsync(output), Json)!;
        Console.WriteLine($"    offered={summary.OfferedRate:F0} received={summary.ReceivedRate:F0} e2e p50={summary.E2e?.P50:F2} p99={summary.E2e?.P99:F2} p99.9={summary.E2e?.P999:F2} ms" +
                          (process.ExitCode != 0 ? $"  INVALID (missing={summary.Missing} dup={summary.Duplicates} failures={summary.Failures} {summary.FirstError})" : ""));
        return summary;
    }

    private static async Task<Dictionary<string, object?>> Prepare(NpgsqlDataSource source)
    {
        var settings = new Dictionary<string, string>();
        await using (var command = source.CreateCommand("""
            SELECT name, setting || COALESCE(unit, '') FROM pg_settings WHERE name = ANY(ARRAY['synchronous_commit','fsync','full_page_writes',
              'wal_level','commit_delay','shared_buffers','max_connections','max_wal_size','checkpoint_timeout','wal_sync_method'])
            """))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) settings[reader.GetString(0)] = reader.GetString(1);
        if (settings["synchronous_commit"] != "on" || settings["fsync"] != "on")
            ThrowHelper.ThrowInvalidOperationException("E6 requires synchronous_commit=on and fsync=on for durable producer saves.");

        // Same schema path as benchmarks/Outbox.Tuning/TuningDatabase.cs: the library's own migrations.
        await using (var context = new OutboxDbContext(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(source).Options))
            await context.Database.MigrateAsync();
        await using (var command = source.CreateCommand("INSERT INTO outbox.outbox_message_types(id, assembly_qualified_type_name) VALUES ($1, 'Outbox.E6.Event') ON CONFLICT DO NOTHING"))
        {
            command.Parameters.AddWithValue(TypeId);
            await command.ExecuteNonQueryAsync();
        }

        string? rabbit = null;
        try
        {
            await using var broker = await new ConnectionFactory { Uri = new Uri(AmqpUri) }.CreateConnectionAsync();
            rabbit = broker.ServerProperties?.TryGetValue("version", out var v) == true && v is byte[] b ? Encoding.UTF8.GetString(b) : null;
        }
        catch (Exception ex) { rabbit = "unreachable: " + ex.Message; }

        return new Dictionary<string, object?>
        {
            ["utc"] = DateTimeOffset.UtcNow,
            ["cpu"] = CpuModel(),
            ["logicalCores"] = Environment.ProcessorCount,
            ["os"] = RuntimeInformation.OSDescription,
            ["runtime"] = Environment.Version.ToString(),
            ["serverGc"] = GCSettings.IsServerGC,
            ["concurrentGc"] = GCSettings.LatencyMode.ToString(),
            ["postgres"] = await Scalar(source, "SELECT version()"),
            ["pgSettings"] = settings,
            ["rabbitmq"] = rabbit,
            ["docker"] = Shell("docker", "info --format \"{{.ServerVersion}} | {{.OperatingSystem}} | NCPU={{.NCPU}} | MemTotal={{.MemTotal}}\""),
            ["dockerContainers"] = Shell("docker", "ps --format \"{{.Names}} {{.Image}} {{.Ports}}\""),
            ["dockerContainerLimits"] = Shell("docker", "inspect --format \"{{.Name}} NanoCpus={{.HostConfig.NanoCpus}} Memory={{.HostConfig.Memory}}\" outbox-tuning-pg outbox-tuning-rabbit"),
            ["gitCommit"] = Shell("git", "rev-parse HEAD"),
            ["gitDirtyFiles"] = Shell("git", "status --porcelain")?.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length,
            ["dispatch"] = new { Writer = "Array", Batch, Parallelism, ConcurrentBatches, Channels, Worker = "OutboxBackgroundService (commit signal + 5 s poll)" },
            ["args"] = string.Join(' ', _args),
        };
    }

    private static string CpuModel()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim() ?? "?";
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim() ?? "?";
        }
        catch { return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "?"; }
    }

    private static string? Shell(string file, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return text.Trim();
        }
        catch (Exception ex) { return "unavailable: " + ex.Message; }
    }

    // ---------------------------------------------------------------- child process: one arm, one run

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);

    private static async Task<ChildSummary> RunChild(string mode)
    {
        if (OperatingSystem.IsWindows()) timeBeginPeriod(1); // Task.Delay(1) is otherwise ~15.6 ms, which would make the open-loop pacer bursty
        var warmup = Num("--warmup", 5);
        var duration = mode == "capacity" ? Num("--capacity-seconds", 15) : Num("--duration", 30);
        var concurrency = (int)Num("--concurrency", 64);
        var payload = (int)Num("--payload", 512);
        var maxMessages = (int)Num("--max-messages", 3_000_000);
        var drainTimeout = TimeSpan.FromSeconds(Num("--drain-timeout", 60));
        var rate = Num("--rate", 0);
        var arm = Arg("--arm", mode);
        var cap = mode == "open" ? (int)Math.Ceiling(rate * (warmup + duration)) + 1 : maxMessages;

        await using var admin = NpgsqlDataSource.Create(ConnectionString);
        await Sql(admin, "TRUNCATE outbox.outbox_messages");

        var producerBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
        producerBuilder.ConnectionStringBuilder.ApplicationName = "e6-producer";
        producerBuilder.ConnectionStringBuilder.MaxPoolSize = concurrency;
        await using var producerSource = producerBuilder.Build();
        var dispatchBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
        dispatchBuilder.ConnectionStringBuilder.ApplicationName = "e6-dispatch";
        await using var dispatchSource = dispatchBuilder.Build();
        IOutboxSerializer serializer = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        // Per-message timestamps (Stopwatch ticks), indexed by sequence number. Producer and consumer share one clock.
        var created = new long[cap];   // scheduled (open) or added (closed) time
        var started = new long[cap];   // producer got a connection slot and began the transaction
        var committed = new long[cap]; // commit returned
        var received = new long[cap];  // consumer callback entered
        var stamped = new long[cap];   // CreatedTicks as read back from the delivered payload
        long receivedCount = 0, duplicates = 0, unexpected = 0, failures = 0;
        string? firstError = null;
        var groupReceipts = new SemaphoreSlim(0);

        await using var broker = await new ConnectionFactory { Uri = new Uri(AmqpUri) }.CreateConnectionAsync();
        await using var receiver = await broker.CreateChannelAsync();
        var queue = (await receiver.QueueDeclareAsync("e6-" + Guid.NewGuid().ToString("N"), durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic" })).QueueName;
        var consumer = new AsyncEventingBasicConsumer(receiver);
        consumer.ReceivedAsync += (_, delivery) =>
        {
            var now = Stopwatch.GetTimestamp();
            var message = (Event)serializer.DeserializeMemory(delivery.Body, typeof(Event), serializer.Format, delivery.BasicProperties.ContentEncoding is null ? OutboxContentEncoding.None : OutboxContentEncoding.MessagePackLz4BlockArray)!;
            if ((uint)message.Seq >= (uint)cap) Interlocked.Increment(ref unexpected);
            else if (Interlocked.CompareExchange(ref received[message.Seq], now, 0) != 0) Interlocked.Increment(ref duplicates);
            else
            {
                stamped[message.Seq] = message.CreatedTicks;
                Interlocked.Increment(ref receivedCount);
                if (mode == "closed") groupReceipts.Release();
            }
            return Task.CompletedTask;
        };
        // autoAck keeps the single consumer cheap so it is not the bottleneck being measured.
        await receiver.BasicConsumeAsync(queue, autoAck: true, consumer);

        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(broker,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ChannelCount = Channels, ContentType = "application/json" });
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(serializer);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddNpgsqlOutboxServices(producerSource, dispatchDataSource: dispatchSource, writerMode: OutboxWriterMode.Array);
        services.AddOutboxCompletion(OutboxCompletion.MarkProcessed); // MarkProcessed was the default when this ran; pinned so reruns measure the same.
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.BatchSize = Batch; o.PublishParallelism = Parallelism; o.ConcurrentBatches = ConcurrentBatches;
        });
        await using var provider = services.BuildServiceProvider();
        var producer = provider.GetRequiredService<IOutboxUnitOfWorkProvider>();
        var hosted = provider.GetServices<IHostedService>().ToArray();
        foreach (var service in hosted) await service.StartAsync(CancellationToken.None);

        var text = string.Concat(Enumerable.Repeat("order-product-customer-", payload / 23 + 1))[..payload];
        var gate = new SemaphoreSlim(concurrency);

        async Task Send(int seq)
        {
            await gate.WaitAsync();
            try
            {
                started[seq] = Stopwatch.GetTimestamp();
                await using var unit = await producer.CreateUnitOfWorkAsync();
                unit.AddOutboxMessage(new Event { OutboxMessageId = Guid.CreateVersion7(), Seq = seq, CreatedTicks = created[seq], Text = text });
                await unit.CommitAsync();
                committed[seq] = Stopwatch.GetTimestamp();
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failures);
                Interlocked.CompareExchange(ref firstError, ex.GetType().Name + ": " + ex.Message, null);
            }
            finally { gate.Release(); }
        }

        // Warm-up is part of the same continuous load, so the counters cover warm-up plus the measured window.
        var statements = await PgDiagnostics.ResetStatementsAsync(admin);
        var t0 = Stopwatch.GetTimestamp() + (long)(Freq / 10);
        var measureStart = t0 + (long)(warmup * Freq);
        var measureEnd = measureStart + (long)(duration * Freq);
        var produced = 0;
        var maxLag = 0L;
        var groupLatencies = new List<double>();

        if (mode == "open")
        {
            // Constant-rate schedule; each message's latency counts from its scheduled time, so producer queueing is included.
            var interval = Freq / rate;
            var sends = new List<Task>(cap);
            await Task.Run(async () =>
            {
                for (var i = 0; i < cap - 1; i++)
                {
                    var due = t0 + (long)(i * interval);
                    while (Stopwatch.GetTimestamp() is var now && now < due)
                        if (due - now > Freq / 500) await Task.Delay(1); else Thread.Yield();
                    maxLag = Math.Max(maxLag, Stopwatch.GetTimestamp() - due);
                    created[i] = due;
                    var seq = i;
                    sends.Add(Task.Run(() => Send(seq)));
                    produced = i + 1;
                }
            });
            await Task.WhenAll(sends);
        }
        else if (mode == "capacity")
        {
            // Saturating closed loop with the same producer shape and concurrency limit as the open-loop arms.
            var next = -1;
            await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
            {
                while (Stopwatch.GetTimestamp() < measureEnd && Interlocked.Increment(ref next) is var seq && seq < cap)
                {
                    created[seq] = Stopwatch.GetTimestamp();
                    await Send(seq);
                }
            })));
            produced = Math.Min(next + 1, cap);
        }
        else if (mode == "closed")
        {
            // The Tuning harness's closed-loop group: 4 sequential producer transactions of 100 messages, then wait for all 400 receipts.
            var seq = 0;
            while (Stopwatch.GetTimestamp() is var groupStart && groupStart < measureEnd && seq + Batch * GroupTransactions <= cap)
            {
                for (var g = 0; g < GroupTransactions; g++)
                {
                    var first = seq;
                    try
                    {
                        await using var unit = await producer.CreateUnitOfWorkAsync();
                        for (var b = 0; b < Batch; b++, seq++)
                        {
                            created[seq] = started[seq] = Stopwatch.GetTimestamp();
                            unit.AddOutboxMessage(new Event { OutboxMessageId = Guid.CreateVersion7(), Seq = seq, CreatedTicks = created[seq], Text = text });
                        }
                        await unit.CommitAsync();
                        var done = Stopwatch.GetTimestamp();
                        for (var k = first; k < seq; k++) committed[k] = done;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failures);
                        firstError ??= ex.GetType().Name + ": " + ex.Message;
                    }
                }
                produced = seq;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { for (var k = 0; k < Batch * GroupTransactions; k++) await groupReceipts.WaitAsync(deadline.Token); }
                catch (OperationCanceledException) { firstError ??= "closed-loop group receipt timeout"; break; }
                if (groupStart >= measureStart) groupLatencies.Add((Stopwatch.GetTimestamp() - groupStart) * 1000 / Freq);
            }
        }
        else ThrowHelper.ThrowArgumentException("Unknown mode " + mode);

        var drain = Stopwatch.StartNew();
        if (mode != "capacity")
            while (Interlocked.Read(ref receivedCount) < produced - failures && drain.Elapsed < drainTimeout) await Task.Delay(5);
        var drainSeconds = drain.Elapsed.TotalSeconds;

        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            foreach (var service in hosted) { try { await service.StopAsync(stop.Token); } catch (OperationCanceledException) { } }
        await receiver.QueueDeleteAsync(queue);
        var rawPath = Path.GetFullPath(Arg("--raw", "raw"));
        var diagnosticsDir = Path.GetDirectoryName(rawPath)!;
        await PgDiagnostics.DumpStatementsAsync(admin, statements, Path.Combine(diagnosticsDir, "statements.csv"), Path.GetFileName(rawPath));
        await PgDiagnostics.DumpRelationsAsync(admin, Path.Combine(diagnosticsDir, "relations.csv"), Path.GetFileName(rawPath), "outbox");

        // ------------------------------------------------ statistics over the measurement window
        double Ms(long ticks) => ticks * 1000 / Freq;
        var measured = Enumerable.Range(0, produced).Where(i => created[i] >= measureStart && created[i] < measureEnd).ToArray();
        long missing = 0, corrupted = 0;
        var e2e = new List<double>(measured.Length); var fromStart = new List<double>(measured.Length);
        var commit = new List<double>(measured.Length); var dispatch = new List<double>(measured.Length);
        var histogram = new long[Edges.Length + 1];
        var csv = new StringBuilder("seq,created_us,started_us,committed_us,received_us,e2e_ms\n");
        double Us(long t) => t == 0 ? double.NaN : (t - measureStart) * 1e6 / Freq;
        foreach (var i in measured)
        {
            if (committed[i] == 0) continue; // failed save: counted in failures
            if (received[i] == 0) { missing++; continue; }
            if (stamped[i] != created[i]) corrupted++;
            var latency = Ms(received[i] - stamped[i]); // receive minus the created time carried in the payload
            e2e.Add(latency); fromStart.Add(Ms(received[i] - started[i]));
            commit.Add(Ms(committed[i] - created[i])); dispatch.Add(Ms(received[i] - committed[i]));
            var bucket = Array.FindIndex(Edges, e => latency <= e);
            histogram[bucket < 0 ? Edges.Length : bucket]++;
            if (mode != "capacity")
                csv.Append(CultureInfo.InvariantCulture, $"{i},{Us(created[i]):F1},{Us(started[i]):F1},{Us(committed[i]):F1},{Us(received[i]):F1},{latency:F3}\n");
        }
        if (mode != "capacity") await File.WriteAllTextAsync(Arg("--raw", "raw") + ".csv", csv.ToString());
        if (groupLatencies.Count > 0)
            await File.WriteAllLinesAsync(Arg("--raw", "raw") + "-groups.csv", ["group_ms", .. groupLatencies.Select(g => g.ToString("F3", CultureInfo.InvariantCulture))]);

        var inWindowReceived = received.Count(t => t >= measureStart && t < measureEnd);
        var inWindowCommitted = committed.Count(t => t >= measureStart && t < measureEnd);
        return new ChildSummary(arm, mode, (int)Num("--round", 0), (int)Num("--order", 0), rate, measured.Length / duration,
            inWindowReceived / duration, inWindowCommitted / duration, measured.Length,
            mode == "capacity" ? 0 : missing, Interlocked.Read(ref duplicates) + Interlocked.Read(ref unexpected), corrupted, failures, firstError,
            Ms(maxLag), drainSeconds, produced >= cap,
            Stats(e2e), Stats(fromStart), Stats(commit), Stats(dispatch), Stats(groupLatencies), histogram);
    }

    // ---------------------------------------------------------------- statistics and report

    private static Pct? Stats(List<double> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.ToArray(); Array.Sort(sorted);
        return new Pct(Percentile(sorted, .50), Percentile(sorted, .99), Percentile(sorted, .999), sorted[^1], sorted.Average());
    }

    /// <summary>Nearest-rank percentile, as in benchmarks/Outbox.Tuning.</summary>
    private static double Percentile(double[] sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static double Median(double[] values) { var s = values.Order().ToArray(); return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2; }

    private static string Spread(IEnumerable<double?> values, string format = "F2")
    {
        var v = values.Where(x => x.HasValue).Select(x => x!.Value).ToArray();
        return v.Length == 0 ? "–" : $"{v.Min().ToString(format, CultureInfo.InvariantCulture)} / {Median(v).ToString(format, CultureInfo.InvariantCulture)} / {v.Max().ToString(format, CultureInfo.InvariantCulture)}";
    }

    private static async Task WriteReport(string runDir, Dictionary<string, object?> environment, List<ChildSummary> all, double capacity, TimeSpan wall)
    {
        var md = new StringBuilder();
        md.AppendLine("# E6: per-message end-to-end latency, open-loop producer").AppendLine();
        md.AppendLine("## Environment").AppendLine();
        md.AppendLine("| Item | Value |").AppendLine("|---|---|");
        foreach (var (key, value) in environment)
            md.AppendLine($"| {key} | {(value is string s ? s : JsonSerializer.Serialize(value)).Replace("|", "\\|").Replace("\n", "<br>")} |");
        md.AppendLine().AppendLine($"Wall time {wall.TotalMinutes:F1} min. Measured capacity (median of the capacity processes' receive rate): **{capacity:F0} msg/s**.").AppendLine();

        var arms = all.GroupBy(s => s.Arm).ToArray();
        md.AppendLine("## End-to-end latency, receive minus created (ms)").AppendLine();
        md.AppendLine("Each cell is min / median / max across fresh processes. Open-loop `created` is the scheduled send time; closed-loop `created` is when the message was added to its transaction.").AppendLine();
        md.AppendLine("| Arm | n | offered msg/s | received msg/s | p50 | p99 | p99.9 | max | invalid runs |").AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var g in arms)
            md.AppendLine($"| {g.Key} | {g.Count()} | {Spread(g.Select(s => (double?)s.OfferedRate), "F0")} | {Spread(g.Select(s => (double?)s.ReceivedRate), "F0")} | " +
                          $"{Spread(g.Select(s => s.E2e?.P50))} | {Spread(g.Select(s => s.E2e?.P99))} | {Spread(g.Select(s => s.E2e?.P999))} | {Spread(g.Select(s => s.E2e?.Max))} | " +
                          $"{g.Count(s => s.Mode != "capacity" && s.Failures + s.Missing + s.Duplicates + s.Corrupted > 0)} |");

        md.AppendLine().AppendLine("## Coordinated omission and stage split (median across processes, ms)").AppendLine();
        md.AppendLine("`from txn start` drops the time a message waited for a producer slot, which is what a closed-loop measurement sees. `commit` is created to commit returned; `dispatch` is commit returned to receipt.").AppendLine();
        md.AppendLine("| Arm | e2e p99 | from txn start p99 | e2e p99.9 | from txn start p99.9 | commit p99 | dispatch p50 | dispatch p99 | scheduler max lag | drain s |").AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        double Med(IEnumerable<double?> v) { var a = v.Where(x => x.HasValue).Select(x => x!.Value).ToArray(); return a.Length == 0 ? double.NaN : Median(a); }
        foreach (var g in arms.Where(g => g.First().Mode != "capacity"))
            md.AppendLine($"| {g.Key} | {Med(g.Select(s => s.E2e?.P99)):F2} | {Med(g.Select(s => s.FromStart?.P99)):F2} | {Med(g.Select(s => s.E2e?.P999)):F2} | {Med(g.Select(s => s.FromStart?.P999)):F2} | " +
                          $"{Med(g.Select(s => s.Commit?.P99)):F2} | {Med(g.Select(s => s.Dispatch?.P50)):F2} | {Med(g.Select(s => s.Dispatch?.P99)):F2} | {Med(g.Select(s => (double?)s.SchedulerMaxLagMs)):F2} | {Med(g.Select(s => (double?)s.DrainSeconds)):F1} |");

        var closed = all.Where(s => s.Group is not null).ToArray();
        if (closed.Length > 0)
        {
            md.AppendLine().AppendLine("## Closed-loop group latency (the current Tuning metric: 4 x 100-message transactions through all 400 receipts, ms)").AppendLine();
            md.AppendLine("| p50 | p99 | max |").AppendLine("|---|---|---|");
            md.AppendLine($"| {Spread(closed.Select(s => s.Group?.P50))} | {Spread(closed.Select(s => s.Group?.P99))} | {Spread(closed.Select(s => s.Group?.Max))} |");
        }

        md.AppendLine().AppendLine("## Distribution shape (pooled across processes, % of messages per e2e bucket, upper edge in ms)").AppendLine();
        var labels = Edges.Select(e => "≤" + e.ToString(CultureInfo.InvariantCulture)).Append(">" + Edges[^1].ToString(CultureInfo.InvariantCulture)).ToArray();
        md.AppendLine("| Arm | " + string.Join(" | ", labels) + " |").AppendLine("|---|" + string.Concat(Enumerable.Repeat("---|", labels.Length)));
        foreach (var g in arms)
        {
            var sum = new long[labels.Length];
            foreach (var s in g) for (var i = 0; i < sum.Length; i++) sum[i] += s.Histogram[i];
            var total = Math.Max(1, sum.Sum());
            md.AppendLine($"| {g.Key} | " + string.Join(" | ", sum.Select(c => c == 0 ? "" : (100.0 * c / total).ToString("F1", CultureInfo.InvariantCulture))) + " |");
        }

        md.AppendLine().AppendLine("## Every process, in run order").AppendLine();
        md.AppendLine("| # | Arm | round | target | offered | received | p50 | p99 | p99.9 | max | measured | missing | dup | failures |").AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var s in all.OrderBy(s => s.Order))
            md.AppendLine($"| {s.Order} | {s.Arm} | {s.Round} | {s.TargetRate:F0} | {s.OfferedRate:F0} | {s.ReceivedRate:F0} | {s.E2e?.P50:F2} | {s.E2e?.P99:F2} | {s.E2e?.P999:F2} | {s.E2e?.Max:F2} | {s.Measured} | {s.Missing} | {s.Duplicates} | {s.Failures} |");
        md.AppendLine().AppendLine("Raw per-message CSVs (`raw/*.csv`: seq, created/started/committed/received in µs from the measurement start, e2e ms) and per-process summaries (`raw/*.json`) sit next to this file.");
        md.AppendLine().AppendLine("`raw/statements.csv` and `raw/relations.csv` are written per process, `run` = the raw file name (pg_stat_statements reset at load start, so warm-up is included; relations at run end).");
        await File.WriteAllTextAsync(Path.Combine(runDir, "results.md"), md.ToString());

        var summary = new StringBuilder("order,arm,mode,round,target_rate,offered_rate,received_rate,commit_rate,measured,missing,duplicates,corrupted,failures,e2e_p50,e2e_p99,e2e_p999,e2e_max,start_p99,start_p999,commit_p99,dispatch_p50,dispatch_p99,group_p50,group_p99,scheduler_max_lag_ms,drain_s,hit_cap\n");
        foreach (var s in all.OrderBy(s => s.Order))
            summary.Append($"{s.Order},{s.Arm},{s.Mode},{s.Round},{s.TargetRate:F1},{s.OfferedRate:F1},{s.ReceivedRate:F1},{s.CommitRate:F1},{s.Measured},{s.Missing},{s.Duplicates},{s.Corrupted},{s.Failures}," +
                $"{s.E2e?.P50:F3},{s.E2e?.P99:F3},{s.E2e?.P999:F3},{s.E2e?.Max:F3},{s.FromStart?.P99:F3},{s.FromStart?.P999:F3},{s.Commit?.P99:F3},{s.Dispatch?.P50:F3},{s.Dispatch?.P99:F3},{s.Group?.P50:F3},{s.Group?.P99:F3},{s.SchedulerMaxLagMs:F3},{s.DrainSeconds:F2},{s.HitMessageCap}\n");
        await File.WriteAllTextAsync(Path.Combine(runDir, "summary.csv"), summary.ToString());
    }

    private static string ProjectDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static async Task Sql(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql); await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql); return (await command.ExecuteScalarAsync())?.ToString();
    }
}
