// E17: the two Kafka publishers of the library side by side, at publisher level.
// Arm A is KafkaOutboxPublisher (Princz.Outbox.Transport.Kafka, Confluent.Kafka on librdkafka); arm B is
// KafkaDekafOutboxPublisher (Princz.Outbox.Transport.KafkaDekaf, Dekaf, managed code only). Both get the same stored
// messages, the same linger (0 ms unless --linger-ms says otherwise; librdkafka's own default is 5 ms and Dekaf's 0),
// acks=all and idempotence, and a one-partition topic of their own per payload size on the same broker. Nothing
// consumes: the clock stops when the broker has acknowledged every message.
// A cell is a payload size, a path (single: --in-flight publishes at a time through PublishAsync; batch: PublishBatchAsync
// in batches of --batch-size with that many unreported) and an in-flight number. Per cell the arms alternate, and the
// order swaps every round.
// Processor time is the whole process's, so it includes librdkafka's native threads; allocated bytes are managed bytes
// only, so librdkafka's own buffers are not in them. With --arm confluent or --arm dekaf one client runs alone, which is
// the only way the working set and the thread count say something about one client.
// It informs whether the Dekaf package is worth shipping beside the Confluent one. Run it against the Kafka of
// ci/services.sh (comparison), on a quiet host, with at least --rounds 10 for a decision.
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Princz.Outbox;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.KafkaDekaf;

namespace E17KafkaClients;

internal sealed record Sample(int Size, string Path, int InFlight, int Round, string Arm, double MessagesPerSecond, double CpuMicrosPerMessage,
    double AllocatedBytesPerMessage, int Gen0, int Gen2, double WorkingSetMegabytes, int Threads);

internal static class Program
{
    private const int WarmupMessages = 500;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        var bootstrap = Arg("--kafka", Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_KAFKA") ?? "127.0.0.1:39092");
        var sizes = Arg("--sizes", "512,8192,65536").Split(',').Select(size => int.Parse(size, Inv)).ToArray();
        var paths = Arg("--paths", "single,batch").Split(',');
        var inFlights = Arg("--in-flight", "16,64").Split(',').Select(n => int.Parse(n, Inv)).ToArray();
        var messages = int.Parse(Arg("--messages", "20000"), Inv);
        var batchSize = int.Parse(Arg("--batch-size", "100"), Inv);
        var rounds = int.Parse(Arg("--rounds", "10"), Inv);
        var lingerMs = double.Parse(Arg("--linger-ms", "0"), Inv);
        var arm = Arg("--arm", "both");
        // The topic keeps an arm's messages, so a large size sends fewer of them per round (never under the warm-up).
        var armBytes = long.Parse(Arg("--arm-bytes", "268435456"), Inv);
        if (arm is not ("both" or "confluent" or "dekaf")) { Console.Error.WriteLine("--arm is both, confluent or dekaf."); return 2; }
        if (paths.Any(path => path is not ("single" or "batch"))) { Console.Error.WriteLine("--paths holds single, batch or both."); return 2; }
        // The order swaps every round, so with an odd count arm A runs first once more than arm B.
        if (arm == "both" && rounds % 2 != 0) Console.Error.WriteLine("An odd --rounds lets arm A run first once more than arm B; use an even count for a decision.");

        var run = Guid.NewGuid().ToString("N")[..8];
        var topics = new List<string>();
        var samples = new List<Sample>();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        try
        {
            foreach (var size in sizes)
            {
                var count = (int)Math.Min(messages, Math.Max(WarmupMessages, armBytes / Math.Max(1, size)));
                var stored = Stored(count, size);
                var results = new OutboxPublishResult[batchSize];
                // One topic per arm and size: neither client appends to the other's log, and a size starts on an empty one.
                var confluentTopic = $"outbox-e17-{run}-confluent-{size}";
                var dekafTopic = $"outbox-e17-{run}-dekaf-{size}";
                topics.AddRange([confluentTopic, dekafTopic]);
                await admin.CreateTopicsAsync(new[] { confluentTopic, dekafTopic }.Select(name =>
                    new TopicSpecification { Name = name, NumPartitions = 1, ReplicationFactor = 1 }));
                // A publisher per size, as a host keeps one per topic; made only for the arms that run, so --arm leaves one client alone in the process.
                KafkaOutboxPublisher? confluent = arm != "dekaf"
                    ? new KafkaOutboxPublisher(new ProducerConfig { BootstrapServers = bootstrap, LingerMs = lingerMs }, new KafkaOutboxPublisherOptions { Topic = confluentTopic })
                    : null;
                KafkaDekafOutboxPublisher? dekaf = arm != "confluent"
                    ? new KafkaDekafOutboxPublisher(builder => builder.WithBootstrapServers(bootstrap).WithLinger(TimeSpan.FromMilliseconds(lingerMs)),
                        new KafkaDekafOutboxPublisherOptions { Topic = dekafTopic })
                    : null;
                try
                {
                    foreach (var path in paths)
                    foreach (var inFlight in inFlights)
                    {
                        // One discarded run of each arm per cell, so neither measured arm pays for the first use of a code path.
                        if (confluent is not null) await RunArmAsync(confluent, path, inFlight, Math.Min(count, WarmupMessages));
                        if (dekaf is not null) await RunArmAsync(dekaf, path, inFlight, Math.Min(count, WarmupMessages));
                        for (var round = 0; round < rounds; round++)
                        {
                            // The order swaps every round, so neither arm always runs first.
                            var dekafFirst = round % 2 == 1;
                            foreach (var isDekaf in new[] { dekafFirst, !dekafFirst })
                            {
                                IOutboxBatchPublisher? publisher = isDekaf ? dekaf : confluent;
                                if (publisher is not null) samples.Add(await MeasureAsync(publisher, isDekaf ? "B-dekaf" : "A-confluent", size, path, inFlight, round, count));
                            }
                        }
                    }
                }
                finally
                {
                    if (confluent is not null) await confluent.DisposeAsync();
                    if (dekaf is not null) await dekaf.DisposeAsync();
                }

                async Task<Sample> MeasureAsync(IOutboxBatchPublisher publisher, string armName, int payload, string path, int inFlight, int round, int total)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    var process = Process.GetCurrentProcess();
                    var (gen0, gen2) = (GC.CollectionCount(0), GC.CollectionCount(2));
                    var cpu = process.TotalProcessorTime;
                    var allocated = GC.GetTotalAllocatedBytes(precise: true);
                    var clock = Stopwatch.StartNew();
                    await RunArmAsync(publisher, path, inFlight, total);
                    clock.Stop();
                    allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                    process.Refresh();
                    cpu = process.TotalProcessorTime - cpu;
                    return new Sample(payload, path, inFlight, round, armName, total / clock.Elapsed.TotalSeconds, cpu.TotalMicroseconds / total,
                        (double)allocated / total, GC.CollectionCount(0) - gen0, GC.CollectionCount(2) - gen2,
                        process.WorkingSet64 / 1048576.0, process.Threads.Count);
                }

                // Publishes the first `total` stored messages and returns when the broker has acknowledged each of them.
                async Task RunArmAsync(IOutboxBatchPublisher publisher, string path, int inFlight, int total)
                {
                    if (path == "batch")
                    {
                        for (var sent = 0; sent < total; sent += batchSize)
                        {
                            var batch = new ArraySegment<OutboxStoredMessage>(stored, sent, Math.Min(batchSize, total - sent));
                            Array.Fill(results, OutboxPublishResult.NotSent);
                            await publisher.PublishBatchAsync(batch, results, inFlight);
                            for (var i = 0; i < batch.Count; i++) Check(results[i]);
                        }
                        return;
                    }
                    var next = -1;
                    var workers = new Task[inFlight];
                    for (var worker = 0; worker < workers.Length; worker++)
                        workers[worker] = Task.Run(async () =>
                        {
                            int index;
                            while ((index = Interlocked.Increment(ref next)) < total) Check(await publisher.PublishAsync(stored[index]));
                        });
                    await Task.WhenAll(workers);
                }
            }
        }
        finally
        {
            try { await admin.DeleteTopicsAsync(topics); }
            catch (Exception ex) { Console.Error.WriteLine($"Deleting the topics failed: {ex.Message}"); }
        }

        var folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "results", "e17-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Inv));
        Directory.CreateDirectory(folder);
        folder = Path.GetFullPath(folder);
        await File.WriteAllLinesAsync(Path.Combine(folder, "samples.csv"),
            samples.Select(s => string.Create(Inv, $"{s.Size},{s.Path},{s.InFlight},{s.Round},{s.Arm},{s.MessagesPerSecond:F1},{s.CpuMicrosPerMessage:F2},{s.AllocatedBytesPerMessage:F1},{s.Gen0},{s.Gen2},{s.WorkingSetMegabytes:F1},{s.Threads}"))
                .Prepend("size_bytes,path,in_flight,round,arm,messages_per_second,cpu_micros_per_message,allocated_bytes_per_message,gen0,gen2,working_set_mb,threads"));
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
            arguments = new { bootstrap, sizes, paths, inFlights, messages, batchSize, rounds, lingerMs, arm, armBytes },
        }, new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine(string.Create(Inv, $"{"size",7} {"path",-6} {"in-fl",5} {"arm",-11} {"msg/s median",12} {"msg/s range",17} {"cpu us/msg",10} {"cpu range",15} {"B/msg",8} {"gen0",5} {"ws MB",7} {"thr",4}"));
        foreach (var group in samples.GroupBy(s => (s.Size, s.Path, s.InFlight, s.Arm))
            .OrderBy(g => g.Key.Size).ThenBy(g => g.Key.Path, StringComparer.Ordinal).ThenBy(g => g.Key.InFlight).ThenBy(g => g.Key.Arm, StringComparer.Ordinal))
        {
            var rate = group.Select(s => s.MessagesPerSecond).Order().ToArray();
            var cpu = group.Select(s => s.CpuMicrosPerMessage).Order().ToArray();
            var bytes = group.Select(s => s.AllocatedBytesPerMessage).Order().ToArray();
            var gen0 = group.Select(s => (double)s.Gen0).Order().ToArray();
            Console.WriteLine(string.Create(Inv, $"{group.Key.Size,7} {group.Key.Path,-6} {group.Key.InFlight,5} {group.Key.Arm,-11} {Median(rate),12:F0} {rate[0],8:F0}-{rate[^1],-8:F0} {Median(cpu),10:F2} {cpu[0],7:F2}-{cpu[^1],-7:F2} {Median(bytes),8:F0} {Median(gen0),5:F0} {group.Last().WorkingSetMegabytes,7:F0} {group.Last().Threads,4}"));
        }
        Console.WriteLine($"Samples: {folder}");
        Console.WriteLine(arm == "both"
            ? "Working set and threads are the process's with both clients in it; run each --arm alone for a client's own."
            : "One client ran alone, so the working set and the thread count are its own.");
        Console.WriteLine("A decision needs a quiet host, at least ten rounds, and ranges that do not overlap.");
        return 0;
    }

    private static void Check(OutboxPublishResult result)
    {
        if (result.Status != OutboxPublishStatus.Published) throw new InvalidOperationException($"A publish ended as {result.Status}: {result.Error}");
    }

    // Stored rows as the dispatcher hands them over: a slice of one slab per message, an id, and no trace or correlation.
    private static OutboxStoredMessage[] Stored(int count, int size)
    {
        var slab = new byte[size + 128];
        Random.Shared.NextBytes(slab);
        var stored = new OutboxStoredMessage[count];
        for (var i = 0; i < count; i++)
            stored[i] = new OutboxStoredMessage(OutboxMessageIds.New(), 1, slab.AsMemory(64, size), 0, OutboxContentFormat.Json, OutboxContentEncoding.None);
        return stored;
    }

    private static double Median(double[] sorted) =>
        sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}
