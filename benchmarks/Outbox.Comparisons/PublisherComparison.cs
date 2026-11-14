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

namespace Outbox.Comparisons;

/// <summary>Stored bytes through the dispatcher's publish path, confirmed publish and consumer arrival. Database work is excluded.</summary>
internal static class PublisherComparison
{
    internal static async Task Run(int samples, int iterations, string output)
    {
        Directory.CreateDirectory(output);
        MessageTypeHelper.Add(1, typeof(ComparisonMessage));
        var rows = new List<object>();
        var expected = new ExpectedData();
        // -batch: OutboxOptions.BatchPublish, so the dispatcher hands each batch to the publisher's own batch path. The other rows publish message by message.
        foreach (var (direct, parallelism, batch) in new[] { (false, 4, false), (true, 4, false), (true, 16, false), (true, 16, true), (true, 64, false) })
        {
            var receiver = Channel.CreateUnbounded<Delivery>(new UnboundedChannelOptions { SingleReader = true });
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
                    consumer.ReceivedAsync += (_, args) => { receiver.Writer.TryWrite(Delivery.Read(args.Body.Span, expected)); return Task.CompletedTask; };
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
                            e.Handler<ComparisonMessage>(context => { receiver.Writer.TryWrite(new Delivery(context.Message.OutboxMessageId, expected.Matches(context.Message.Data))); return Task.CompletedTask; });
                        });
                    });
                    await bus.StartAsync();
                    publisher = new MassTransitOutboxPublisher(bus, new SystemTextJsonOutboxSerializer(Program.Json));
                }
                // The real dispatcher over an in-memory store, as the process lane runs it, so these rows measure its in-flight window
                // (or its batch path) rather than a fan-out of the harness's own.
                var store = new ProcessComparison.MemoryStore([]);
                // One source per row, armed per operation, as in the broker lane; a delivery that never comes completes the channel.
                using var deadline = new CancellationTokenSource();
                using var stalled = deadline.Token.UnsafeRegister(static writer => ((ChannelWriter<Delivery>)writer!).TryComplete(new TimeoutException("A delivery did not arrive within the operation's limit")), receiver.Writer);
                var delivered = new Delivery[100];
                foreach (var bytes in new[] { 512, 8192, 51200 })
                {
                    expected.Set(Program.CreateMessages(1, bytes)[0].Data);
                    foreach (var batchSize in new[] { 1, 100 })
                    {
                        // One dispatcher per batch size, as a worker keeps one.
                        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions { BatchSize = batchSize, PublishParallelism = parallelism, BatchPublish = batch }), NullLogger<OutboxDispatcher>.Instance);
                        for (var warm = 0; warm < BrokerComparison.WarmUpOperations; warm++)
                        {
                            store.Messages = Stored(Program.CreateMessages(batchSize, bytes));
                            await Publish(dispatcher, batchSize, receiver.Reader, deadline, delivered);
                        }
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
            boundary = "Already stored compact JSON -> the real OutboxDispatcher over an in-memory store (no PostgreSQL), so the clock holds its batch copy, outcome bookkeeping and publish path: message by message through its in-flight window, at most -p unconfirmed, over four channels for the direct route; -batch sets OutboxOptions.BatchPublish, so a batch of more than one is one PublishBatchAsync call on one channel with at most -p unconfirmed, and a batch of one takes the single call -> all confirmations and consumer arrival. No input serialization in timing. 50 warm-up operations per cell.",
            durability = "Persistent messages, durable queues, broker confirms; direct uses mandatory routing. Direct routes to its queue; MT publishes its normal envelope through message-type exchange.",
            allocation = "Process-wide GC.GetTotalAllocatedBytes(true), producer AND consumer allocations; excludes native and broker memory. The direct consumer reads the id and compares the data with a Utf8JsonReader, building no message; the MT consumer's pipeline deserializes as it always does.",
            limitations = "Framework replacement tradeoff, not equivalent wire contracts: direct raw JSON and simple receiver vs MT envelope and MT consumer pipeline. One adapter active at a time; sequential adapter order; local Docker shared host. Not a universal transport ranking."
        }, new JsonSerializerOptions { WriteIndented = true }));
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
