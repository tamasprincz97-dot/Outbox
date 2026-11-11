using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using MassTransit;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Outbox.Comparisons;

/// <summary>Stored bytes through confirmed publish and consumer arrival. Database work is excluded.</summary>
internal static class PublisherComparison
{
    internal static async Task Run(int samples, int iterations, string output)
    {
        Directory.CreateDirectory(output);
        MessageTypeHelper.Add(1, typeof(ComparisonMessage));
        var rows = new List<object>();
        foreach (var (direct, parallelism) in new[] { (false, 4), (true, 4), (true, 64) })
        {
            var receiver = System.Threading.Channels.Channel.CreateUnbounded<ComparisonMessage>();
            IBusControl? bus = null;
            IConnection? connection = null;
            IChannel? reader = null;
            RabbitMqOutboxPublisher? rawPublisher = null;
            IOutboxPublisher publisher;
            var name = (direct ? "RabbitMQ.Client-confirmed-raw" : "MassTransit-confirmed-envelope") + $"-p{parallelism}";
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
                foreach (var bytes in new[] { 512, 8192, 51200 })
                    foreach (var batchSize in new[] { 1, 100 })
                    {
                        for (var warm = 0; warm < 3; warm++)
                            await Operation(publisher, Program.CreateMessages(batchSize, bytes), receiver.Reader, parallelism);
                        for (var sample = 0; sample < samples; sample++)
                        {
                            var times = new double[iterations]; long allocated = 0;
                            for (var iteration = 0; iteration < iterations; iteration++)
                            {
                                var input = Program.CreateMessages(batchSize, bytes);
                                // Identical stored input and concurrency. Wire formats and receiver frameworks differ.
                                var stored = input.Select(m => new OutboxStoredMessage(m.OutboxMessageId, 1,
                                    JsonSerializer.SerializeToUtf8Bytes(m, Program.Json), 0, OutboxContentFormat.Json, OutboxContentEncoding.None)).ToArray();
                                var before = GC.GetTotalAllocatedBytes(true); var start = Stopwatch.GetTimestamp();
                                var delivered = await Publish(publisher, stored, receiver.Reader, parallelism);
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
                Program.Assert(!receiver.Reader.TryRead(out _), $"{name}: unexpected extra message");
            }
            finally
            {
                if (rawPublisher is not null) await rawPublisher.DisposeAsync();
                if (reader is not null) { await reader.QueueDeleteAsync("outbox-publisher-direct"); await reader.DisposeAsync(); }
                if (connection is not null) await connection.DisposeAsync();
                if (bus is not null) await bus.StopAsync();
            }
        }
        await File.WriteAllTextAsync(Path.Combine(output, "environment.json"), JsonSerializer.Serialize(new
        {
            completedAtUtc = DateTimeOffset.UtcNow, samples, iterations, runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            boundary = "Already stored compact JSON -> concurrent publishes (the -p suffix) over four channels for the direct route -> all confirmations and consumer arrival. No PostgreSQL, input serialization or buffer rent in timing.",
            durability = "Persistent messages, durable queues, broker confirms; direct uses mandatory routing. Direct routes to its queue; MT publishes its normal envelope through message-type exchange.",
            allocation = "Process-wide GC.GetTotalAllocatedBytes(true), producer AND consumer allocations; excludes native and broker memory.",
            limitations = "Framework replacement tradeoff, not equivalent wire contracts: direct raw JSON and simple receiver vs MT envelope and MT consumer pipeline. One adapter active at a time; sequential adapter order; local Docker shared host. Not a universal transport ranking."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task Operation(IOutboxPublisher publisher, ComparisonMessage[] input, ChannelReader<ComparisonMessage> receiver, int parallelism)
    {
        var messages = input.Select(m => new OutboxStoredMessage(m.OutboxMessageId, 1, JsonSerializer.SerializeToUtf8Bytes(m, Program.Json), 0, OutboxContentFormat.Json, OutboxContentEncoding.None)).ToArray();
        await Publish(publisher, messages, receiver, parallelism);
    }

    private static async Task<ComparisonMessage[]> Publish(IOutboxPublisher publisher, OutboxStoredMessage[] messages, ChannelReader<ComparisonMessage> receiver, int parallelism)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Parallel.ForAsync(0, messages.Length, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = deadline.Token },
            async (i, ct) => await publisher.PublishAsync(messages[i], ct));
        var received = new ComparisonMessage[messages.Length];
        for (var i = 0; i < received.Length; i++) received[i] = await receiver.ReadAsync(deadline.Token);
        return received;
    }
}
