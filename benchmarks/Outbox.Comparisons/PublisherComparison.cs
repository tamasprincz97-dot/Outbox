using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using MassTransit;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Princz.Outbox;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.RabbitMq;

namespace Outbox.Comparisons;

/// <summary>Stored bytes through confirmed publish and consumer arrival, over RabbitMQ, MassTransit, Kafka and NATS. Database work is excluded.</summary>
internal static class PublisherComparison
{
    internal static async Task Run(int samples, int iterations, string output)
    {
        Directory.CreateDirectory(output);
        MessageTypeHelper.Add(1, typeof(ComparisonMessage));
        var rows = new List<object>();
        // -batch: the publisher's own batch path, one PublishBatchAsync per operation. The other rows publish message by message.
        foreach (var (direct, parallelism, batch) in new[] { (false, 4, false), (true, 4, false), (true, 16, false), (true, 16, true), (true, 64, false) })
        {
            var receiver = System.Threading.Channels.Channel.CreateUnbounded<ComparisonMessage>();
            IBusControl? bus = null;
            IConnection? connection = null;
            IChannel? reader = null;
            RabbitMqOutboxPublisher? rawPublisher = null;
            IOutboxPublisher publisher;
            var name = (direct ? "RabbitMQ.Client-confirmed-raw" : "MassTransit-confirmed-envelope") + (batch ? "-batch" : "") + $"-p{parallelism}";
            try
            {
                if (direct)
                {
                    connection = await new ConnectionFactory
                    {
                        Uri = new Uri(Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_AMQP") ?? "amqp://compare:compare@localhost:55672/")
                    }.CreateConnectionAsync();
                    reader = await connection.CreateChannelAsync();
                    await reader.QueueDeclareAsync("outbox-publisher-direct", durable: true, exclusive: false, autoDelete: false);
                    await reader.QueuePurgeAsync("outbox-publisher-direct");
                    var consumer = new AsyncEventingBasicConsumer(reader);
                    consumer.ReceivedAsync += async (_, args) =>
                    {
                        var message = JsonSerializer.Deserialize<ComparisonMessage>(args.Body.Span, Program.Json)
                            ?? throw new InvalidOperationException("Null direct message");
                        await receiver.Writer.WriteAsync(message);
                    };
                    await reader.BasicConsumeAsync("outbox-publisher-direct", autoAck: true, consumer);
                    rawPublisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                        new RabbitMqOutboxPublisherOptions { RoutingKey = "outbox-publisher-direct", ChannelCount = 4 });
                    publisher = rawPublisher;
                }
                else
                {
                    bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
                    {
                        BrokerComparison.ConfigureHost(cfg);
                        cfg.ReceiveEndpoint("outbox-publisher-mt", e =>
                        {
                            e.PrefetchCount = 100; e.ConcurrentMessageLimit = 1; e.PurgeOnStartup = true; e.AutoDelete = true;
                            e.Handler<ComparisonMessage>(async context => await receiver.Writer.WriteAsync(context.Message));
                        });
                    });
                    await bus.StartAsync();
                    publisher = new MassTransitOutboxPublisher(bus, new SystemTextJsonOutboxSerializer(Program.Json));
                }
                await MeasureRow(name, publisher, receiver.Reader, parallelism, batch, samples, iterations, rows, output);
            }
            finally
            {
                if (rawPublisher is not null) await rawPublisher.DisposeAsync();
                if (reader is not null) { await reader.QueueDeleteAsync("outbox-publisher-direct"); await reader.DisposeAsync(); }
                if (connection is not null) await connection.DisposeAsync();
                if (bus is not null) await bus.StopAsync();
            }
        }
        // The library's Kafka and NATS publishers, each with its own topic or stream and raw consumer, started for the row.
        foreach (var (name, endpointFor, parallelism, batch) in EndpointRows)
        {
            var receiver = System.Threading.Channels.Channel.CreateUnbounded<ComparisonMessage>();
            await using var endpoint = endpointFor(name, receiver.Writer);
            await endpoint.StartAsync();
            await MeasureRow(name, endpoint.Publisher, receiver.Reader, parallelism, batch, samples, iterations, rows, output);
        }
        await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(new
        {
            completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            boundary = "Already stored compact JSON -> concurrent publishes (the -p suffix) -> all confirmations and consumer arrival. No PostgreSQL, input serialization or buffer rent in timing. The -batch row makes one PublishBatchAsync call per operation with at most -p messages unconfirmed; its -p twin without -batch is the same limit message by message. RabbitMQ.Client rows send over four channels (a batch on one). Confluent.Kafka rows: KafkaOutboxPublisher at its defaults (acks=all, idempotence, linger.ms 5), one-partition topic; -linger0 sets linger.ms 0. NATS.JetStream rows: NatsOutboxPublisher, a core request per message answered by a JetStream PubAck, one connection.",
            durability = "RabbitMQ: persistent messages, durable queues, broker confirms; direct uses mandatory routing. Direct routes to its queue; MT publishes its normal envelope through message-type exchange. Kafka: one broker, replication 1, acks=all is a page-cache append without an fsync, except the -fsync row, whose topic has flush.messages=1. NATS: one server, file storage, replication 1, a PubAck is a page-cache write (sync_interval 2 min). RabbitMQ classic queue confirms can precede fsync. The Kafka -fsync row varies Kafka's flush policy. These rows do not establish equivalent crash durability.",
            allocation = "Process-wide GC.GetTotalAllocatedBytes(true), producer AND consumer allocations; excludes native (librdkafka) and broker memory.",
            limitations = "Transport replacement tradeoff, not equivalent wire contracts: direct raw JSON and simple receivers (RabbitMQ consumer, Kafka consumer assigned to the partition, NATS ordered consumer) vs MT envelope and MT consumer pipeline. One row active at a time; sequential row order; local Docker shared host; one broker node each. Not a universal transport ranking."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    // -linger0: linger.ms 0 instead of librdkafka's 5 ms. -fsync: a topic with flush.messages=1, so an ack waits for a disk flush.
    private static readonly (string Name, Func<string, ChannelWriter<ComparisonMessage>, IComparisonEndpoint> EndpointFor, int Parallelism, bool Batch)[] EndpointRows =
    [
        ("Confluent.Kafka-confirmed-raw-p16", (name, received) => new KafkaEndpoint(name, received), 16, false),
        ("Confluent.Kafka-confirmed-raw-batch-p16", (name, received) => new KafkaEndpoint(name, received), 16, true),
        ("Confluent.Kafka-confirmed-raw-p64", (name, received) => new KafkaEndpoint(name, received), 64, false),
        ("Confluent.Kafka-confirmed-raw-linger0-p16", (name, received) => new KafkaEndpoint(name, received, lingerMs: 0), 16, false),
        ("Confluent.Kafka-confirmed-raw-linger0-batch-p16", (name, received) => new KafkaEndpoint(name, received, lingerMs: 0), 16, true),
        ("Confluent.Kafka-confirmed-raw-fsync-batch-p16", (name, received) => new KafkaEndpoint(name, received, fsync: true), 16, true),
        ("NATS.JetStream-confirmed-raw-p4", (name, received) => new NatsEndpoint(name, received), 4, false),
        ("NATS.JetStream-confirmed-raw-p16", (name, received) => new NatsEndpoint(name, received), 16, false),
        ("NATS.JetStream-confirmed-raw-batch-p16", (name, received) => new NatsEndpoint(name, received), 16, true),
        ("NATS.JetStream-confirmed-raw-p64", (name, received) => new NatsEndpoint(name, received), 64, false),
    ];

    private static async Task MeasureRow(string name, IOutboxPublisher publisher, ChannelReader<ComparisonMessage> receiver, int parallelism, bool batch,
        int samples, int iterations, List<object> rows, string output)
    {
        foreach (var bytes in new[] { 512, 8192, 51200 })
            foreach (var batchSize in new[] { 1, 100 })
            {
                for (var warm = 0; warm < 3; warm++)
                    await Operation(publisher, Program.CreateMessages(batchSize, bytes), receiver, parallelism, batch);
                for (var sample = 0; sample < samples; sample++)
                {
                    var times = new double[iterations]; long allocated = 0;
                    for (var iteration = 0; iteration < iterations; iteration++)
                    {
                        var input = Program.CreateMessages(batchSize, bytes);
                        // Identical stored input and concurrency. Wire formats and receiver frameworks differ.
                        var stored = input.Select(m => new OutboxStoredMessage(m.OutboxMessageId, 1,
                            JsonSerializer.SerializeToUtf8Bytes(m, Program.Json), 0, OutboxContentFormat.Json, OutboxContentEncoding.None)).ToArray();
                        // The dispatcher rents its result array, so it is made outside the clock here.
                        var results = batch ? new OutboxPublishResult[stored.Length] : null;
                        var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
                        var delivered = await Publish(publisher, stored, receiver, parallelism, results);
                        times[iteration] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        allocated += GC.GetTotalAllocatedBytes(true) - before;
                        var expected = input.ToDictionary(x => x.OutboxMessageId, x => x.Data);
                        foreach (var message in delivered)
                            Program.Assert(expected.Remove(message.OutboxMessageId, out var data) && data == message.Data,
                                $"{name}: duplicate, unexpected identity or corrupt body");
                        Program.Assert(expected.Count == 0, $"{name}: missing messages");
                    }
                    Array.Sort(times);
                    var row = new { Library = name, Boundary = "stored-bytes-confirmed-publish-and-consumer-arrival", PayloadBytes = bytes,
                        BatchSize = batchSize, SampleNumber = sample, Iterations = iterations,
                        MessagesPerSecond = iterations * batchSize / (times.Sum() / 1000), MeanMilliseconds = times.Average(),
                        P95Milliseconds = times[(int)Math.Ceiling(iterations * .95) - 1], AllocatedBytesPerOperation = (double)allocated / iterations };
                    rows.Add(row);
                    Console.WriteLine($"{name} {bytes}B batch={batchSize} sample={sample}: {row.MessagesPerSecond:N0} msg/s, {row.AllocatedBytesPerOperation:N0} B/op");
                    await File.WriteAllTextAsync(Path.Combine(output, "samples.json"), JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
        Program.Assert(!receiver.TryRead(out _), $"{name}: unexpected extra message");
    }

    private static async Task Operation(IOutboxPublisher publisher, ComparisonMessage[] input, ChannelReader<ComparisonMessage> receiver, int parallelism, bool batch)
    {
        var messages = input.Select(m => new OutboxStoredMessage(m.OutboxMessageId, 1, JsonSerializer.SerializeToUtf8Bytes(m, Program.Json), 0, OutboxContentFormat.Json, OutboxContentEncoding.None)).ToArray();
        await Publish(publisher, messages, receiver, parallelism, batch ? new OutboxPublishResult[messages.Length] : null);
    }

    /// <summary>With <paramref name="results"/>, one call of the publisher's batch path; without, one publish per message.</summary>
    private static async Task<ComparisonMessage[]> Publish(IOutboxPublisher publisher, OutboxStoredMessage[] messages, ChannelReader<ComparisonMessage> receiver, int parallelism,
        OutboxPublishResult[]? results)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (results is not null)
        {
            await ((IOutboxBatchPublisher)publisher).PublishBatchAsync(messages, results, parallelism, deadline.Token);
            Program.Assert(Array.TrueForAll(results, static result => result.Status == OutboxPublishStatus.Published), "batch publish: a message was not confirmed");
        }
        else
        {
            await Parallel.ForAsync(0, messages.Length, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = deadline.Token },
                async (i, ct) => Program.Assert((await publisher.PublishAsync(messages[i], ct)).Status == OutboxPublishStatus.Published,
                    "publish: a message was not confirmed"));
        }
        var received = new ComparisonMessage[messages.Length];
        for (var i = 0; i < received.Length; i++) received[i] = await receiver.ReadAsync(deadline.Token);
        return received;
    }
}
