using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Transport.RabbitMq;

namespace Outbox.Comparisons;

/// <summary>Reading stored rows, publishing them with confirms, completing them and consumer arrival. Saving happens before the clock starts.</summary>
internal static class BrokerComparison
{
    // Not a Delay: on Windows even Delay(1) waits a whole timer tick, about 15 ms, which would land in this row's clock.
    private static async Task WaitForCompletion(Adapter adapter, int batchSize)
    {
        while (true) { try { await adapter.VerifyDispatched(batchSize); return; } catch (InvalidOperationException) { await Task.Yield(); } }
    }
    internal const string RawQueue = "outbox-comparison-raw";
    internal static string AmqpUri => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@localhost:55672/";
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);
    private const string Limitations = "Each row is initialized, measured and disposed on its own, in a fixed order with Princz first, after a warm-up by time per cell (at least 2 s, then until the operations of the last second are within 2% of the second before, at most 10 s; each cap reached is printed). Saving is outside the clock, and consumer delivery wait is included. Every row's consumer reads the delivery's id and compares its data with a Utf8JsonReader instead of building a message, and reads deliveries without a token; each row keeps one token source, armed for each operation, as a worker keeps one stopping token. Rows do different work. PrinczDispatcher-*: one transaction that reads with FOR UPDATE SKIP LOCKED, concurrent confirmed publishes while it holds the row locks, then saves the outcomes and commits; called directly with no polling delay. Their store reads and saves on the dispatch data source README.md documents (UseOutboxDispatchSettings: No Reset On Close, a warm pool of its own), while their saving before the clock stays on the shared source; the Wolverine rows keep their default data source. PrinczDispatcher-p4, -p16 and -p64 run the defaults: the dispatcher publishes message by message over four channels through its own in-flight window, at most -p unconfirmed. *-batch turn on OutboxOptions.BatchPublish, so each batch goes to the RabbitMQ publisher's batch path: one channel, sends back to back, confirmations read together. Each row keeps one dispatcher per batch size, as a worker keeps one. PrinczDispatcher-p16-deleteinline uses OutboxCompletion.DeleteInline: it deletes rows up to 2,000 stored payload bytes and marks larger rows. PrinczDispatcher-p64-delete and -p16-delete: the same as -p64 and -p16 with OutboxCompletion.DeleteMessage, so the save deletes the published rows as the Wolverine rows do instead of marking them processed; every other PrinczDispatcher-* row without delete in its name pins OutboxCompletion.MarkProcessed, the library default since 0.1.1 (0.1.0 defaulted to DeleteMessage). PrinczDispatcher-p16 is the row with the shipped defaults (parallelism 16, four channels, message by message, MarkProcessed); PrinczDispatcher-p16-delete is the DeleteMessage opt-in. PrinczDispatcher-kafka-* and -nats-*: the same dispatcher at -p16 over KafkaOutboxPublisher (acks=all, idempotence, linger.ms 0, the publisher's default since 53766ab; -linger0 sets linger.ms 0 explicitly, so it now runs the same settings as the row without it; a one-partition topic and a consumer assigned to it) and NatsOutboxPublisher (JetStream PubAck, file storage, an ordered consumer). PrinczDispatcher-kafkadekaf-*: the same over KafkaDekafOutboxPublisher (Dekaf, acks=all, idempotence, a linger of 0 ms), so each pairs with the -kafka and -kafka-linger0 rows of its shape. One broker node each with replication 1. The default Kafka and NATS acknowledgements and RabbitMQ classic queue confirms can arrive before fsync. Their consumers run only during their own row. Princz, EricksonLopez, SlimMessageBus and Wolverine: adapters that read, publish one message at a time through one MassTransit publisher with its envelope and consumer pipeline, then complete. The row named Wolverine is this adapter (LoadOutgoingAsync, that publisher, DeleteOutgoingAsync) and is not how Wolverine sends. Wolverine-native: its hot path after a commit. The clock covers FlushOutgoingMessagesAsync, the same raw consumer as PrinczDispatcher-*, and the rows being gone. It does no read, its RabbitMQ sender uses no publisher confirms by default (so a publish returns before the broker has accepted the message and the row is then deleted), and it publishes and deletes one message at a time inside the flush, one delete commit per message. Its durability agent stays on at the default 5 second poll, so that polling is in its allocations and may land in its clock. Wolverine-native-confirmed: a flush under ServerlessWithOutbox, a different code path, which turns on confirms, tracking and mandatory publishing and deletes in one statement. Still no read. Wolverine-native-pass: rows with no owner, one on-demand RunDurabilityPassAsync per operation, ServerlessWithOutbox, OutboxStaleTime zero: read, confirmed publishes one at a time, one delete. It also runs the pass's other steps. This is the nearest row to a PrinczDispatcher-* cycle in work, but its guarantees differ: it does not lock rows, and relies on a store lock where PrinczDispatcher-* hold row locks in an open transaction. Its background durability agent is not a row: its clock locks to the polling interval, so it would measure a timer, and polling at 10, 50 and 100 ms sent duplicates. Wolverine-native runs in Solo, not the default Balanced, so no leader election runs during measurement. *-asynccommit: dispatch writes on a source with synchronous_commit=off, saves on the durable source. Wolverine's flush writes nothing through its store except the deletes, so its saves stay on the caller's durable transaction. A PostgreSQL crash can forget recent dispatch writes and send those messages again: see --crash in README.md. MassTransit's delivery service wakes at commit, so its clock starts slightly after delivery begins. MassTransit completion is observed by PostgreSQL polling inside Operation, whose round trips and allocations count against it; other rows have completed when Dispatch returns. GC allocation includes both producer and consumer in one process; retained/native/server memory unmeasured.";
    internal static void ConfigureHost(IRabbitMqBusFactoryConfigurator cfg)
    {
        var address = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_RABBITMQ") ?? "rabbitmq://localhost:55672/";
        cfg.Host(new Uri(address), h => { h.Username("compare"); h.Password("compare"); h.PublisherConfirmation = true; });
    }
    internal static async Task Run(int samples, int iterations, string output)
    {
        var payloads = Program.ReadSizes("OUTBOX_COMPARISON_BROKER_PAYLOADS", [512, 8192], 512, 16384);
        var batchSizes = Program.ReadSizes("OUTBOX_COMPARISON_BROKER_BATCH_SIZES", [1, 100], 1, OutboxOptions.MaxBatchSize);
        Directory.CreateDirectory(output);
        await using var db = NpgsqlDataSource.Create(Program.ConnectionString);
        await using var asyncDb = Program.CreateAsyncCommitSource();
        await Program.AssertCommitModes(db, asyncDb);
        // Decision O-2: Princz dispatchers on the documented dispatch source, the Wolverine rows on their default.
        // A selection without PrinczDispatcher rows gets plain placeholders it never uses, so the other rows still run where
        // UseOutboxDispatchSettings fails: under Npgsql 11, which Wolverine 7 brings, it throws MissingMethodException
        // (NpgsqlConnectionStringBuilder.Multiplexing is gone).
        var needsDispatch = Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_LIBRARIES") is not { Length: > 0 } selection
            || selection.Contains("PrinczDispatcher", StringComparison.OrdinalIgnoreCase);
        await using var dispatchDb = needsDispatch ? await Program.CreateDispatchSource(asyncCommit: false) : NpgsqlDataSource.Create(Program.ConnectionString);
        await using var asyncDispatchDb = needsDispatch ? await Program.CreateDispatchSource(asyncCommit: true) : NpgsqlDataSource.Create(Program.ConnectionString);
        var expected = new ExpectedData();
        var received = Channel.CreateUnbounded<Delivery>(new UnboundedChannelOptions { SingleReader = true });
        var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            ConfigureHost(cfg);
            cfg.ReceiveEndpoint("outbox-comparison-receiver", e =>
            {
                e.PrefetchCount = 100; e.ConcurrentMessageLimit = 1; e.AutoDelete = true;
                e.PurgeOnStartup = true;
                e.Handler<ComparisonMessage>(context => { received.Writer.TryWrite(new Delivery(context.Message.OutboxMessageId, expected.Matches(context.Message.Data))); return Task.CompletedTask; });
            });
        });
        await bus.StartAsync();
        await using var rawConnection = await new ConnectionFactory { Uri = new Uri(AmqpUri) }.CreateConnectionAsync();
        var rabbitMqVersion = rawConnection.ServerProperties?.TryGetValue("version", out var version) == true && version is byte[] bytes
            ? Encoding.UTF8.GetString(bytes) : null;
        await using var rawReader = await rawConnection.CreateChannelAsync();
        await rawReader.QueueDeclareAsync(RawQueue, durable: true, exclusive: false, autoDelete: false);
        await rawReader.QueuePurgeAsync(RawQueue);
        var rawConsumer = new AsyncEventingBasicConsumer(rawReader);
        rawConsumer.ReceivedAsync += (_, delivery) => { received.Writer.TryWrite(Delivery.Read(delivery.Body.Span, expected)); return Task.CompletedTask; };
        await rawReader.BasicConsumeAsync(RawQueue, autoAck: true, rawConsumer);
        await using var rawPublisher = await RabbitMqOutboxPublisher.CreateAsync(rawConnection, new RabbitMqOutboxPublisherOptions { RoutingKey = RawQueue, ChannelCount = 4 });
        OutboxDispatcher Dispatcher(IOutboxStore store, int batchSize, int parallelism, bool batch = false, IOutboxPublisher? publisher = null) => new(store, publisher ?? rawPublisher, Options.Create(new OutboxOptions { BatchSize = batchSize, PublishParallelism = parallelism, BatchPublish = batch }), NullLogger<OutboxDispatcher>.Instance);
        // MarkProcessed is the library default (since 0.1.1); pinned anyway, so only the rows with delete in their name delete
        // and each row keeps its meaning if the default moves again.
        NpgsqlPooledOutboxStore DispatchStore() => new(dispatchDb) { Completion = OutboxCompletion.MarkProcessed };
        // Started in Initialize and disposed after their row; each dispatcher is made at the row's first operation, after the start.
        var kafka = new KafkaEndpoint("PrinczDispatcher-kafka-p16", received.Writer, expected);
        var kafkaBatch = new KafkaEndpoint("PrinczDispatcher-kafka-p16-batch", received.Writer, expected);
        var kafkaLinger0Single = new KafkaEndpoint("PrinczDispatcher-kafka-linger0-p16", received.Writer, expected, lingerMs: 0);
        var kafkaLinger0 = new KafkaEndpoint("PrinczDispatcher-kafka-linger0-p16-batch", received.Writer, expected, lingerMs: 0);
        // Both publishers linger 0 ms by default (the Confluent one since 53766ab), so the -linger0 rows run the same settings as
        // the rows without it, and the Dekaf rows pair with either.
        var kafkaDekaf = new KafkaEndpoint("PrinczDispatcher-kafkadekaf-p16", received.Writer, expected, dekaf: true);
        var kafkaDekafBatch = new KafkaEndpoint("PrinczDispatcher-kafkadekaf-p16-batch", received.Writer, expected, dekaf: true);
        var nats = new NatsEndpoint("PrinczDispatcher-nats-p16", received.Writer, expected);
        var natsBatch = new NatsEndpoint("PrinczDispatcher-nats-p16-batch", received.Writer, expected);
        const string KafkaBoundary = "stored-rows-read-confirmed-kafka-acks-all-and-consumer", NatsBoundary = "stored-rows-read-confirmed-jetstream-puback-and-consumer";
        Adapter[] adapters =
        [
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-p4", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 4)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-p16", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16)),
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(dispatchDb) { Completion = OutboxCompletion.DeleteInline }, name: "PrinczDispatcher-p16-deleteinline", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-p16-batch", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, batch: true)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-p64", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 64)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-p64-batch", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 64, batch: true)),
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(asyncDispatchDb) { Completion = OutboxCompletion.MarkProcessed }, name: "PrinczDispatcher-p64-asynccommit", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 64)),
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(dispatchDb) { Completion = OutboxCompletion.DeleteMessage }, name: "PrinczDispatcher-p64-delete", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 64)),
            // The DeleteMessage opt-in end to end (PublishParallelism 16, four channels, message by message): the same as
            // PrinczDispatcher-p16 except the completion mode. A supporting row of gates.py's O3-endtoend; the required row is
            // PrinczDispatcher-p16, which measures the shipped defaults.
            new PrinczAdapter(db, customStore: new NpgsqlPooledOutboxStore(dispatchDb) { Completion = OutboxCompletion.DeleteMessage }, name: "PrinczDispatcher-p16-delete", dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-kafka-p16", endpoint: kafka, brokerBoundary: KafkaBoundary, dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, publisher: kafka.Publisher)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-kafka-p16-batch", endpoint: kafkaBatch, brokerBoundary: KafkaBoundary, dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, batch: true, publisher: kafkaBatch.Publisher)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-kafka-linger0-p16", endpoint: kafkaLinger0Single, brokerBoundary: KafkaBoundary, dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, publisher: kafkaLinger0Single.Publisher)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-kafka-linger0-p16-batch", endpoint: kafkaLinger0, brokerBoundary: KafkaBoundary, dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, batch: true, publisher: kafkaLinger0.Publisher)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-kafkadekaf-p16", endpoint: kafkaDekaf, brokerBoundary: KafkaBoundary, dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, publisher: kafkaDekaf.Publisher)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-kafkadekaf-p16-batch", endpoint: kafkaDekafBatch, brokerBoundary: KafkaBoundary, dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, batch: true, publisher: kafkaDekafBatch.Publisher)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-nats-p16", endpoint: nats, brokerBoundary: NatsBoundary, dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, publisher: nats.Publisher)),
            new PrinczAdapter(db, customStore: DispatchStore(), name: "PrinczDispatcher-nats-p16-batch", endpoint: natsBatch, brokerBoundary: NatsBoundary, dispatcher: (store, batchSize) => Dispatcher(store, batchSize, 16, batch: true, publisher: natsBatch.Publisher)),
            new PrinczAdapter(db), new EricksonAdapter(db), new SlimAdapter(db), new WolverineAdapter(db, true), new MassTransitAdapter(db, true),
            new WolverineNativeAdapter(db, WolverineNativeMode.Flush, "Wolverine-native"),
            new WolverineNativeAdapter(db, WolverineNativeMode.Flush, "Wolverine-native-asynccommit", asyncDb),
            new WolverineNativeAdapter(db, WolverineNativeMode.Confirmed, "Wolverine-native-confirmed"),
            new WolverineNativeAdapter(db, WolverineNativeMode.Pass, "Wolverine-native-pass"),
        ];
        adapters = Program.FilterAdapters(adapters);
        var raw = new List<object>();
        // Kept across operations, so the clock holds no array of the harness.
        var delivered = new Delivery[batchSizes.Max()];
        try
        {
            foreach (var a in adapters)
            {
                // One source per row, as a worker has one stopping token; Operation arms it. Reading without a token lets the channel
                // reuse its waiter, so a delivery that never comes instead completes the channel and fails the read.
                using var deadline = new CancellationTokenSource();
                using var stalled = deadline.Token.UnsafeRegister(static writer => ((ChannelWriter<Delivery>)writer!).TryComplete(new TimeoutException("A delivery did not arrive within the operation's limit")), received.Writer);
                try
                {
                    Console.WriteLine($"Initializing broker {a.Name}"); await a.Initialize();
                    foreach (var payloadBytes in payloads)
                    {
                        expected.Set(Program.CreateMessages(1, payloadBytes)[0].Data);
                        foreach (var batchSize in batchSizes)
                        {
                            await a.Reset();
                            await Program.WarmUpAsync($"{a.Name} {payloadBytes} B x {batchSize}", async () => { var seed = Program.CreateMessages(batchSize, payloadBytes); await a.Write(seed, true); await Operation(a, batchSize, received.Reader, bus, deadline, delivered); });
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
                                    await Operation(a, batchSize, received.Reader, bus, deadline, delivered);
                                    times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                                    allocated += GC.GetTotalAllocatedBytes(true) - before;
                                    var ids = messages.Select(x => x.OutboxMessageId).ToHashSet();
                                    foreach (var delivery in delivered.AsSpan(0, batchSize)) Program.Assert(delivery.Intact && ids.Remove(delivery.Id), $"{a.Name}: duplicate, unexpected identity or payload mismatch");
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
                }
                finally { await a.DisposeAsync(); }
            }
            // A late duplicate from an earlier row fails the next row's identity check, so only the last row needs this wait.
            await Task.Delay(TimeSpan.FromSeconds(2));
            Program.Assert(!received.Reader.TryRead(out _), "Unexpected duplicate delivery after benchmark");
            await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(new { completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, payloads, batchSizes, publisher = "Adapter rows: MassTransit8.5.12 RabbitMQ confirms enabled, persistent default messages, durable default queue/exchanges. PrinczDispatcher-*: RabbitMqOutboxPublisher, confirmed, persistent; PrinczDispatcher-kafka-*: KafkaOutboxPublisher, acks=all, idempotent; PrinczDispatcher-nats-*: NatsOutboxPublisher, JetStream PubAck. Wolverine-native-*: its own RabbitMqSender, persistent, with confirms only where stated in limitations", rabbitmq = rabbitMqVersion, mode = $"PrinczDispatcher-* run the real OutboxDispatcher and RabbitMqOutboxPublisher; MassTransit uses its native EF bus-outbox delivery service; Wolverine-native-* run a real Wolverine host with UseRabbitMq and a durable outbox route to the raw queue; Princz, EricksonLopez, SlimMessageBus and Wolverine are single-dispatcher storage adapters over a common MassTransit RabbitMQ publisher, so they do not rank those libraries' native dispatchers", loadedFrameworks = Program.LoadedFrameworks(), correctness = "Every measured transaction: exact count, unique expected application message IDs, exact Data equality; pending count zero after operation", limitations = Limitations }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { await bus.StopAsync(); }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask Operation(Adapter adapter, int count, ChannelReader<Delivery> receiver, IPublishEndpoint publisher, CancellationTokenSource deadline, Delivery[] delivered)
    {
        deadline.CancelAfter(OperationTimeout);
        await adapter.Dispatch(publisher, count, deadline.Token);
        for (var i = 0; i < count; i++) delivered[i] = await receiver.ReadAsync();
        // Its delivery service commits after the broker publish completes. Include durable completion, not merely consumer arrival.
        if (adapter is MassTransitAdapter) await WaitForCompletion(adapter, count).WaitAsync(deadline.Token);
        // Disarmed rather than reset: TryReset would also drop the registration that fails a stalled read.
        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
    }
}

/// <summary>
/// What a consumer reports of one delivery: its id, and whether its data was the cell's text. <see cref="Read"/> takes both
/// from the body with a <see cref="Utf8JsonReader"/>, so a consumer allocates nothing per delivery and B/op shows the sender.
/// </summary>
internal readonly record struct Delivery(Guid Id, bool Intact)
{
    internal static Delivery Read(ReadOnlySpan<byte> json, ExpectedData expected)
    {
        var reader = new Utf8JsonReader(json);
        Guid id = default; var intact = false;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
            if (reader.ValueTextEquals("outboxMessageId"u8)) { reader.Read(); id = reader.GetGuid(); }
            else if (reader.ValueTextEquals("data"u8)) { reader.Read(); intact = expected.Matches(ref reader); }
        }
        return new(id, intact);
    }
}

/// <summary>The data text every message of a cell carries (<see cref="Program.CreateMessages"/> repeats one text per size). Set outside the clock.</summary>
internal sealed class ExpectedData
{
    private volatile string _text = "";
    private volatile byte[] _utf8 = [];
    internal void Set(string text) { _utf8 = Encoding.UTF8.GetBytes(text); _text = text; }
    internal bool Matches(string text) => text == _text;
    internal bool Matches(ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(_utf8);
}
