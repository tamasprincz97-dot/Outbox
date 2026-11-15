// E16: what RabbitMQ.Client's copy of the publish body costs, at client level.
// Arm A (the control) publishes with the overload that copies the body into a pooled buffer. Arm B publishes the same
// bytes with a bodyOwner (RabbitMQ.Client 7.3), so the client skips its pooled copy and copies the caller's memory once, into its socket pipe.
// Both arms share one connection, one confirmed channel with tracking on, one queue and one body array per size.
// The library's channels have tracking off; tracking costs both arms the same per message, so it leaves the difference
// between the arms and makes their ratio smaller than the library would see. The lane's -zerocopy rows measure that.
// It decides whether RabbitMqOutboxPublisherOptions.ZeroCopyBody is worth having; no library code is in the way.
// Run it against the broker of benchmarks/compose.yml, on a quiet host, with at least --rounds 10 for a decision.
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Text.Json;
using RabbitMQ.Client;

namespace E16BodyOwner;

internal sealed class NoopOwner : IDisposable
{
    internal static readonly NoopOwner Instance = new();
    // Nothing to release: the probe's body array lives for the whole run.
    public void Dispose() { }
}

internal sealed record Sample(int Size, int Round, string Arm, double MessagesPerSecond, double CpuMicrosPerMessage,
    double AllocatedBytesPerMessage, int Gen0, int Gen2);

internal static class Program
{
    private const string Queue = "e16-body-owner";
    private const int WarmupMessages = 200;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> Main(string[] args)
    {
        string Arg(string name, string fallback) => Array.IndexOf(args, name) is var i && i >= 0 ? args[i + 1] : fallback;
        var amqp = Arg("--amqp", "amqp://compare:compare@localhost:55672/");
        var sizes = Arg("--sizes", "512,8192,65536,1048576").Split(',').Select(size => int.Parse(size, Inv)).ToArray();
        var messages = int.Parse(Arg("--messages", "4000"), Inv);
        var inFlight = int.Parse(Arg("--in-flight", "16"), Inv);
        var rounds = int.Parse(Arg("--rounds", "10"), Inv);
        // The order swaps every round, so with an odd count arm A runs first once more than arm B.
        if (rounds % 2 != 0) Console.Error.WriteLine("An odd --rounds lets arm A run first once more than arm B; use an even count for a decision.");
        // The queue keeps an arm's messages until the next purge, so a large size sends fewer of them (never under 200).
        var armBytes = long.Parse(Arg("--arm-bytes", "268435456"), Inv);

        await using var connection = await new ConnectionFactory { Uri = new Uri(amqp) }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
        await channel.QueueDeclareAsync(Queue, durable: true, exclusive: false, autoDelete: false);
        var exchange = new CachedString(string.Empty);
        var routingKey = new CachedString(Queue);
        var properties = new BasicProperties { Persistent = true };
        var pending = new Task[inFlight];
        var samples = new List<Sample>();

        try
        {
            foreach (var size in sizes)
            {
                var body = new byte[size];
                var count = (int)Math.Min(messages, Math.Max(WarmupMessages, armBytes / Math.Max(1, size)));
                Random.Shared.NextBytes(body);
                // One discarded arm of each kind per size, so neither measured arm pays for the first use of a code path.
                await RunArmAsync(owner: false, WarmupMessages);
                await RunArmAsync(owner: true, WarmupMessages);
                for (var round = 0; round < rounds; round++)
                {
                    // The order swaps every round, so neither arm always runs first.
                    var ownerFirst = round % 2 == 1;
                    samples.Add(await MeasureAsync(size, round, ownerFirst));
                    samples.Add(await MeasureAsync(size, round, !ownerFirst));
                }

                async Task<Sample> MeasureAsync(int payload, int round, bool owner)
                {
                    await channel.QueuePurgeAsync(Queue);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    var process = Process.GetCurrentProcess();
                    var (gen0, gen2) = (GC.CollectionCount(0), GC.CollectionCount(2));
                    var cpu = process.TotalProcessorTime;
                    var allocated = GC.GetTotalAllocatedBytes(precise: true);
                    var clock = Stopwatch.StartNew();
                    await RunArmAsync(owner, count);
                    clock.Stop();
                    allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                    process.Refresh();
                    cpu = process.TotalProcessorTime - cpu;
                    return new Sample(payload, round, owner ? "B-owner" : "A-copy", count / clock.Elapsed.TotalSeconds,
                        cpu.TotalMicroseconds / count, (double)allocated / count, GC.CollectionCount(0) - gen0, GC.CollectionCount(2) - gen2);
                }

                // Sends count messages, inFlight at a time; each wave ends when the broker has confirmed all of it.
                async Task RunArmAsync(bool owner, int total)
                {
                    for (var sent = 0; sent < total;)
                    {
                        var wave = Math.Min(inFlight, total - sent);
                        for (var i = 0; i < wave; i++)
                        {
                            pending[i] = owner
                                ? channel.BasicPublishAsync(exchange, routingKey, mandatory: true, properties, body, NoopOwner.Instance).AsTask()
                                : channel.BasicPublishAsync(exchange, routingKey, mandatory: true, properties, body).AsTask();
                        }
                        for (var i = 0; i < wave; i++) await pending[i];
                        sent += wave;
                    }
                }
            }
        }
        finally { await channel.QueueDeleteAsync(Queue); }

        var folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "results", "e16-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Inv));
        Directory.CreateDirectory(folder);
        folder = Path.GetFullPath(folder);
        await File.WriteAllLinesAsync(Path.Combine(folder, "samples.csv"),
            samples.Select(s => string.Create(Inv, $"{s.Size},{s.Round},{s.Arm},{s.MessagesPerSecond:F1},{s.CpuMicrosPerMessage:F2},{s.AllocatedBytesPerMessage:F1},{s.Gen0},{s.Gen2}"))
                .Prepend("size_bytes,round,arm,messages_per_second,cpu_micros_per_message,allocated_bytes_per_message,gen0,gen2"));
        await File.WriteAllTextAsync(Path.Combine(folder, "environment.json"), JsonSerializer.Serialize(new
        {
            host = Environment.MachineName,
            processors = Environment.ProcessorCount,
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            client = typeof(IChannel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            serverGc = GCSettings.IsServerGC,
            gcLatencyMode = GCSettings.LatencyMode.ToString(),
            arguments = new { amqp = new Uri(amqp).Host, sizes, messages, inFlight, rounds, armBytes },
        }, new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine(string.Create(Inv, $"{"size",9} {"arm",-8} {"msg/s median",13} {"msg/s range",19} {"cpu us/msg median",18} {"cpu us/msg range",19} {"B/msg median",13}"));
        foreach (var group in samples.GroupBy(s => (s.Size, s.Arm)).OrderBy(g => g.Key.Size).ThenBy(g => g.Key.Arm, StringComparer.Ordinal))
        {
            var rate = group.Select(s => s.MessagesPerSecond).Order().ToArray();
            var cpu = group.Select(s => s.CpuMicrosPerMessage).Order().ToArray();
            var bytes = group.Select(s => s.AllocatedBytesPerMessage).Order().ToArray();
            Console.WriteLine(string.Create(Inv, $"{group.Key.Size,9} {group.Key.Arm,-8} {Median(rate),13:F0} {rate[0],9:F0}-{rate[^1],-9:F0} {Median(cpu),18:F2} {cpu[0],9:F2}-{cpu[^1],-9:F2} {Median(bytes),13:F0}"));
        }
        Console.WriteLine($"Samples: {folder}");
        Console.WriteLine("A decision needs a quiet host, at least ten rounds, and ranges that do not overlap.");
        return 0;
    }

    private static double Median(double[] sorted) =>
        sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}
