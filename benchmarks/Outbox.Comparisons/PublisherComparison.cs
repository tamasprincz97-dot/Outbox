using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Princz.Outbox;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.RabbitMq;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using Amqp10 = RabbitMQ.AMQP.Client;

namespace Outbox.Comparisons;

/// <summary>Stored bytes through the dispatcher's publish path, confirmed publish and consumer arrival, over RabbitMQ, MassTransit, Kafka and NATS. Database work is excluded.</summary>
internal static class PublisherComparison
{
    // Which publisher a RabbitMQ row measures. Both direct routes send to one queue, read by one AMQP 0.9.1 consumer.
    private enum Route { MassTransit, Amqp091, Amqp10 }

    internal static async Task Run(int samples, int iterations, string output)
    {
        Directory.CreateDirectory(output);
        MessageTypeHelper.Add(1, typeof(ComparisonMessage));
        var rows = new List<object>();
        var expected = new ExpectedData();
        // -batch: OutboxOptions.BatchPublish, so the dispatcher hands each batch to the publisher's own batch path. The other rows publish message by message.
        // -zerocopy: RabbitMqOutboxPublisherOptions.ZeroCopyBody. Each such row follows its control, the row of the same name without it.
        foreach (var (route, parallelism, batch, zeroCopy) in new[]
        {
            (Route.MassTransit, 4, false, false), (Route.Amqp091, 4, false, false), (Route.Amqp091, 16, false, false), (Route.Amqp091, 16, false, true),
            (Route.Amqp091, 16, true, false), (Route.Amqp091, 16, true, true), (Route.Amqp091, 64, false, false),
            (Route.Amqp10, 16, false, false), (Route.Amqp10, 64, false, false),
        })
        {
            var name = route switch { Route.Amqp091 => "RabbitMQ.Client-confirmed-raw", Route.Amqp10 => "RabbitMQ.AMQP.Client-confirmed-raw", _ => "MassTransit-confirmed-envelope" }
                + (zeroCopy ? "-zerocopy" : "") + (batch ? "-batch" : "") + $"-p{parallelism}";
            if (!Selected(name)) continue;
            var receiver = Channel.CreateUnbounded<Delivery>(new UnboundedChannelOptions { SingleReader = true });
            IBusControl? bus = null;
            IConnection? connection = null;
            IChannel? reader = null;
            RabbitMqOutboxPublisher? rawPublisher = null;
            RabbitMqAmqp10OutboxPublisher? amqp10Publisher = null;
            IOutboxPublisher publisher;
            try
            {
                if (route != Route.MassTransit)
                {
                    var amqpUri = new Uri(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@localhost:55672/");
                    connection = await new ConnectionFactory { Uri = amqpUri }.CreateConnectionAsync();
                    reader = await connection.CreateChannelAsync();
                    await reader.QueueDeclareAsync("outbox-publisher-direct", durable: true, exclusive: false, autoDelete: false);
                    await reader.QueuePurgeAsync("outbox-publisher-direct");
                    var consumer = new AsyncEventingBasicConsumer(reader);
                    consumer.ReceivedAsync += (_, args) => { receiver.Writer.TryWrite(Delivery.Read(args.Body.Span, expected)); return Task.CompletedTask; };
                    await reader.BasicConsumeAsync("outbox-publisher-direct", autoAck: true, consumer);
                    if (route == Route.Amqp091)
                    {
                        rawPublisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                            new RabbitMqOutboxPublisherOptions { RoutingKey = "outbox-publisher-direct", ChannelCount = 4, ZeroCopyBody = zeroCopy });
                        publisher = rawPublisher;
                    }
                    else
                    {
                        // The same broker, port and queue over AMQP 1.0; the user and password come from the URI.
                        // The publisher opens and closes its own connection.
                        amqp10Publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(Amqp10.ConnectionSettingsBuilder.Create().Uri(amqpUri)
                                .SaslMechanism(Amqp10.SaslMechanism.Plain).ContainerId("outbox-comparisons").Build(),
                            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = "outbox-publisher-direct" });
                        publisher = amqp10Publisher;
                    }
                }
                else
                {
                    bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
                    {
                        BrokerComparison.ConfigureHost(cfg);
                        cfg.ReceiveEndpoint("outbox-publisher-mt", e =>
                        {
                            e.PrefetchCount = 100; e.ConcurrentMessageLimit = 1; e.PurgeOnStartup = true; e.AutoDelete = true;
                            e.Handler<ComparisonMessage>(context => { receiver.Writer.TryWrite(new Delivery(context.Message.OutboxMessageId, expected.Matches(context.Message.Data))); return Task.CompletedTask; });
                        });
                    });
                    await bus.StartAsync();
                    publisher = new MassTransitOutboxPublisher(bus, new SystemTextJsonOutboxSerializer(Program.Json));
                }
                await MeasureRow(name, publisher, receiver, expected, parallelism, batch, samples, iterations, rows, output);
            }
            finally
            {
                // A publisher that fails to close must not keep the queue for the next row, nor replace the row's own error.
                try
                {
                    if (rawPublisher is not null) await rawPublisher.DisposeAsync();
                    if (amqp10Publisher is not null) await amqp10Publisher.DisposeAsync();
                }
                catch (Exception ex) { Console.Error.WriteLine($"{name}: closing the publisher failed: {ex.Message}"); }
                if (reader is not null) { await reader.QueueDeleteAsync("outbox-publisher-direct"); await reader.DisposeAsync(); }
                if (connection is not null) await connection.DisposeAsync();
                if (bus is not null) await bus.StopAsync();
            }
        }
        // The library's Kafka and NATS publishers, each with its own topic or stream and raw consumer, started for the row.
        foreach (var (name, endpointFor, parallelism, batch) in EndpointRows)
        {
            if (!Selected(name)) continue;
            var receiver = Channel.CreateUnbounded<Delivery>(new UnboundedChannelOptions { SingleReader = true });
            await using var endpoint = endpointFor(name, receiver.Writer, expected);
            await endpoint.StartAsync();
            await MeasureRow(name, endpoint.Publisher, receiver, expected, parallelism, batch, samples, iterations, rows, output);
        }
        await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(new
        {
            completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, payloads = Payloads, runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            boundary = "Already stored compact JSON -> the real OutboxDispatcher over an in-memory store (no PostgreSQL), so the clock holds its batch copy, outcome bookkeeping and publish path: message by message through its in-flight window, at most -p unconfirmed, over four channels for the direct route; the AMQP 1.0 rows (RabbitMQ.AMQP.Client) await the broker's outcome per message on one sender link; -batch sets OutboxOptions.BatchPublish, so a batch of more than one is one PublishBatchAsync call on one channel with at most -p unconfirmed, and a batch of one takes the single call -> all confirmations and consumer arrival. No input serialization in timing. Each cell warms up by time: at least 2 s, then until two seconds agree within 2%, at most 10 s. Confluent.Kafka rows: KafkaOutboxPublisher at its defaults (acks=all, idempotence, linger.ms 5), one-partition topic; -linger0 sets linger.ms 0. Dekaf rows: KafkaDekafOutboxPublisher at its defaults (acks=all, idempotence, a linger of 0 ms) on the same kind of topic, read by the same Confluent consumer; -linger5 sets a linger of 5 ms, which the Dekaf -fsync row also has, as its Confluent pair does. NATS.JetStream rows: NatsOutboxPublisher, a core request per message answered by a JetStream PubAck, one connection.",
            durability = "RabbitMQ: persistent messages, durable queues, broker confirms; direct uses mandatory routing. Direct routes to its queue; MT publishes its normal envelope through message-type exchange. Kafka: one broker, replication 1, acks=all is a page-cache append without an fsync, except the -fsync row, whose topic has flush.messages=1. NATS: one server, file storage, replication 1, a PubAck is a page-cache write (sync_interval 2 min). RabbitMQ classic queue confirms can precede fsync. The Kafka -fsync row varies Kafka's flush policy. These rows do not establish equivalent crash durability.",
            allocation = "Process-wide GC.GetTotalAllocatedBytes(true), producer AND consumer allocations; excludes native (librdkafka) and broker memory. The direct, Kafka and NATS consumers read the id and compare the data with a Utf8JsonReader, building no message; the MT consumer's pipeline deserializes as it always does.",
            limitations = "Transport replacement tradeoff, not equivalent wire contracts: direct raw JSON and simple receivers (RabbitMQ consumer, Kafka consumer assigned to the partition, NATS ordered consumer) vs MT envelope and MT consumer pipeline. One row active at a time; sequential row order; local Docker shared host; one broker node each. Not a universal transport ranking. The -zerocopy rows send each body from the dispatcher batch's pooled slab through RabbitMQ.Client's bodyOwner publish; their control rows send the same slab, which the client copies. The default payloads are 512, 8192 and 51200 bytes; larger ones are opt-in through OUTBOX_COMPARISON_PAYLOADS, are meant for the RabbitMQ rows and are not part of the CI allocation gate. At the default sizes a gain that grows with payload size shows more in E16 (benchmarks/Experiments/e16-body-owner) than here. This lane's in-memory store ends each batch at once, usually before the client has released its hold, so a -zerocopy row takes a new slab and a new hold object for nearly every batch; a store that saves over a round trip ends the batch later. Their allocation therefore depends on timing and says little about a real store. The RabbitMQ.AMQP.Client rows publish on a connection of their own, the RabbitMQ.Client rows on the connection the consumer uses. The RabbitMQ.AMQP.Client rows publish over AMQP 1.0 to the queue the RabbitMQ.Client rows use, read by the same AMQP 0.9.1 consumer; the broker converts each message. They send on one link, the RabbitMQ.Client rows on four channels."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    // OUTBOX_COMPARISON_PUBLISHERS selects rows by the start of their name, comma-separated ("Confluent.Kafka,Dekaf" for the
    // two Kafka clients alone); unset, every row runs. A selection needs only the brokers of its rows.
    private static readonly string[] SelectedPrefixes =
        Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_PUBLISHERS")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    // OUTBOX_COMPARISON_PAYLOADS sets the payload sizes in bytes, comma-separated (1 to 4,194,304 each); unset, 512, 8192 and 51200.
    private static readonly int[] Payloads = ReadPayloads(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_PAYLOADS"));

    private static int[] ReadPayloads(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting)) return [512, 8192, 51200];
        var sizes = setting.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size) ? size : 0)
            .ToArray();
        if (sizes.Length == 0 || sizes.Any(size => size is < 1 or > 4_194_304))
            throw new ArgumentException($"OUTBOX_COMPARISON_PAYLOADS={setting}: each size is a whole number of bytes from 1 to 4194304");
        return sizes;
    }

    private static bool Selected(string name) =>
        SelectedPrefixes.Length == 0 || SelectedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    // Confluent rows, -linger0: linger.ms 0 instead of librdkafka's 5 ms. -fsync: a topic with flush.messages=1, so an ack waits for a disk flush.
    private static readonly (string Name, Func<string, ChannelWriter<Delivery>, ExpectedData, IComparisonEndpoint> EndpointFor, int Parallelism, bool Batch)[] EndpointRows =
    [
        ("Confluent.Kafka-confirmed-raw-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected), 16, false),
        ("Confluent.Kafka-confirmed-raw-batch-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected), 16, true),
        ("Confluent.Kafka-confirmed-raw-p64", (name, received, expected) => new KafkaEndpoint(name, received, expected), 64, false),
        ("Confluent.Kafka-confirmed-raw-linger0-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected, lingerMs: 0), 16, false),
        ("Confluent.Kafka-confirmed-raw-linger0-batch-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected, lingerMs: 0), 16, true),
        ("Confluent.Kafka-confirmed-raw-fsync-batch-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected, fsync: true), 16, true),
        // The Dekaf publisher. Its client lingers 0 ms by default, so these pair with the Confluent -linger0 rows, and the
        // -linger5 rows with the plain Confluent rows. The -fsync row lingers 5 ms, as the Confluent -fsync row does.
        ("Dekaf-confirmed-raw-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected, dekaf: true), 16, false),
        ("Dekaf-confirmed-raw-batch-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected, dekaf: true), 16, true),
        ("Dekaf-confirmed-raw-p64", (name, received, expected) => new KafkaEndpoint(name, received, expected, dekaf: true), 64, false),
        ("Dekaf-confirmed-raw-linger5-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected, lingerMs: 5, dekaf: true), 16, false),
        ("Dekaf-confirmed-raw-linger5-batch-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected, lingerMs: 5, dekaf: true), 16, true),
        ("Dekaf-confirmed-raw-linger5-fsync-batch-p16", (name, received, expected) => new KafkaEndpoint(name, received, expected, lingerMs: 5, fsync: true, dekaf: true), 16, true),
        ("NATS.JetStream-confirmed-raw-p4", (name, received, expected) => new NatsEndpoint(name, received, expected), 4, false),
        ("NATS.JetStream-confirmed-raw-p16", (name, received, expected) => new NatsEndpoint(name, received, expected), 16, false),
        ("NATS.JetStream-confirmed-raw-batch-p16", (name, received, expected) => new NatsEndpoint(name, received, expected), 16, true),
        ("NATS.JetStream-confirmed-raw-p64", (name, received, expected) => new NatsEndpoint(name, received, expected), 64, false),
    ];

    private static async Task MeasureRow(string name, IOutboxPublisher publisher, Channel<Delivery> receiver, ExpectedData expected, int parallelism, bool batch,
        int samples, int iterations, List<object> rows, string output)
    {
        // The real dispatcher over an in-memory store, as the process lane runs it, so these rows measure its in-flight window
        // (or its batch path) rather than a fan-out of the harness's own.
        var store = new ProcessComparison.MemoryStore([]);
        // One source per row, armed per operation, as in the broker lane; a delivery that never comes completes the channel.
        using var deadline = new CancellationTokenSource();
        using var stalled = deadline.Token.UnsafeRegister(static writer => ((ChannelWriter<Delivery>)writer!).TryComplete(new TimeoutException("A delivery did not arrive within the operation's limit")), receiver.Writer);
        var delivered = new Delivery[100];
        foreach (var bytes in Payloads)
        {
            expected.Set(Program.CreateMessages(1, bytes)[0].Data);
            foreach (var batchSize in new[] { 1, 100 })
            {
                // One dispatcher per batch size, as a worker keeps one.
                var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { BatchSize = batchSize, PublishParallelism = parallelism, BatchPublish = batch }), NullLogger<OutboxDispatcher>.Instance);
                await Program.WarmUpAsync($"{name} {bytes} B x {batchSize}", async () =>
                {
                    store.Messages = Stored(Program.CreateMessages(batchSize, bytes));
                    await Publish(dispatcher, batchSize, receiver.Reader, deadline, delivered);
                });
                for (var sample = 0; sample < samples; sample++)
                {
                    var times = new double[iterations]; long allocated = 0;
                    for (var iteration = 0; iteration < iterations; iteration++)
                    {
                        var input = Program.CreateMessages(batchSize, bytes);
                        store.Messages = Stored(input);
                        var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
                        await Publish(dispatcher, batchSize, receiver.Reader, deadline, delivered);
                        times[iteration] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        allocated += GC.GetTotalAllocatedBytes(true) - before;
                        var ids = input.Select(x => x.OutboxMessageId).ToHashSet();
                        foreach (var delivery in delivered.AsSpan(0, batchSize))
                            Program.Assert(delivery.Intact && ids.Remove(delivery.Id), $"{name}: duplicate, unexpected identity or corrupt body");
                    }
                    Array.Sort(times);
                    var row = new { Library = name, Boundary = "stored-bytes-dispatched-confirmed-publish-and-consumer-arrival", PayloadBytes = bytes,
                        BatchSize = batchSize, SampleNumber = sample, Iterations = iterations,
                        MessagesPerSecond = iterations * batchSize / (times.Sum() / 1000), MeanMilliseconds = times.Average(),
                        P95Milliseconds = times[(int)Math.Ceiling(iterations * .95) - 1], AllocatedBytesPerOperation = (double)allocated / iterations };
                    rows.Add(row);
                    Console.WriteLine($"{name} {bytes}B batch={batchSize} sample={sample}: {row.MessagesPerSecond:N0} msg/s, {row.AllocatedBytesPerOperation:N0} B/op");
                    await File.WriteAllTextAsync(Path.Combine(output, "samples.json"), JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
        }
        Program.Assert(!receiver.Reader.TryRead(out _), $"{name}: unexpected extra message");
    }

    // Identical stored input for every row. Wire formats and receiver frameworks differ.
    private static OutboxStoredMessage[] Stored(ComparisonMessage[] input) =>
        [.. input.Select(m => new OutboxStoredMessage(m.OutboxMessageId, 1, JsonSerializer.SerializeToUtf8Bytes(m, Program.Json), 0, OutboxContentFormat.Json, OutboxContentEncoding.None))];

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask Publish(OutboxDispatcher dispatcher, int count, ChannelReader<Delivery> receiver, CancellationTokenSource deadline, Delivery[] delivered)
    {
        deadline.CancelAfter(BrokerComparison.OperationTimeout);
        var result = await dispatcher.DispatchAsync(deadline.Token);
        if (result.Acquired != count || result.Acknowledged != count) Program.Fail($"a message was not confirmed: {result}");
        for (var i = 0; i < count; i++) delivered[i] = await receiver.ReadAsync();
        // Disarmed rather than reset: TryReset would also drop the registration that fails a stalled read.
        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
    }
}
