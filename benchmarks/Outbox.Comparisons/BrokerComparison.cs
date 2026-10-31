using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using MassTransit;
using Npgsql;

namespace Outbox.Comparisons;

/// <summary>Single-dispatcher adapter workflow using each real PostgreSQL implementation and a common confirmed RabbitMQ publisher.</summary>
internal static class BrokerComparison
{
    internal static void ConfigureHost(IRabbitMqBusFactoryConfigurator cfg)
    {
        var address = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_RABBITMQ") ?? "rabbitmq://localhost:55672/";
        cfg.Host(new Uri(address), h => { h.Username("compare"); h.Password("compare"); h.PublisherConfirmation = true; });
    }
    internal static async Task Run(int samples, int iterations, string output)
    {
        Directory.CreateDirectory(output);
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_CONNECTION") ?? "Host=127.0.0.1;Port=55432;Database=outbox_compare;Username=postgres;Password=outbox_compare");
        var received = Channel.CreateUnbounded<ComparisonMessage>(new UnboundedChannelOptions { SingleReader = true });
        var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            ConfigureHost(cfg);
            cfg.ReceiveEndpoint("outbox-comparison-receiver", e =>
            {
                e.PrefetchCount = 100; e.ConcurrentMessageLimit = 1;
                e.PurgeOnStartup = true;
                e.Handler<ComparisonMessage>(async context => await received.Writer.WriteAsync(context.Message, context.CancellationToken));
            });
        });
        await bus.StartAsync();
        Adapter[] adapters = [new PrinczAdapter(db), new PrinczAdapter(db, copy: true), new EricksonAdapter(db), new SlimAdapter(db), new WolverineAdapter(db, true), new MassTransitAdapter(db, true)];
#if COMMAND_POOL_CANDIDATE
        adapters=[..adapters,new PrinczAdapter(db,customStore:new Princz.Outbox.Outbox.Storage.CommandPoolOutboxStore(db),name:"PrinczCommandPool")];
#endif
        adapters = Program.FilterAdapters(adapters);
        var raw = new List<object>();
        try
        {
            foreach (var a in adapters)
            {
                Console.WriteLine($"Initializing broker {a.Name}"); await a.Initialize();
                try
                {
                    foreach (var payloadBytes in new[] { 512, 8192 })
                        foreach (var batchSize in new[] { 1, 100 })
                        {
                            await a.Reset();
                            for (var warm = 0; warm < 3; warm++) await Operation(a, Program.CreateMessages(batchSize, payloadBytes), received.Reader, bus);
                            await a.Reset();
                            for (var sample = 0; sample < samples; sample++)
                            {
                                var times = new double[iterations]; long allocated = 0;
                                for (var i = 0; i < iterations; i++)
                                {
                                    // Input generation and identity checks stay outside the measured transaction/delivery work.
                                    var messages = Program.CreateMessages(batchSize, payloadBytes);
                                    var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
                                    var delivered = await Operation(a, messages, received.Reader, bus);
                                    times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                                    allocated += GC.GetTotalAllocatedBytes(true) - before;
                                    var expected = messages.ToDictionary(x => x.OutboxMessageId, x => x.Data);
                                    Program.Assert(delivered.Length == batchSize, $"{a.Name}: delivered count");
                                    foreach (var message in delivered) Program.Assert(expected.Remove(message.OutboxMessageId, out var data) && data == message.Data, $"{a.Name}: duplicate, unexpected identity or payload mismatch");
                                    await a.VerifyDispatched(batchSize);
                                }
                                Array.Sort(times); var elapsed = times.Sum() / 1000;
                                var row = new { Library = a.Name, Boundary = "producer-native-storage-common-confirmed-rabbitmq-native-ack-and-consumer", PayloadBytes = payloadBytes, BatchSize = batchSize, SampleNumber = sample, Iterations = iterations, ElapsedSeconds = elapsed, MessagesPerSecond = iterations * batchSize / elapsed, MeanMilliseconds = times.Average(), P95Milliseconds = times[(int)Math.Ceiling(iterations * .95) - 1], AllocatedBytesPerOperation = (double)allocated / iterations, SortedLatencyMilliseconds = times };
                                raw.Add(row); Console.WriteLine($"{a.Name,-16} payload={payloadBytes,4} batch={batchSize,3} sample={sample} {row.MessagesPerSecond,9:N0} msg/s {row.MeanMilliseconds,7:N3} ms/op {row.AllocatedBytesPerOperation,12:N0} B/op");
                                await File.WriteAllTextAsync(Path.Combine(output, "samples.json"), JsonSerializer.Serialize(raw, new JsonSerializerOptions { WriteIndented = true }));
                                await a.Reset();
                            }
                        }
                }
                finally { await a.DisposeAsync(); }
            }
            Program.Assert(!received.Reader.TryRead(out _), "Unexpected duplicate delivery after benchmark");
            await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(new { completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, publisher = "MassTransit8.5.7 RabbitMQ confirms enabled, persistent default messages, durable default queue/exchanges", rabbitmq = "rabbitmq:4-alpine", mode = "Single dispatcher: real storage adapters; MassTransit uses native EF bus-outbox delivery service, others common MassTransit RabbitMQ publisher; not native Slim/Wolverine/Erickson dispatcher comparison", correctness = "Every measured transaction: exact count, unique expected application message IDs, exact Data equality; pending count zero after operation", limitations = "MassTransit native durable-ack completion is observed by PostgreSQL polling inside Operation; other adapters await their native ack directly. Consumer delivery wait is included. GC allocation includes both producer and consumer in one process; retained/native/server memory unmeasured." }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { await bus.StopAsync(); }
    }
    private static async Task<ComparisonMessage[]> Operation(Adapter adapter, ComparisonMessage[] messages, ChannelReader<ComparisonMessage> receiver, IPublishEndpoint publisher)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await adapter.Write(messages, true); await adapter.Dispatch(publisher, messages.Length, timeout.Token);
        var delivered = new ComparisonMessage[messages.Length]; for (var i = 0; i < delivered.Length; i++) delivered[i] = await receiver.ReadAsync(timeout.Token);
        if (adapter is MassTransitAdapter)
        {
            // Native delivery commits after the broker publish completes. Include durable completion, not merely consumer arrival.
            while (true) { try { await adapter.VerifyDispatched(messages.Length); break; } catch (InvalidOperationException) { await Task.Delay(1, timeout.Token); } }
        }
        return delivered;
    }
}
