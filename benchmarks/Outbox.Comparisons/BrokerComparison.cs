using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Outbox.Comparisons;

/// <summary>Reading stored rows, publishing them with confirms, completing them and consumer arrival. Saving happens before the clock starts.</summary>
internal static class BrokerComparison
{
    internal const string RawQueue = "outbox-comparison-raw";
    internal static string AmqpUri => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@localhost:55672/";
    internal static readonly TimeSpan RecoveryPolling = TimeSpan.FromMilliseconds(500);
    private static readonly string Limitations = $"Libraries run in a fixed order with Princz first after three warm-up operations per cell. Saving is outside the clock, and consumer delivery wait is included. Rows do different work. PrinczDispatcher-*: atomic claim, concurrent confirmed publishes, one complete, called directly with no polling delay. Princz, EricksonLopez, SlimMessageBus and Wolverine: adapters that read, publish one message at a time through one MassTransit publisher with its envelope and consumer pipeline, then complete. The row named Wolverine is this adapter (LoadOutgoingAsync, that publisher, DeleteOutgoingAsync) and is not how Wolverine sends. Wolverine-native: its hot path after a commit. The clock covers FlushOutgoingMessagesAsync, the same raw consumer as PrinczDispatcher-*, and the rows being gone. It does no read, its RabbitMQ sender uses no publisher confirms by default (so a publish returns before the broker has accepted the message and the row is then deleted), and it publishes and deletes one message at a time inside the flush, one delete commit per message. Wolverine-native-confirmed: the same under ServerlessWithOutbox, which turns on confirms, tracking and mandatory publishing and deletes in one statement. Still no read. Wolverine-native-pass: rows with no owner, one on-demand RunDurabilityPassAsync per operation, ServerlessWithOutbox, OutboxStaleTime zero: read, confirmed publishes one at a time, one delete. It also runs the pass's other steps. This is the nearest row to a PrinczDispatcher-* cycle in work and guarantees. Wolverine-native-recovery: rows with no owner read, sent and deleted by its durability agent in Solo mode, unconfirmed, one delete commit per message, ScheduledJobPollingTime {RecoveryPolling.TotalMilliseconds} ms and ScheduledJobFirstExecution 0. Each operation starts just after a poll, so its clock holds about one polling interval, which PrinczDispatcher-* do not pay. Faster polling sends duplicates: its recovery commands run concurrently and two polls can load a row before either reassigns it, seen at 10, 50 and 100 ms. Wolverine-native and Wolverine-native-recovery run in Solo, not the default Balanced, so no leader election runs during measurement. *-asynccommit: dispatch writes on a source with synchronous_commit=off, saves on the durable source. Wolverine's flush writes nothing through its store except the deletes, so its saves stay on the caller's durable transaction. A PostgreSQL crash can forget recent dispatch writes and send those messages again: see --crash in README.md. MassTransit's delivery service wakes at commit, so its clock starts slightly after delivery begins. MassTransit and Wolverine-native-* completion is observed by PostgreSQL polling inside Operation; other adapters await their ack directly. GC allocation includes both producer and consumer in one process, and Wolverine-native-recovery's background polling; retained/native/server memory unmeasured.";
    internal static void ConfigureHost(IRabbitMqBusFactoryConfigurator cfg)
    {
        var address = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_RABBITMQ") ?? "rabbitmq://localhost:55672/";
        cfg.Host(new Uri(address), h => { h.Username("compare"); h.Password("compare"); h.PublisherConfirmation = true; });
    }
    internal static async Task Run(int samples, int iterations, string output)
    {
        Directory.CreateDirectory(output);
        await using var db = NpgsqlDataSource.Create(Program.ConnectionString);
        await using var asyncDb = Program.CreateAsyncCommitSource();
        var received = Channel.CreateUnbounded<ComparisonMessage>(new UnboundedChannelOptions { SingleReader = true });
        var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            ConfigureHost(cfg);
            cfg.ReceiveEndpoint("outbox-comparison-receiver", e =>
            {
                e.PrefetchCount = 100; e.ConcurrentMessageLimit = 1; e.AutoDelete = true;
                e.PurgeOnStartup = true;
                e.Handler<ComparisonMessage>(async context => await received.Writer.WriteAsync(context.Message, context.CancellationToken));
            });
        });
        await bus.StartAsync();
        await using var rawConnection = await new ConnectionFactory { Uri = new Uri(AmqpUri) }.CreateConnectionAsync();
        await using var rawReader = await rawConnection.CreateChannelAsync();
        await rawReader.QueueDeclareAsync(RawQueue, durable: true, exclusive: false, autoDelete: false);
        await rawReader.QueuePurgeAsync(RawQueue);
        var rawConsumer = new AsyncEventingBasicConsumer(rawReader);
        rawConsumer.ReceivedAsync += async (_, delivery) => await received.Writer.WriteAsync(JsonSerializer.Deserialize<ComparisonMessage>(delivery.Body.Span, Program.Json)!);
        await rawReader.BasicConsumeAsync(RawQueue, autoAck: true, rawConsumer);
        await using var rawPublisher = await RabbitMqOutboxPublisher.CreateAsync(rawConnection, new RabbitMqOutboxPublisherOptions { RoutingKey = RawQueue, ChannelCount = 4 });
        OutboxDispatcher Dispatcher(IOutboxStore store, int batchSize, int parallelism) => new(store, rawPublisher, Options.Create(new OutboxOptions { OutboxProcessorBatchSize = batchSize, OutboxProcessorMaxParalleism = parallelism }), NullLogger<OutboxDispatcher>.Instance);
        Adapter[] adapters =
        [
            new PrinczAdapter(db, name: "PrinczDispatcher-p4", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 4)),
            new PrinczAdapter(db, name: "PrinczDispatcher-p64", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 64)),
            new PrinczAdapter(db, customStore: new NpgsqlOutboxStore(asyncDb), name: "PrinczDispatcher-p64-asynccommit", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 64)),
            new PrinczAdapter(db), new EricksonAdapter(db), new SlimAdapter(db), new WolverineAdapter(db, true), new MassTransitAdapter(db, true),
            new WolverineNativeAdapter(db, WolverineNativeMode.Flush, "Wolverine-native"),
            new WolverineNativeAdapter(db, WolverineNativeMode.Flush, "Wolverine-native-asynccommit", asyncDb),
            new WolverineNativeAdapter(db, WolverineNativeMode.Confirmed, "Wolverine-native-confirmed"),
            new WolverineNativeAdapter(db, WolverineNativeMode.Pass, "Wolverine-native-pass"),
            new WolverineNativeAdapter(db, WolverineNativeMode.Recovery, "Wolverine-native-recovery"),
        ];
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
                            for (var warm = 0; warm < 3; warm++) { var seed = Program.CreateMessages(batchSize, payloadBytes); await a.Write(seed, true); await Operation(a, seed, received.Reader, bus); }
                            await a.Reset();
                            for (var sample = 0; sample < samples; sample++)
                            {
                                var times = new double[iterations]; long allocated = 0;
                                for (var i = 0; i < iterations; i++)
                                {
                                    // Input generation and identity checks stay outside the measured transaction/delivery work.
                                    var messages = Program.CreateMessages(batchSize, payloadBytes);
                                    await a.Write(messages, true);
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
                                var row = new { Library = a.Name, Boundary = a.BrokerBoundary, PayloadBytes = payloadBytes, BatchSize = batchSize, SampleNumber = sample, Iterations = iterations, ElapsedSeconds = elapsed, MessagesPerSecond = iterations * batchSize / elapsed, MeanMilliseconds = times.Average(), P95Milliseconds = times[(int)Math.Ceiling(iterations * .95) - 1], AllocatedBytesPerOperation = (double)allocated / iterations, SortedLatencyMilliseconds = times };
                                raw.Add(row); Console.WriteLine($"{a.Name,-16} payload={payloadBytes,4} batch={batchSize,3} sample={sample} {row.MessagesPerSecond,9:N0} msg/s {row.MeanMilliseconds,7:N3} ms/op {row.AllocatedBytesPerOperation,12:N0} B/op");
                                await File.WriteAllTextAsync(Path.Combine(output, "samples.json"), JsonSerializer.Serialize(raw, new JsonSerializerOptions { WriteIndented = true }));
                                await a.Reset();
                            }
                        }
                }
                finally { await a.DisposeAsync(); }
            }
            Program.Assert(!received.Reader.TryRead(out _), "Unexpected duplicate delivery after benchmark");
            await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(new { completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, publisher = "Adapter rows: MassTransit8.5.7 RabbitMQ confirms enabled, persistent default messages, durable default queue/exchanges. PrinczDispatcher-*: RabbitMqOutboxPublisher, confirmed, persistent. Wolverine-native-*: its own RabbitMqSender, persistent, with confirms only where stated in limitations", rabbitmq = "rabbitmq:4-alpine", mode = $"PrinczDispatcher-* run the real OutboxDispatcher and RabbitMqOutboxPublisher; MassTransit uses its native EF bus-outbox delivery service; Wolverine-native-* run a real Wolverine host with UseRabbitMq and a durable outbox route to the raw queue; Princz, EricksonLopez, SlimMessageBus and Wolverine are single-dispatcher storage adapters over a common MassTransit RabbitMQ publisher, so they do not rank those libraries' native dispatchers. Wolverine-native-recovery polls every {RecoveryPolling.TotalMilliseconds} ms", correctness = "Every measured transaction: exact count, unique expected application message IDs, exact Data equality; pending count zero after operation", limitations = Limitations }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { await bus.StopAsync(); }
    }
    private static async Task<ComparisonMessage[]> Operation(Adapter adapter, ComparisonMessage[] messages, ChannelReader<ComparisonMessage> receiver, IPublishEndpoint publisher)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await adapter.Dispatch(publisher, messages.Length, timeout.Token);
        var delivered = new ComparisonMessage[messages.Length]; for (var i = 0; i < delivered.Length; i++) delivered[i] = await receiver.ReadAsync(timeout.Token);
        if (adapter is MassTransitAdapter or WolverineNativeAdapter)
        {
            // Native delivery commits after the broker publish completes. Include durable completion, not merely consumer arrival.
            while (true) { try { await adapter.VerifyDispatched(messages.Length); break; } catch (InvalidOperationException) { await Task.Delay(1, timeout.Token); } }
        }
        return delivered;
    }
}
