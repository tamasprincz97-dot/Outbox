// E17: the two Kafka publishers of the library side by side, at publisher level.
// Arm A is KafkaOutboxPublisher (Princz.Outbox.Transport.Kafka, Confluent.Kafka on librdkafka); arm B is
// KafkaDekafOutboxPublisher (Princz.Outbox.Transport.KafkaDekaf, Dekaf, managed code only). Both get the same stored
// messages, the same linger (0 ms unless --linger-ms says otherwise; librdkafka's own default is 5 ms and Dekaf's 0),
// acks=all and idempotence, and a one-partition topic of their own per payload size on the same broker. Nothing
// consumes: the clock stops when the broker has acknowledged every message.
//
// A cell is a payload size, a path, an in-flight number and a number of lanes. The paths:
//   single  --in-flight callers that each publish one message after another through PublishAsync. Lanes do not apply.
//   batch   each lane publishes batches of --batch-size through PublishBatchAsync with that many unreported.
//   window  each lane publishes the same batches message by message through PublishAsync, at most that many awaited at
//           a time, as the dispatcher does without OutboxOptions.BatchPublish.
// A lane is one caller, as one dispatch lane is one batch in one PostgreSQL transaction. For batch and window the
// latency columns are the time of one batch, which is how long that transaction would hold its row locks across the
// publish; for single they are the time of one message. Per cell the arms alternate, and the order swaps every round.
//
// --slow-neighbour: while a cell is measured, four more callers send 4 KiB messages through the same publisher to a
// second topic whose every append waits for a disk flush (flush.messages=1). It asks whether work for a slow partition
// holds back batches for a healthy one: compare batch with window, and each with its run without the neighbour. The
// neighbour's sends are in the processor time and the allocated bytes of the cell, and not in its messages per second.
// --traced: every message carries a stored traceparent, and the process listens to Dekaf's activity source, as a host
// with OpenTelemetry does.
//
// Processor time is the whole process's, so it includes librdkafka's native threads; allocated bytes are managed bytes
// only, so librdkafka's own buffers are not in them. The memory columns are the process's: working set, private bytes
// and the bytes the GC has committed, at the end of a run and at their highest during it (read every 100 ms, which
// allocates a few hundred bytes per read inside the cell). memory.csv has the same at four moments per size: before a
// client exists, idle after a warm-up, drained after the last cell, and after disposal.
// Each topic keeps at most 1 GiB (retention.bytes) and is deleted when its size ends.
// Topics are created and deleted by a second process (this program with --admin), so with --arm confluent or --arm
// dekaf one client is alone in the measuring process: the only way its memory and thread count say something about it.
//
// It informs whether the Dekaf package is worth shipping beside the Confluent one. Run it against the Kafka of
// ci/services.sh (comparison), on a quiet host, with at least --rounds 10 for a decision.
using CommunityToolkit.Diagnostics;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Princz.Outbox;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.KafkaDekaf;

namespace E17KafkaClients;

internal readonly record struct MemoryReading(double WorkingSetMb, double PrivateMb, double GcCommittedMb)
{
    internal static MemoryReading Read()
    {
        using var process = Process.GetCurrentProcess();
        return new MemoryReading(process.WorkingSet64 / 1048576.0, process.PrivateMemorySize64 / 1048576.0, GC.GetGCMemoryInfo().TotalCommittedBytes / 1048576.0);
    }

    internal MemoryReading Max(MemoryReading other) => new(Math.Max(WorkingSetMb, other.WorkingSetMb), Math.Max(PrivateMb, other.PrivateMb),
        Math.Max(GcCommittedMb, other.GcCommittedMb));
}

internal sealed record Sample(int Size, string Path, int InFlight, int Lanes, int Round, string Arm, double MessagesPerSecond, double CpuMicrosPerMessage,
    double AllocatedBytesPerMessage, int Gen0, int Gen2, double P50Ms, double P95Ms, double P99Ms, MemoryReading End, MemoryReading Peak, int Threads);

internal sealed record Phase(int Size, string Name, MemoryReading Memory, int Threads);

internal static class Program
{
    private const int WarmupMessages = 500;
    private const int SlowTypeId = 2, NeighbourCallers = 4, NeighbourBytes = 4096;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--admin") return await AdminAsync(args);
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        var bootstrap = Arg("--kafka", Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_KAFKA") ?? "127.0.0.1:39092");
        var sizes = Arg("--sizes", "512,8192,65536").Split(',').Select(size => int.Parse(size, Inv)).ToArray();
        var paths = Arg("--paths", "single,batch").Split(',');
        var inFlights = Arg("--in-flight", "16,64").Split(',').Select(n => int.Parse(n, Inv)).ToArray();
        var laneCounts = Arg("--lanes", "1").Split(',').Select(n => int.Parse(n, Inv)).ToArray();
        var messages = int.Parse(Arg("--messages", "20000"), Inv);
        var batchSize = int.Parse(Arg("--batch-size", "100"), Inv);
        var rounds = int.Parse(Arg("--rounds", "10"), Inv);
        var lingerMs = double.Parse(Arg("--linger-ms", "0"), Inv);
        var arm = Arg("--arm", "both");
        var slowNeighbour = args.Contains("--slow-neighbour");
        var traced = args.Contains("--traced");
        // The topic keeps an arm's messages, so a large size sends fewer of them per round (never under the warm-up).
        var armBytes = long.Parse(Arg("--arm-bytes", "268435456"), Inv);
        if (arm is not ("both" or "confluent" or "dekaf")) { Console.Error.WriteLine("--arm is both, confluent or dekaf."); return 2; }
        if (paths.Any(path => path is not ("single" or "batch" or "window"))) { Console.Error.WriteLine("--paths holds single, batch and window."); return 2; }
        if (laneCounts.Any(lanes => lanes < 1) || inFlights.Any(n => n < 1)) { Console.Error.WriteLine("--lanes and --in-flight hold positive numbers."); return 2; }
        // The order swaps every round, so with an odd count arm A runs first once more than arm B.
        if (arm == "both" && rounds % 2 != 0) Console.Error.WriteLine("An odd --rounds lets arm A run first once more than arm B; use an even count for a decision.");

        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Dekaf",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        if (traced) ActivitySource.AddActivityListener(listener);

        var run = Guid.NewGuid().ToString("N")[..8];
        var topics = new List<string>();
        var samples = new List<Sample>();
        var phases = new List<Phase> { ReadPhase(0, "start") };
        try
        {
            foreach (var size in sizes)
            {
                var count = (int)Math.Min(messages, Math.Max(WarmupMessages, armBytes / Math.Max(1, size)));
                var stored = Stored(count, size, traced);
                // One per lane, and one time per message: made before any clock starts.
                var results = Enumerable.Range(0, laneCounts.Max()).Select(_ => new OutboxPublishResult[batchSize]).ToArray();
                var latencies = new long[count];
                // One topic per arm and size: neither client appends to the other's log, and a size starts on an empty one.
                string Topic(string client, bool slow = false) => $"outbox-e17-{run}-{client}-{size}{(slow ? "-slow" : "")}";
                var plain = new List<string>();
                var flushed = new List<string>();
                if (arm != "dekaf") plain.Add(Topic("confluent"));
                if (arm != "confluent") plain.Add(Topic("dekaf"));
                if (slowNeighbour && arm != "dekaf") flushed.Add(Topic("confluent", slow: true));
                if (slowNeighbour && arm != "confluent") flushed.Add(Topic("dekaf", slow: true));
                topics.AddRange(plain);
                topics.AddRange(flushed);
                if (await RunAdminAsync("create", bootstrap, plain, flushed) != 0) return 1;
                // A publisher per size, as a host keeps one per topic; made only for the arms that run, so --arm leaves one client alone in the process.
                KafkaOutboxPublisher? confluent = arm != "dekaf"
                    ? new KafkaOutboxPublisher(new ProducerConfig { BootstrapServers = bootstrap, LingerMs = lingerMs }, new KafkaOutboxPublisherOptions
                    {
                        Topic = Topic("confluent"), TopicForType = slowNeighbour ? id => id == SlowTypeId ? Topic("confluent", slow: true) : null : null,
                    })
                    : null;
                KafkaDekafOutboxPublisher? dekaf = arm != "confluent"
                    ? new KafkaDekafOutboxPublisher(builder => builder.WithBootstrapServers(bootstrap).WithLinger(TimeSpan.FromMilliseconds(lingerMs)),
                        new KafkaDekafOutboxPublisherOptions
                        {
                            Topic = Topic("dekaf"), TopicForType = slowNeighbour ? id => id == SlowTypeId ? Topic("dekaf", slow: true) : null : null,
                        })
                    : null;
                try
                {
                    // Starts each client and its connections, so "idle" is a client that has sent and now waits.
                    foreach (var publisher in new IOutboxBatchPublisher?[] { confluent, dekaf })
                        if (publisher is not null) await RunArmAsync(publisher, "single", 16, 1, Math.Min(count, WarmupMessages), stored, results, latencies, batchSize);
                    await SettleAsync();
                    phases.Add(ReadPhase(size, "idle"));
                    foreach (var path in paths)
                    foreach (var inFlight in inFlights)
                    // Lanes mean nothing to the single path, so it runs once per in-flight number.
                    foreach (var lanes in path == "single" ? [1] : laneCounts)
                    {
                        // One discarded run of each arm per cell, so neither measured arm pays for the first use of a code path.
                        foreach (var publisher in new IOutboxBatchPublisher?[] { confluent, dekaf })
                            if (publisher is not null) await RunArmAsync(publisher, path, inFlight, lanes, Math.Min(count, WarmupMessages), stored, results, latencies, batchSize);
                        for (var round = 0; round < rounds; round++)
                        {
                            // The order swaps every round, so neither arm always runs first.
                            var dekafFirst = round % 2 == 1;
                            foreach (var isDekaf in new[] { dekafFirst, !dekafFirst })
                            {
                                IOutboxBatchPublisher? publisher = isDekaf ? dekaf : confluent;
                                if (publisher is null) continue;
                                samples.Add(await MeasureAsync(publisher, isDekaf ? "B-dekaf" : "A-confluent", size, path, inFlight, lanes, round, count,
                                    stored, results, latencies, batchSize, slowNeighbour));
                            }
                        }
                    }
                    await SettleAsync();
                    phases.Add(ReadPhase(size, "drained"));
                }
                finally
                {
                    if (confluent is not null) await confluent.DisposeAsync();
                    if (dekaf is not null) await dekaf.DisposeAsync();
                    // Each size frees its topics on the broker when it ends; the delete after the loop stays for a size that was cut short.
                    var sized = plain.Concat(flushed).ToList();
                    if (await RunAdminAsync("delete", bootstrap, sized, []) == 0) topics.RemoveAll(sized.Contains);
                }
                await SettleAsync();
                phases.Add(ReadPhase(size, "disposed"));
            }
        }
        finally
        {
            if (topics.Count > 0) await RunAdminAsync("delete", bootstrap, topics, []);
        }

        var folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "results", "e17-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Inv));
        Directory.CreateDirectory(folder);
        folder = Path.GetFullPath(folder);
        await File.WriteAllLinesAsync(Path.Combine(folder, "samples.csv"),
            samples.Select(s => string.Create(Inv, $"{s.Size},{s.Path},{s.InFlight},{s.Lanes},{s.Round},{s.Arm},{s.MessagesPerSecond:F1},{s.CpuMicrosPerMessage:F2},{s.AllocatedBytesPerMessage:F1},{s.Gen0},{s.Gen2},{s.P50Ms:F3},{s.P95Ms:F3},{s.P99Ms:F3},{s.End.WorkingSetMb:F1},{s.End.PrivateMb:F1},{s.End.GcCommittedMb:F1},{s.Peak.WorkingSetMb:F1},{s.Peak.PrivateMb:F1},{s.Peak.GcCommittedMb:F1},{s.Threads}"))
                .Prepend("size_bytes,path,in_flight,lanes,round,arm,messages_per_second,cpu_micros_per_message,allocated_bytes_per_message,gen0,gen2,p50_ms,p95_ms,p99_ms,working_set_mb,private_mb,gc_committed_mb,working_set_peak_mb,private_peak_mb,gc_committed_peak_mb,threads"));
        await File.WriteAllLinesAsync(Path.Combine(folder, "memory.csv"),
            phases.Select(p => string.Create(Inv, $"{p.Size},{p.Name},{p.Memory.WorkingSetMb:F1},{p.Memory.PrivateMb:F1},{p.Memory.GcCommittedMb:F1},{p.Threads}"))
                .Prepend("size_bytes,phase,working_set_mb,private_mb,gc_committed_mb,threads"));
        await File.WriteAllTextAsync(Path.Combine(folder, "environment.json"), JsonSerializer.Serialize(new
        {
            host = Environment.MachineName,
            processors = Environment.ProcessorCount,
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            confluentKafka = typeof(ProducerConfig).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            librdkafka = arm != "dekaf" ? Library.VersionString : null,
            dekaf = typeof(Dekaf.Producer.RecordMetadata).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            serverGc = GCSettings.IsServerGC,
            gcLatencyMode = GCSettings.LatencyMode.ToString(),
            arguments = new { bootstrap, sizes, paths, inFlights, lanes = laneCounts, messages, batchSize, rounds, lingerMs, arm, armBytes, slowNeighbour, traced },
        }, new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine(string.Create(Inv, $"{"size",7} {"path",-6} {"in-fl",5} {"lanes",5} {"arm",-11} {"msg/s median",12} {"msg/s range",17} {"cpu us/msg",10} {"B/msg",8} {"p50 ms",8} {"p99 ms",8} {"p99 range",17} {"ws peak",7} {"gc peak",7} {"thr",4}"));
        foreach (var group in samples.GroupBy(s => (s.Size, s.Path, s.InFlight, s.Lanes, s.Arm))
            .OrderBy(g => g.Key.Size).ThenBy(g => g.Key.Path, StringComparer.Ordinal).ThenBy(g => g.Key.InFlight).ThenBy(g => g.Key.Lanes).ThenBy(g => g.Key.Arm, StringComparer.Ordinal))
        {
            var rate = group.Select(s => s.MessagesPerSecond).Order().ToArray();
            var cpu = group.Select(s => s.CpuMicrosPerMessage).Order().ToArray();
            var bytes = group.Select(s => s.AllocatedBytesPerMessage).Order().ToArray();
            var p50 = group.Select(s => s.P50Ms).Order().ToArray();
            var p99 = group.Select(s => s.P99Ms).Order().ToArray();
            Console.WriteLine(string.Create(Inv, $"{group.Key.Size,7} {group.Key.Path,-6} {group.Key.InFlight,5} {group.Key.Lanes,5} {group.Key.Arm,-11} {Median(rate),12:F0} {rate[0],8:F0}-{rate[^1],-8:F0} {Median(cpu),10:F2} {Median(bytes),8:F0} {Median(p50),8:F2} {Median(p99),8:F2} {p99[0],8:F2}-{p99[^1],-8:F2} {group.Max(s => s.Peak.WorkingSetMb),7:F0} {group.Max(s => s.Peak.GcCommittedMb),7:F0} {group.Last().Threads,4}"));
        }
        Console.WriteLine($"Samples: {folder}");
        Console.WriteLine("p50 and p99 are the time of one batch on the batch and window paths, and of one message on the single path.");
        if (slowNeighbour) Console.WriteLine("With --slow-neighbour the processor time and the bytes of a cell include the neighbour's sends.");
        Console.WriteLine(arm == "both"
            ? "The memory and the threads are the process's with both clients in it; run each --arm alone for a client's own."
            : "One client ran alone and another process made the topics, so the memory and the thread count are that client's.");
        Console.WriteLine("A decision needs a quiet host, at least ten rounds, and ranges that do not overlap.");
        return 0;
    }

    private static async Task<Sample> MeasureAsync(IOutboxBatchPublisher publisher, string armName, int payload, string path, int inFlight, int lanes,
        int round, int total, OutboxStoredMessage[] stored, OutboxPublishResult[][] results, long[] latencies, int batchSize, bool slowNeighbour)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var stop = new CancellationTokenSource();
        var neighbour = slowNeighbour ? NeighbourAsync(publisher, stop.Token) : Task.CompletedTask;
        var peak = PeakAsync(stop.Token);
        using var process = Process.GetCurrentProcess();
        var (gen0, gen2) = (GC.CollectionCount(0), GC.CollectionCount(2));
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var clock = Stopwatch.StartNew();
        var units = await RunArmAsync(publisher, path, inFlight, lanes, total, stored, results, latencies, batchSize);
        clock.Stop();
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        process.Refresh();
        cpu = process.TotalProcessorTime - cpu;
        await stop.CancelAsync();
        await neighbour;
        var highest = await peak;
        var times = latencies.AsSpan(0, units).ToArray();
        Array.Sort(times);
        double Percentile(double p) => times[Math.Min(times.Length - 1, (int)(p * times.Length))] * 1000.0 / Stopwatch.Frequency;
        return new Sample(payload, path, inFlight, lanes, round, armName, total / clock.Elapsed.TotalSeconds, cpu.TotalMicroseconds / total,
            (double)allocated / total, GC.CollectionCount(0) - gen0, GC.CollectionCount(2) - gen2, Percentile(0.50), Percentile(0.95), Percentile(0.99),
            MemoryReading.Read(), highest, process.Threads.Count);
    }

    /// <summary>
    /// Publishes the first <paramref name="total"/> stored messages and returns when the broker has acknowledged each of
    /// them. Writes one time per unit into <paramref name="latencies"/> (a message on the single path, a batch on the
    /// others) and returns how many units there were.
    /// </summary>
    private static async Task<int> RunArmAsync(IOutboxBatchPublisher publisher, string path, int inFlight, int lanes, int total,
        OutboxStoredMessage[] stored, OutboxPublishResult[][] results, long[] latencies, int batchSize)
    {
        var units = 0;
        if (path == "single")
        {
            var next = -1;
            await Task.WhenAll(Enumerable.Range(0, inFlight).Select(_ => Task.Run(async () =>
            {
                int index;
                while ((index = Interlocked.Increment(ref next)) < total)
                {
                    var started = Stopwatch.GetTimestamp();
                    Check(await publisher.PublishAsync(stored[index]));
                    latencies[Interlocked.Increment(ref units) - 1] = Stopwatch.GetTimestamp() - started;
                }
            })));
            return units;
        }
        var batches = (total + batchSize - 1) / batchSize;
        var nextBatch = -1;
        await Task.WhenAll(Enumerable.Range(0, lanes).Select(lane => Task.Run(async () =>
        {
            // The awaited sends of one batch on the window path, oldest first.
            var window = new ValueTask<OutboxPublishResult>[inFlight];
            int index;
            while ((index = Interlocked.Increment(ref nextBatch)) < batches)
            {
                var batch = new ArraySegment<OutboxStoredMessage>(stored, index * batchSize, Math.Min(batchSize, total - index * batchSize));
                var started = Stopwatch.GetTimestamp();
                if (path == "batch")
                {
                    Array.Fill(results[lane], OutboxPublishResult.NotSent);
                    await publisher.PublishBatchAsync(batch, results[lane], inFlight);
                    for (var i = 0; i < batch.Count; i++) Check(results[lane][i]);
                }
                else
                {
                    for (var i = 0; i < batch.Count; i++)
                    {
                        if (i >= inFlight) Check(await window[i % inFlight]);
                        window[i % inFlight] = publisher.PublishAsync(batch[i]);
                    }
                    for (var i = Math.Max(0, batch.Count - inFlight); i < batch.Count; i++) Check(await window[i % inFlight]);
                }
                latencies[Interlocked.Increment(ref units) - 1] = Stopwatch.GetTimestamp() - started;
            }
        })));
        return units;
    }

    /// <summary>Keeps the slow topic's partition busy through the same publisher until <paramref name="stop"/>.</summary>
    private static Task NeighbourAsync(IOutboxBatchPublisher publisher, CancellationToken stop)
    {
        var content = new byte[NeighbourBytes];
        Random.Shared.NextBytes(content);
        return Task.WhenAll(Enumerable.Range(0, NeighbourCallers).Select(_ => Task.Run(async () =>
        {
            // No token on the send: a send that was started is waited for, so nothing is in flight when the cell ends.
            while (!stop.IsCancellationRequested)
                Check(await publisher.PublishAsync(new OutboxStoredMessage(OutboxMessageIds.New(), SlowTypeId, content, 0, OutboxContentFormat.Json, OutboxContentEncoding.None)));
        })));
    }

    /// <summary>The highest readings of the process until <paramref name="stop"/>.</summary>
    private static async Task<MemoryReading> PeakAsync(CancellationToken stop)
    {
        var peak = MemoryReading.Read();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(stop)) peak = peak.Max(MemoryReading.Read());
        }
        catch (OperationCanceledException) { }
        return peak.Max(MemoryReading.Read());
    }

    /// <summary>Two collections and a second for the clients' own timers, so a phase reads a process at rest.</summary>
    private static async Task SettleAsync()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(TimeSpan.FromSeconds(1));
    }

    private static Phase ReadPhase(int size, string name)
    {
        using var process = Process.GetCurrentProcess();
        return new Phase(size, name, MemoryReading.Read(), process.Threads.Count);
    }

    /// <summary>
    /// Creates or deletes topics in a process of its own, so no Confluent admin client, with its native library and
    /// threads, lives in the process that measures.
    /// </summary>
    private static async Task<int> RunAdminAsync(string verb, string bootstrap, IReadOnlyCollection<string> topics, IReadOnlyCollection<string> flushedTopics)
    {
        // ! A process started from an executable has a path.
        var executable = Environment.ProcessPath!;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        // Started through the dotnet host: the program's own assembly comes first.
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        foreach (var argument in new[] { "--admin", verb, bootstrap, string.Join(',', topics), string.Join(',', flushedTopics) }) start.ArgumentList.Add(argument);
        // ! UseShellExecute is false, so Start returns the process it started.
        using var admin = Process.Start(start)!;
        await admin.WaitForExitAsync();
        if (admin.ExitCode != 0) Console.Error.WriteLine($"The topic {verb} failed with exit code {admin.ExitCode}.");
        return admin.ExitCode;
    }

    /// <summary>The second process: --admin create|delete bootstrap topics flushed-topics.</summary>
    private static async Task<int> AdminAsync(string[] args)
    {
        static string[] Names(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = args[2] }).Build();
        try
        {
            if (args[1] == "delete")
            {
                await admin.DeleteTopicsAsync(Names(args[3]));
                return 0;
            }
            // Every topic keeps at most 1 GiB in 256 MiB segments, so a run that is stopped before its deletes cannot fill the
            // broker's disk (the run of 2026-11-27 wrote an estimated 28 GB). Nothing consumes, so no measurement reads what is dropped.
            static Dictionary<string, string> Bounded() => new() { ["retention.bytes"] = "1073741824", ["segment.bytes"] = "268435456" };
            await admin.CreateTopicsAsync(
                Names(args[3]).Select(name => new TopicSpecification { Name = name, NumPartitions = 1, ReplicationFactor = 1, Configs = Bounded() })
                .Concat(Names(args[4]).Select(name =>
                {
                    var configs = Bounded();
                    // Every append waits for a disk flush, which is what makes this partition slow.
                    configs["flush.messages"] = "1";
                    return new TopicSpecification { Name = name, NumPartitions = 1, ReplicationFactor = 1, Configs = configs };
                })));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Topic {args[1]}: {ex.Message}");
            return 1;
        }
    }

    private static void Check(OutboxPublishResult result)
    {
        if (result.Status != OutboxPublishStatus.Published) ThrowHelper.ThrowInvalidOperationException($"A publish ended as {result.Status}: {result.Error}");
    }

    // Stored rows as the dispatcher hands them over: a slice of one slab per message, an id, no correlation, and a trace only with --traced.
    private static OutboxStoredMessage[] Stored(int count, int size, bool traced)
    {
        var slab = new byte[size + 128];
        Random.Shared.NextBytes(slab);
        ReadOnlyMemory<byte> trace = traced ? Encoding.ASCII.GetBytes("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01") : default;
        var stored = new OutboxStoredMessage[count];
        for (var i = 0; i < count; i++)
            stored[i] = new OutboxStoredMessage(OutboxMessageIds.New(), 1, slab.AsMemory(64, size), 0, OutboxContentFormat.Json, OutboxContentEncoding.None, trace);
        return stored;
    }

    private static double Median(double[] sorted) =>
        sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}
