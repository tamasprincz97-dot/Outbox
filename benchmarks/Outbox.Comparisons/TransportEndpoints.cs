using CommunityToolkit.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Princz.Outbox;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.KafkaDekaf;
using Princz.Outbox.Transport.Nats;

namespace Outbox.Comparisons;

/// <summary>
/// A Kafka or NATS publisher with a raw consumer that writes each arrival to the row's channel. Started for its row and
/// disposed after it, so its consumer never polls while another row is measured.
/// </summary>
internal interface IComparisonEndpoint : IAsyncDisposable
{
    /// <summary>Valid once <see cref="StartAsync"/> has returned.</summary>
    IOutboxPublisher Publisher { get; }
    Task StartAsync();
}

/// <summary>A fresh one-partition topic per row (an fsync per message with <paramref name="fsync"/>), the library's
/// publisher at its defaults except <paramref name="lingerMs"/>, and a consumer assigned to the partition. With
/// <paramref name="dekaf"/> the publisher is the one of <c>Princz.Outbox.Transport.KafkaDekaf</c>; the topic and the
/// consumer (Confluent's) are the same for both, so the rows differ in the producing client only.</summary>
internal sealed class KafkaEndpoint(string name, ChannelWriter<Delivery> received, ExpectedData expected, double? lingerMs = null, bool fsync = false,
    bool dekaf = false, IOutboxSerializer? serializer = null)
    : IComparisonEndpoint
{
    internal static string Bootstrap => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_KAFKA") ?? "127.0.0.1:39092";
    // A new topic per row: no row reads another's messages, and nothing waits for a deletion to finish.
    private readonly string _topic = $"outbox-comparison-{name}-{Guid.NewGuid():N}";
    private readonly CancellationTokenSource _stop = new();
    private IOutboxPublisher? _publisher;
    private IConsumer<Ignore, byte[]>? _consumer;
    private Thread? _reader;

    public IOutboxPublisher Publisher => _publisher ?? ThrowHelper.ThrowInvalidOperationException<IOutboxPublisher>($"{name}: not started");

    public async Task StartAsync()
    {
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Bootstrap }).Build())
            await admin.CreateTopicsAsync([new TopicSpecification
            {
                Name = _topic, NumPartitions = 1, ReplicationFactor = 1,
                Configs = fsync ? new Dictionary<string, string> { ["flush.messages"] = "1" } : null,
            }]);
        var consumer = _consumer = new ConsumerBuilder<Ignore, byte[]>(new Confluent.Kafka.ConsumerConfig
        {
            BootstrapServers = Bootstrap, GroupId = _topic, EnableAutoCommit = false, AutoOffsetReset = AutoOffsetReset.Earliest,
            // An empty fetch otherwise backs off for 500 ms, which would land in the next operation's clock.
            FetchWaitMaxMs = 10, FetchErrorBackoffMs = 10,
        }).Build();
        // Assigned, not subscribed: no group join or rebalance can delay or repeat a delivery.
        consumer.Assign(new TopicPartitionOffset(_topic, 0, Offset.Beginning));
        var stop = _stop.Token;
        _reader = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var body = consumer.Consume(stop).Message.Value;
                    if (serializer is null)
                        received.TryWrite(Delivery.Read(body, expected));
                    else
                    {
                        var message = (ComparisonMessage)serializer.DeserializeMemory(body, typeof(ComparisonMessage), serializer.Format, OutboxContentEncoding.None)!;
                        received.TryWrite(new Delivery(message.OutboxMessageId, expected.Matches(message.Data)));
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { received.TryComplete(ex); }
        }) { IsBackground = true, Name = $"{name} consumer" };
        _reader.Start();
        _publisher = dekaf
            ? new KafkaDekafOutboxPublisher(builder =>
            {
                builder.WithBootstrapServers(Bootstrap);
                if (lingerMs is { } linger) builder.WithLinger(TimeSpan.FromMilliseconds(linger));
            }, new KafkaDekafOutboxPublisherOptions { Topic = _topic })
            : new KafkaOutboxPublisher(new ProducerConfig { BootstrapServers = Bootstrap, LingerMs = lingerMs },
                new KafkaOutboxPublisherOptions { Topic = _topic });
    }

    public async ValueTask DisposeAsync()
    {
        if (_publisher is IAsyncDisposable publisher) await publisher.DisposeAsync();
        await _stop.CancelAsync();
        _reader?.Join();
        _consumer?.Close();
        _consumer?.Dispose();
        _stop.Dispose();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Bootstrap }).Build();
        try { await admin.DeleteTopicsAsync([_topic]); }
        catch (DeleteTopicsException) { }
        // A broker that stops answering here must not replace the cell's own error, which an await using would lose.
        catch (KafkaException error) { Console.Error.WriteLine($"topic {_topic} not deleted: {error.Message}"); }
    }
}

/// <summary>A fresh file-storage stream per row and the library's publisher on its own connection, read by an ordered consumer.</summary>
internal sealed class NatsEndpoint(string name, ChannelWriter<Delivery> received, ExpectedData expected) : IComparisonEndpoint
{
    internal static string Url => Environment.GetEnvironmentVariable("OUTBOX_COMPARISON_NATS") ?? "nats://127.0.0.1:44222";
    internal static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(30);
    private readonly string _stream = $"OUTBOX_COMPARISON_{Guid.NewGuid():N}";
    private readonly CancellationTokenSource _stop = new();
    private NatsConnection? _connection;
    private NatsJSContext? _js;
    private NatsOutboxPublisher? _publisher;
    private Task? _reader;

    public IOutboxPublisher Publisher => _publisher ?? ThrowHelper.ThrowInvalidOperationException<IOutboxPublisher>($"{name}: not started");

    public async Task StartAsync()
    {
        _connection = new NatsConnection(new NatsOpts { Url = Url, Name = name });
        await _connection.ConnectAsync();
        var js = _js = new NatsJSContext(_connection);
        var subject = $"outbox.comparison.{_stream}";
        await js.CreateStreamAsync(new StreamConfig(_stream, [subject]) { Storage = StreamConfigStorage.File });
        var consumer = await js.CreateOrderedConsumerAsync(_stream);
        var stop = _stop.Token;
        _reader = Task.Run(async () =>
        {
            try
            {
                await foreach (var message in consumer.ConsumeAsync<byte[]>(cancellationToken: stop))
                    received.TryWrite(Delivery.Read(message.Data, expected));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { received.TryComplete(ex); }
        }, CancellationToken.None);
        // The harness waits 30 s for a PubAck instead of the connection's 5 s RequestTimeout: two runs on 2026-11-27 failed
        // on one acknowledgement slower than 5 s on the shared runner. The library's default (null) is unchanged.
        _publisher = new NatsOutboxPublisher(_connection, new NatsOutboxPublisherOptions { Subject = subject, AckTimeout = AckTimeout });
    }

    public async ValueTask DisposeAsync()
    {
        if (_publisher is not null) await _publisher.DisposeAsync();
        await _stop.CancelAsync();
        if (_reader is not null) await _reader;
        _stop.Dispose();
        try
        {
            if (_js is not null) await _js.DeleteStreamAsync(_stream);
        }
        finally
        {
            if (_connection is not null) await _connection.DisposeAsync();
        }
    }
}
