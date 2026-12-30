using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.Kafka;
using Testcontainers.Kafka;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>Every Kafka test class shares one broker: each JVM broker costs about a gigabyte and a slow start.</summary>
[CollectionDefinition(KafkaPublisherFixture.Collection)]
public sealed class KafkaCollection : ICollectionFixture<KafkaPublisherFixture>;

public sealed class KafkaPublisherFixture : IAsyncLifetime
{
    public const string Collection = "Kafka";
    private readonly KafkaContainer _container = Broker();

    /// <summary>
    /// Testcontainers.Kafka 4.9.0 appends a comma and the extra listeners to the advertised list, so with none the list ends
    /// in an empty value, which Kafka 4.x refuses at start. One extra listener, never used by the tests, avoids it; it is on
    /// localhost because the broker binds it, and a network alias resolves only on a user-defined network.
    /// </summary>
    public static KafkaContainer Broker() => new KafkaBuilder("apache/kafka:4.4.0").WithListener("localhost:19092").Build();
    public string BootstrapServers => _container.GetBootstrapAddress();
    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>A short message timeout, so a broker problem ends a test as a timed-out delivery rather than a 5-minute wait.</summary>
    public ProducerConfig Producer() => new() { BootstrapServers = BootstrapServers, LingerMs = 1, MessageTimeoutMs = 20_000 };

    public Task<string> CreateTopicAsync(Dictionary<string, string>? configs = null) => CreateTopicAsync(BootstrapServers, configs);

    /// <summary>A new topic with one partition, so everything sent to it is read back in producing order.</summary>
    public static async Task<string> CreateTopicAsync(string bootstrapServers, Dictionary<string, string>? configs = null)
    {
        var name = $"outbox-{Guid.NewGuid():N}";
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = name, NumPartitions = 1, ReplicationFactor = 1, Configs = configs }]);
        return name;
    }

    public List<ConsumeResult<byte[]?, byte[]>> Read(string topic) => Read(BootstrapServers, topic);

    /// <summary>
    /// Every message of the topic's only partition, in offset order, read from the beginning to the end without a group
    /// rebalance. A message the publisher reported as published is below the end (acks=all moved the high watermark past
    /// it), so the result is exact without waiting; it stops after 30 seconds without reaching the end.
    /// </summary>
    public static List<ConsumeResult<byte[]?, byte[]>> Read(string bootstrapServers, string topic)
    {
        using var consumer = new ConsumerBuilder<byte[]?, byte[]>(new ConsumerConfig
        {
            BootstrapServers = bootstrapServers, GroupId = $"outbox-test-{Guid.NewGuid():N}", EnableAutoCommit = false,
            EnablePartitionEof = true, FetchWaitMaxMs = 10, FetchErrorBackoffMs = 10,
        }).Build();
        consumer.Assign(new TopicPartitionOffset(topic, 0, Offset.Beginning));
        var read = new List<ConsumeResult<byte[]?, byte[]>>();
        var giveUp = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < giveUp)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(500)) is not { } result) continue;
            if (result.IsPartitionEOF) break;
            read.Add(result);
        }
        return read;
    }

    public static string? Header(ConsumeResult<byte[]?, byte[]> result, string name) =>
        result.Message.Headers.TryGetLastBytes(name, out var value) ? Encoding.UTF8.GetString(value) : null;

    public static OutboxStoredMessage Message(byte[]? content = null, int typeId = 1, string? traceParent = null, Guid? correlationId = null) =>
        new(OutboxMessageIds.New(), typeId, content ?? [1], 0, OutboxContentFormat.Raw, OutboxContentEncoding.None, traceParent is null ? null : System.Text.Encoding.ASCII.GetBytes(traceParent), correlationId);

    /// <summary>What the dispatcher presets: a message the publisher never sends keeps it.</summary>
    public static OutboxPublishResult[] Unset(int count) => Enumerable.Repeat(OutboxPublishResult.NotSent, count).ToArray();
}

/// <summary>
/// Wraps the publisher's real producer to watch it: counts what is produced and not reported yet, can hold every delivery
/// report on the poll thread until <see cref="Reports"/> is set, and can refuse Produce calls as a full queue.
/// </summary>
public sealed class ObservedProducer(IProducer<byte[]?, byte[]> inner) : IProducer<byte[]?, byte[]>
{
    private int _produced;
    private int _reported;
    private int _most;
    private int _queueFull;

    /// <summary>Reports wait here (at most 30 seconds, so a bug fails rather than hangs). Open unless a test closes it.</summary>
    public ManualResetEventSlim Reports { get; } = new(initialState: true);
    /// <summary>Called on the producing thread after each accepted Produce, with the number accepted so far.</summary>
    public Action<int>? AfterProduce { get; set; }
    /// <summary>Called on the producing thread each time a Produce is refused as a full queue, with the number refused so far.</summary>
    public Action<int>? OnQueueFull { get; set; }
    /// <summary>How many of the next Produce calls are refused with Local_QueueFull before the real producer sees them.</summary>
    public int RefuseAsFull { get; set; }
    public bool SuppressReports { get; set; }

    public int Produced => Volatile.Read(ref _produced);
    /// <summary>The most messages ever produced and not yet reported, measured as each Produce starts.</summary>
    public int MostUnreported => Volatile.Read(ref _most);

    public void Produce(TopicPartition topicPartition, Message<byte[]?, byte[]> message, Action<DeliveryReport<byte[]?, byte[]>>? deliveryHandler = null)
    {
        if (RefuseAsFull > 0)
        {
            RefuseAsFull--;
            OnQueueFull?.Invoke(++_queueFull);
            throw new ProduceException<byte[]?, byte[]>(new Error(ErrorCode.Local_QueueFull), new DeliveryResult<byte[]?, byte[]>());
        }
        // The report count is read before this produce, so the difference never undercounts what is unreported.
        var unreported = Interlocked.Increment(ref _produced) - Volatile.Read(ref _reported);
        int most;
        while (unreported > (most = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, unreported, most) != most) { }
        try
        {
            inner.Produce(topicPartition, message, report =>
            {
                Reports.Wait(TimeSpan.FromSeconds(30));
                Interlocked.Increment(ref _reported);
                if (!SuppressReports) deliveryHandler!(report);
            });
        }
        catch
        {
            Interlocked.Decrement(ref _produced);
            throw;
        }
        AfterProduce?.Invoke(Produced);
    }

    public void Produce(string topic, Message<byte[]?, byte[]> message, Action<DeliveryReport<byte[]?, byte[]>>? deliveryHandler = null) =>
        Produce(new TopicPartition(topic, Partition.Any), message, deliveryHandler);
    public Task<DeliveryResult<byte[]?, byte[]>> ProduceAsync(string topic, Message<byte[]?, byte[]> message, CancellationToken cancellationToken = default) =>
        inner.ProduceAsync(topic, message, cancellationToken);
    public Task<DeliveryResult<byte[]?, byte[]>> ProduceAsync(TopicPartition topicPartition, Message<byte[]?, byte[]> message, CancellationToken cancellationToken = default) =>
        inner.ProduceAsync(topicPartition, message, cancellationToken);
    public int Poll(TimeSpan timeout) => inner.Poll(timeout);
    public int Flush(TimeSpan timeout) => inner.Flush(timeout);
    public void Flush(CancellationToken cancellationToken = default) => inner.Flush(cancellationToken);
    public void InitTransactions(TimeSpan timeout) => inner.InitTransactions(timeout);
    public void BeginTransaction() => inner.BeginTransaction();
    public void CommitTransaction(TimeSpan timeout) => inner.CommitTransaction(timeout);
    public void CommitTransaction() => inner.CommitTransaction();
    public void AbortTransaction(TimeSpan timeout) => inner.AbortTransaction(timeout);
    public void AbortTransaction() => inner.AbortTransaction();
    public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) =>
        inner.SendOffsetsToTransaction(offsets, groupMetadata, timeout);
    public Handle Handle => inner.Handle;
    public string Name => inner.Name;
    public int AddBrokers(string brokers) => inner.AddBrokers(brokers);
    public void SetSaslCredentials(string username, string password) => inner.SetSaslCredentials(username, password);
    public void Dispose()
    {
        // A held report would keep the poll thread, and so the producer's disposal, waiting.
        Reports.Set();
        inner.Dispose();
    }
}

/// <summary>The Kafka publisher's single-message path against a real broker.</summary>
[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaOutboxPublisherTests(KafkaPublisherFixture fixture)
{
    private static OutboxStoredMessage Message(byte[]? content = null, int typeId = 1) => KafkaPublisherFixture.Message(content, typeId);

    private (KafkaOutboxPublisher Publisher, ObservedProducer Producer) Observed(string topic, ProducerConfig? config = null)
    {
        ObservedProducer? observed = null;
        var publisher = new KafkaOutboxPublisher(config ?? fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic },
            producer => observed = new ObservedProducer(producer));
        return (publisher, observed!);
    }

    [Fact]
    public async Task StoredTraceparentAndCorrelation_AreSentOnlyWhenPresent_AndTimestampIsTheSendTime()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic });
        var time = new DateTimeOffset(2026, 11, 9, 10, 30, 15, 999, TimeSpan.Zero);
        var traceParent = $"00-{System.Diagnostics.ActivityTraceId.CreateRandom()}-{System.Diagnostics.ActivitySpanId.CreateRandom()}-01";
        var correlation = Guid.NewGuid();
        var full = new OutboxStoredMessage(OutboxMessageIds.New(time), 42, new byte[] { 1 }, 0, OutboxContentFormat.Raw,
            OutboxContentEncoding.None, System.Text.Encoding.ASCII.GetBytes(traceParent), correlation);
        // Sent after the full one, so the reused message and headers must not carry its optional values over.
        var bare = new OutboxStoredMessage(OutboxMessageIds.New(time.AddSeconds(5)), 7, new byte[] { 2 }, 0, OutboxContentFormat.Raw,
            OutboxContentEncoding.None);

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(full)).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(bare)).Status);
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var read = fixture.Read(topic);
        Assert.Equal(2, read.Count);
        Assert.Equal(full.Id.ToString("D"), KafkaPublisherFixture.Header(read[0], KafkaOutboxHeaders.MessageId));
        Assert.Equal("42", KafkaPublisherFixture.Header(read[0], KafkaOutboxHeaders.Type));
        Assert.Equal(traceParent, KafkaPublisherFixture.Header(read[0], KafkaOutboxHeaders.TraceParent));
        Assert.Equal(correlation.ToString("D"), KafkaPublisherFixture.Header(read[0], KafkaOutboxHeaders.CorrelationId));
        Assert.Equal(TimestampType.CreateTime, read[0].Message.Timestamp.Type);
        // The send time, not the id time (2026-11-09), so a backlogged row meets the broker's timestamp limits. librdkafka
        // reads another clock than DateTimeOffset, so the window allows a second either way.
        Assert.InRange(read[0].Message.Timestamp.UnixTimestampMs, before - 1000, after + 1000);
        Assert.Null(read[0].Message.Key);

        Assert.Equal(bare.Id.ToString("D"), KafkaPublisherFixture.Header(read[1], KafkaOutboxHeaders.MessageId));
        Assert.Equal("7", KafkaPublisherFixture.Header(read[1], KafkaOutboxHeaders.Type));
        Assert.Equal([KafkaOutboxHeaders.MessageId, KafkaOutboxHeaders.Type, KafkaOutboxHeaders.ContentType],
            read[1].Message.Headers.Select(header => header.Key));
        Assert.InRange(read[1].Message.Timestamp.UnixTimestampMs, before - 1000, after + 1000);
        Assert.Equal(new byte[] { 2 }, read[1].Message.Value);
    }

    [Fact]
    public async Task TopicForType_IsResolvedOncePerType_AndNullFallsBackToTheDefault()
    {
        var fallback = await fixture.CreateTopicAsync();
        var routed = await fixture.CreateTopicAsync();
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions
        {
            Topic = fallback,
            TopicForType = typeId =>
            {
                calls.AddOrUpdate(typeId, 1, static (_, count) => count + 1);
                return typeId == 7 ? routed : null;
            },
        });

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message([7], typeId: 7))).Status);
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message([8], typeId: 8))).Status);
        }

        Assert.Equal(new Dictionary<int, int> { [7] = 1, [8] = 1 }, calls.OrderBy(pair => pair.Key).ToDictionary());
        Assert.Equal([7, 7, 7], fixture.Read(routed).Select(result => (int)result.Message.Value[0]));
        Assert.Equal([8, 8, 8], fixture.Read(fallback).Select(result => (int)result.Message.Value[0]));
    }

    [Fact]
    public async Task ExplicitContentType_OverridesTheStoredFormat()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(),
            new KafkaOutboxPublisherOptions { Topic = topic, ContentType = "application/vnd.example.event" });
        var message = new OutboxStoredMessage(OutboxMessageIds.New(), 1, "{}"u8.ToArray(), 0, OutboxContentFormat.Json, OutboxContentEncoding.None);

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(message)).Status);

        var read = Assert.Single(fixture.Read(topic));
        Assert.Equal("application/vnd.example.event", KafkaPublisherFixture.Header(read, KafkaOutboxHeaders.ContentType));
    }

    [Fact]
    public async Task ConcurrentPublishes_AreAllPublished_WithExactBodiesAndUniqueIds()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic });
        var ids = Enumerable.Range(0, 24).Select(_ => OutboxMessageIds.New()).ToArray();

        var results = await Task.WhenAll(ids.Select(async id =>
        {
            var payload = new byte[51200];
            id.TryWriteBytes(payload);
            payload[^1] = 77;
            // The batch owns the content memory, as in dispatch, and is disposed as soon as the publish returns.
            using var batch = OutboxMessageBatch.CopyFrom([new OutboxStoredMessage(id, 1, payload, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)]);
            return await publisher.PublishAsync(batch[0]);
        }));

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var read = fixture.Read(topic);
        Assert.Equal(ids.Length, read.Count);
        var received = new HashSet<Guid>();
        foreach (var result in read)
        {
            var id = Guid.Parse(KafkaPublisherFixture.Header(result, KafkaOutboxHeaders.MessageId)!);
            Assert.Equal(51200, result.Message.Value.Length);
            Assert.Equal(id, new Guid(result.Message.Value.AsSpan(0, 16)));
            Assert.Equal(77, result.Message.Value[^1]);
            Assert.True(received.Add(id));
        }
        Assert.Equal(ids.Order(), received.Order());
    }

    [Fact]
    public async Task UnknownTopic_IsUnavailable_SoTheDispatcherDecidesFromTheBatch()
    {
        // Without auto-creation, librdkafka fails the queued message once the propagation time has passed.
        var config = fixture.Producer();
        config.AllowAutoCreateTopics = false;
        config.TopicMetadataPropagationMaxMs = 1000;
        await using var publisher = new KafkaOutboxPublisher(config, new KafkaOutboxPublisherOptions { Topic = $"outbox-missing-{Guid.NewGuid():N}" });

        var result = await publisher.PublishAsync(Message());

        Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
        Assert.Contains("Kafka error", result.Error);
    }

    [Fact]
    public async Task KeyByCorrelationId_SendsTheCorrelationTextAsTheKey_OnBothProducers_AndNoKeyWithoutOne()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(),
            new KafkaOutboxPublisherOptions { Topic = topic, KeyByCorrelationId = true });
        var correlation = Guid.NewGuid();

        Assert.Equal(OutboxPublishStatus.Published,
            (await publisher.PublishAsync(KafkaPublisherFixture.Message([1], correlationId: correlation))).Status);
        // Sent after a keyed one, so the reused message must not carry its key over.
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message([2]))).Status);
        Assert.Equal(OutboxPublishStatus.Published,
            (await publisher.PublishAloneAsync(KafkaPublisherFixture.Message([3], correlationId: correlation))).Status);

        var read = fixture.Read(topic);
        Assert.Equal([1, 2, 3], read.Select(result => (int)result.Message.Value[0]));
        Assert.Equal(correlation.ToString("D"), Encoding.UTF8.GetString(read[0].Message.Key!));
        Assert.Null(read[1].Message.Key);
        Assert.Equal(correlation.ToString("D"), Encoding.UTF8.GetString(read[2].Message.Key!));
    }

    [Fact]
    public async Task MessageOverTheTopicLimit_IsRejectedOnlyAfterAnIsolatedRetry()
    {
        var topic = await fixture.CreateTopicAsync(new Dictionary<string, string> { ["max.message.bytes"] = "2048" });
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic });

        var oversized = Message(new byte[8192]);
        var interrupted = await publisher.PublishAsync(oversized);
        var rejected = await publisher.PublishAloneAsync(oversized);
        var next = await publisher.PublishAsync(Message([5]));

        // The broker judges a whole record batch, so it cannot tell this message from small ones sharing its batch.
        Assert.Equal(OutboxPublishStatus.Interrupted, interrupted.Status);
        Assert.Equal(OutboxPublishStatus.Rejected, rejected.Status);
        Assert.Contains(nameof(ErrorCode.MsgSizeTooLarge), rejected.Error);
        Assert.Equal(OutboxPublishStatus.Published, next.Status);
        Assert.Equal(new byte[] { 5 }, Assert.Single(fixture.Read(topic)).Message.Value);
    }

    [Fact]
    public async Task DisposeAfterDrainDeadline_CompletesSingleAndBatchWithoutCallerTokens()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic },
            producer => new ObservedProducer(producer) { SuppressReports = true }, drainTimeout: TimeSpan.FromSeconds(1));
        var results = KafkaPublisherFixture.Unset(2);
        var single = publisher.PublishAsync(Message()).AsTask();
        var batch = publisher.PublishBatchAsync([Message(), Message()], results, maxInFlight: 2).AsTask();

        await publisher.DisposeAsync();
        Assert.Equal(OutboxPublishStatus.Unavailable, (await single.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        await batch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Unavailable, result.Status));
    }

    [Theory]
    [InlineData("acks", "0")]
    [InlineData("request.required.acks", "0")]
    [InlineData("transactional.id", "outbox-transaction")]
    public void Configuration_RejectsSettingsIncompatibleWithConfirmedPublishing(string key, string value)
    {
        var config = fixture.Producer();
        config.EnableIdempotence = false;
        config.Set(key, value);

        Assert.Throws<ArgumentException>("config", () => new KafkaOutboxPublisher(config, new KafkaOutboxPublisherOptions { Topic = "outbox-test" }));
    }

    [Fact]
    public async Task FullProducerQueue_IsWaitedOut_AndAtTheDeadlineTheMessageIsNotSent()
    {
        var topic = await fixture.CreateTopicAsync();
        var (publisher, producer) = Observed(topic);
        await using (publisher)
        {
            producer.RefuseAsFull = 2;
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message([1]))).Status);

            using var deadline = new CancellationTokenSource();
            producer.RefuseAsFull = int.MaxValue;
            producer.OnQueueFull = refused => { if (refused == 5) deadline.Cancel(); };
            var held = await publisher.PublishAsync(Message([2]), deadline.Token);

            Assert.Equal(OutboxPublishStatus.NotSent, held.Status);
            Assert.Equal(1, producer.Produced);
        }
    }

    [Fact]
    public async Task CanceledWaitForTheReport_IsUnavailable_AndTheLateReportDoesNotReachTheNextSend()
    {
        var topic = await fixture.CreateTopicAsync();
        var (publisher, producer) = Observed(topic);
        await using (publisher)
        {
            using var deadline = new CancellationTokenSource();
            producer.Reports.Reset();
            producer.AfterProduce = _ => deadline.Cancel();
            var canceled = await publisher.PublishAsync(Message([1]), deadline.Token);
            producer.AfterProduce = null;
            producer.Reports.Set();

            Assert.Equal(OutboxPublishStatus.Unavailable, canceled.Status);
            for (var i = 2; i <= 4; i++) Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message([(byte)i]))).Status);
            // The canceled message was already queued, so it still arrives: the duplicate that at-least-once allows.
            Assert.Equal([1, 2, 3, 4], fixture.Read(topic).Select(result => (int)result.Message.Value[0]));
        }
    }

    [Fact]
    public async Task DisposeDuringConcurrentPublishes_WaitsForThem_AndLaterCallsReportAnOutage()
    {
        var topic = await fixture.CreateTopicAsync();
        var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic });
        // Each call produces before its first await, so all of them are in flight when disposal starts.
        var publishes = Enumerable.Range(0, 128).Select(_ => publisher.PublishAsync(Message()).AsTask()).ToArray();

        await publisher.DisposeAsync();

        Assert.All(await Task.WhenAll(publishes), result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(128, fixture.Read(topic).Count);
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(Message())).Status);
        var results = KafkaPublisherFixture.Unset(2);
        await publisher.PublishBatchAsync([Message(), Message()], results, maxInFlight: 2);
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Outage, result.Status));
        // Cancellation is checked first, disposed or not.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(Message(), new CancellationToken(canceled: true)));
        await publisher.DisposeAsync();
    }

    [Fact]
    public async Task PreCanceledPublish_Throws_AndSendsNothing()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic });
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(Message([9]), canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await publisher.PublishBatchAsync([Message([9]), Message([9])], KafkaPublisherFixture.Unset(2), 2, canceled.Token));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message([1]))).Status);

        // The partition's first message is the one sent after the canceled calls, so they sent nothing.
        var first = Assert.Single(fixture.Read(topic));
        Assert.Equal(0, first.Offset.Value);
        Assert.Equal(new byte[] { 1 }, first.Message.Value);
    }

    [Fact]
    public async Task Configuration_IsCopied_WithIdempotentAllAcksDefaults_AndTheCallersChoicesKept()
    {
        var config = new ProducerConfig { BootstrapServers = fixture.BootstrapServers, DeliveryReportFields = "all" };
        var before = config.ToDictionary(pair => pair.Key, pair => pair.Value);
        await using (var publisher = new KafkaOutboxPublisher(config, new KafkaOutboxPublisherOptions { Topic = "unused" }))
        {
            Assert.Equal(before, config.ToDictionary(pair => pair.Key, pair => pair.Value));
            Assert.Equal("all", publisher.Settings["acks"]);
            Assert.Equal("true", publisher.Settings["enable.idempotence"]);
            Assert.Equal("none", publisher.Settings["dotnet.producer.delivery.report.fields"]);
            // Below the default PublishBatchTimeout, so a stalled broker does not keep a copy queued for each resend.
            Assert.Equal("20000", publisher.Settings["message.timeout.ms"]);
        }
        var chosen = new ProducerConfig { BootstrapServers = fixture.BootstrapServers, Acks = Acks.Leader, EnableIdempotence = false };
        await using (var publisher = new KafkaOutboxPublisher(chosen, new KafkaOutboxPublisherOptions { Topic = "unused" }))
        {
            Assert.Equal("1", publisher.Settings["acks"]);
            Assert.Equal(chosen.Get("enable.idempotence"), publisher.Settings["enable.idempotence"]);
        }
        foreach (var key in new[] { "message.timeout.ms", "delivery.timeout.ms" })
        {
            var timed = new ProducerConfig { BootstrapServers = fixture.BootstrapServers };
            timed.Set(key, "5000");
            await using var publisher = new KafkaOutboxPublisher(timed, new KafkaOutboxPublisherOptions { Topic = "unused" });
            Assert.Equal("5000", publisher.Settings[key]);
            Assert.Single(publisher.Settings.Keys, name => name is "message.timeout.ms" or "delivery.timeout.ms");
        }
    }

    [Fact]
    public async Task Linger_DefaultsToZero_WhenTheCallerSetNeitherName()
    {
        var config = new ProducerConfig { BootstrapServers = fixture.BootstrapServers };
        await using var publisher = new KafkaOutboxPublisher(config, new KafkaOutboxPublisherOptions { Topic = "unused" });
        // librdkafka's own default is 5 ms, which caps a one-message-per-batch dispatcher at about 200 batches per second.
        Assert.Equal("0", publisher.Settings["linger.ms"]);
        Assert.False(publisher.Settings.ContainsKey("queue.buffering.max.ms"));
        Assert.Null(config.LingerMs);
    }

    [Theory]
    [InlineData("linger.ms")]
    [InlineData("queue.buffering.max.ms")]
    public async Task Linger_KeepsTheCallersValue_UnderEitherName(string key)
    {
        var config = new ProducerConfig { BootstrapServers = fixture.BootstrapServers };
        config.Set(key, "5");
        await using var publisher = new KafkaOutboxPublisher(config, new KafkaOutboxPublisherOptions { Topic = "unused" });
        Assert.Equal("5", publisher.Settings[key]);
        // The two names are aliases; adding the other would override the caller's value.
        Assert.Single(publisher.Settings.Keys, name => name is "linger.ms" or "queue.buffering.max.ms");
    }

    [Theory]
    [InlineData(ErrorCode.NoError, false, OutboxPublishStatus.Published)]
    [InlineData(ErrorCode.NoError, true, OutboxPublishStatus.Published)]
    // Produce checks the message alone; the broker's report covers a whole record batch.
    [InlineData(ErrorCode.MsgSizeTooLarge, false, OutboxPublishStatus.Rejected)]
    [InlineData(ErrorCode.MsgSizeTooLarge, true, OutboxPublishStatus.Interrupted)]
    [InlineData(ErrorCode.InvalidRecord, true, OutboxPublishStatus.Rejected)]
    // Without per-record errors the broker reports these for every record of the batch.
    [InlineData(ErrorCode.InvalidMsg, true, OutboxPublishStatus.Interrupted)]
    [InlineData(ErrorCode.InvalidMsgSize, true, OutboxPublishStatus.Interrupted)]
    [InlineData(ErrorCode.InvalidTimestamp, true, OutboxPublishStatus.Failed)]
    [InlineData(ErrorCode.Local_MsgTimedOut, true, OutboxPublishStatus.Unavailable)]
    [InlineData(ErrorCode.NotEnoughReplicas, true, OutboxPublishStatus.Unavailable)]
    // One topic of several can be missing or closed, so the dispatcher decides from the batch.
    [InlineData(ErrorCode.Local_UnknownTopic, true, OutboxPublishStatus.Unavailable)]
    [InlineData(ErrorCode.Local_UnknownTopic, false, OutboxPublishStatus.Unavailable)]
    [InlineData(ErrorCode.UnknownTopicOrPart, true, OutboxPublishStatus.Unavailable)]
    [InlineData(ErrorCode.TopicAuthorizationFailed, true, OutboxPublishStatus.Unavailable)]
    [InlineData(ErrorCode.ClusterAuthorizationFailed, true, OutboxPublishStatus.Outage)]
    [InlineData(ErrorCode.Local_PurgeQueue, true, OutboxPublishStatus.Outage)]
    [InlineData(ErrorCode.OutOfOrderSequenceNumber, true, OutboxPublishStatus.Outage)]
    [InlineData(ErrorCode.Local_InvalidDifferentRecord, true, OutboxPublishStatus.Interrupted)]
    [InlineData(ErrorCode.PolicyViolation, true, OutboxPublishStatus.Failed)]
    public void Classify_MapsEachErrorCodeToItsOutcome(ErrorCode code, bool reported, OutboxPublishStatus expected)
    {
        var result = KafkaOutboxPublisher.Classify(new Error(code), reported);

        Assert.Equal(expected, result.Status);
        if (code != ErrorCode.NoError) Assert.StartsWith($"Kafka error {code}: ", result.Error);
    }

    [Theory]
    [InlineData(ErrorCode.InvalidMsg)]
    [InlineData(ErrorCode.InvalidMsgSize)]
    [InlineData(ErrorCode.MsgSizeTooLarge)]
    public void Classify_BatchWideRejectionOnTheIsolatedProducer_IsRejected(ErrorCode code)
    {
        // Alone in its record batch, the message is the one the broker refused.
        Assert.Equal(OutboxPublishStatus.Rejected, KafkaOutboxPublisher.Classify(new Error(code), reported: true, isolated: true).Status);
    }

    [Fact]
    public void Classify_AnyFatalError_IsAnOutage()
    {
        // PolicyViolation alone is Failed (above); the fatal flag decides.
        var result = KafkaOutboxPublisher.Classify(new Error(ErrorCode.PolicyViolation, "fenced", isFatal: true));

        Assert.Equal(OutboxPublishStatus.Outage, result.Status);
        Assert.Equal($"Kafka error {nameof(ErrorCode.PolicyViolation)}: fenced", result.Error);
    }

    /// <summary>
    /// A topic that is missing or closed to this client says that its destination is missing when the publisher has more than
    /// one (TopicForType or wire formats); with one topic it stays a plain Unavailable, an outage when nothing is published.
    /// </summary>
    [Theory]
    [InlineData(ErrorCode.UnknownTopicOrPart, true)]
    [InlineData(ErrorCode.Local_UnknownTopic, true)]
    [InlineData(ErrorCode.Local_UnknownPartition, true)]
    [InlineData(ErrorCode.TopicAuthorizationFailed, true)]
    [InlineData(ErrorCode.Local_MsgTimedOut, false)]
    [InlineData(ErrorCode.Local_AllBrokersDown, false)]
    public void Classify_AMissingTopic_IsAMissingDestination_OnlyWithSeveralTopics(ErrorCode code, bool missing)
    {
        var several = KafkaOutboxPublisher.Classify(new Error(code), reported: true, manyDestinations: true);
        var one = KafkaOutboxPublisher.Classify(new Error(code), reported: true);

        Assert.Equal(OutboxPublishStatus.Unavailable, several.Status);
        Assert.Equal(missing, several.DestinationMissing);
        Assert.Equal(OutboxPublishStatus.Unavailable, one.Status);
        Assert.False(one.DestinationMissing);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ErrorCode TestFatalError(IntPtr rk, ErrorCode err, [MarshalAs(UnmanagedType.LPStr)] string reason);

    /// <summary>
    /// librdkafka's rd_kafka_test_fatal_error, taken from the library Confluent.Kafka loaded. A DllImport of "librdkafka" does
    /// not find it everywhere: where libsasl2.so.3 is missing (Debian, Ubuntu), Confluent.Kafka loads centos8-librdkafka.so.
    /// Call it once a producer exists, so the library is loaded.
    /// </summary>
    private static TestFatalError LoadedTestFatalError()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var library = process.Modules.Cast<System.Diagnostics.ProcessModule>()
            .First(module => module.ModuleName.Contains("librdkafka", StringComparison.OrdinalIgnoreCase)).FileName;
        return Marshal.GetDelegateForFunctionPointer<TestFatalError>(
            NativeLibrary.GetExport(NativeLibrary.Load(library), "rd_kafka_test_fatal_error"));
    }

    [Fact]
    public async Task FatalProducerError_IsAnOutageWhileTheOldProducerHasMessagesInFlight_ThenTheNextPublishReplacesIt()
    {
        var topic = await fixture.CreateTopicAsync();
        var built = new List<IProducer<byte[]?, byte[]>>();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Error>();
        ObservedProducer? first = null;
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(),
            new KafkaOutboxPublisherOptions { Topic = topic, OnError = errors.Enqueue },
            producer =>
            {
                built.Add(producer);
                // Only the first producer is observed; its successor is used as built.
                return first is null ? first = new ObservedProducer(producer) : producer;
            });
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message([1]))).Status);

        // librdkafka's hook for tests raises the fatal error that a fenced or out-of-sequence idempotent producer raises. It is
        // raised right after the next Produce, so its error event is queued before that message's report, which is then held.
        var handle = (SafeHandle)typeof(Handle).GetProperty("LibrdkafkaHandle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(built[0].Handle)!;
        var raiseFatal = LoadedTestFatalError();
        var raised = ErrorCode.Unknown;
        first!.Reports.Reset();
        first.AfterProduce = _ => raised = raiseFatal(handle.DangerousGetHandle(), ErrorCode.OutOfOrderSequenceNumber, "outbox test");
        var inFlight = publisher.PublishAsync(Message([2])).AsTask();
        first.AfterProduce = null;
        Assert.Equal(ErrorCode.NoError, raised);
        // The error callback runs on the producer's poll thread: wait for it instead of racing it.
        Assert.True(SpinWait.SpinUntil(() => publisher.Fatal is not null, TimeSpan.FromSeconds(10)));

        // A report of the old producer is pending, so the producer is kept and every send is an outage, single or batch.
        var single = await publisher.PublishAsync(Message([3]));
        var batch = KafkaPublisherFixture.Unset(2);
        await publisher.PublishBatchAsync([Message([4]), Message([5])], batch, maxInFlight: 2);
        Assert.Equal(OutboxPublishStatus.Outage, single.Status);
        Assert.Contains(nameof(ErrorCode.OutOfOrderSequenceNumber), single.Error);
        Assert.Equal([OutboxPublishStatus.Outage, OutboxPublishStatus.NotSent], batch.Select(result => result.Status));
        Assert.Single(built);

        // Once the held report has come, nothing of the old producer is in flight: this publish replaces it.
        first.Reports.Set();
        await inFlight;
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message([6]))).Status);
        Assert.Equal(2, built.Count);
        Assert.Null(publisher.Fatal);
        Assert.Contains(errors, error => error.IsFatal && error.Code == ErrorCode.OutOfOrderSequenceNumber);
        var read = fixture.Read(topic).Select(result => (int)result.Message.Value[0]).ToArray();
        // Message 2 may or may not have gone out before the fatal error purged the old producer's queue; 3 to 5 never did.
        Assert.Equal(1, read[0]);
        Assert.Equal(6, read[^1]);
        Assert.DoesNotContain(read, value => value is 3 or 4 or 5);
    }

    [Fact]
    public async Task UnreachableBroker_ErrorsReachOnError_AndThePublishIsUnavailable()
    {
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Error>();
        // Nothing listens on port 1, so librdkafka reports the connection failures through its error callback.
        await using var publisher = new KafkaOutboxPublisher(
            new ProducerConfig { BootstrapServers = "127.0.0.1:1", LingerMs = 1, MessageTimeoutMs = 5000 },
            new KafkaOutboxPublisherOptions { Topic = "outbox-unreachable", OnError = errors.Enqueue });

        var result = await publisher.PublishAsync(Message());

        Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
        // The error events are queued for the poll thread before the timed-out report, so they have run when the publish returns.
        Assert.Contains(errors, error => !error.IsFatal && error.Code is ErrorCode.Local_Transport or ErrorCode.Local_AllBrokersDown);
    }
}

/// <summary>The Kafka publisher under the dispatcher, with rows in PostgreSQL.</summary>
[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaDispatchTests(TestDbInDockerFixture fixture, KafkaPublisherFixture kafka) : TestDbTestBase(fixture)
{
    private static ProductAddedEvent Event(string name) =>
        new() { Id = 1, Name = name, CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() };

    private async Task WriteAsync(NpgsqlDataSource source, int count)
    {
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        await using var unit = await new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System,
            layout: TestLayout.Current, schema: TestSchema.Current).CreateUnitOfWorkAsync();
        for (var i = 0; i < count; i++) unit.AddOutboxMessage(Event($"kafka-{i}"));
        await unit.CommitAsync();
    }

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, bool batchPublish) => new(store, publisher,
        Options.Create(new OutboxOptions { BatchPublish = batchPublish, PublishBatchTimeout = TimeSpan.FromSeconds(30), RetryIntervals = [TimeSpan.Zero] }),
        NullLogger<OutboxDispatcher>.Instance);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowsWrittenThroughTheLibrary_AreDispatchedToTheTopic_WithTheirStoredBytes(bool batchPublish)
    {
        var topic = await kafka.CreateTopicAsync();
        await using var publisher = new KafkaOutboxPublisher(kafka.Producer(), new KafkaOutboxPublisherOptions { Topic = topic });
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current };
        await WriteAsync(source, 5);
        Dictionary<Guid, (int TypeId, byte[] Content)> rows;
        await using (var db = TestDbContextFactory.CreateDbContext())
            rows = await db.OutboxMessages.ToDictionaryAsync(row => row.Id, row => (row.TypeId, row.Content));

        var result = await Dispatcher(store, publisher, batchPublish).DispatchAsync();

        Assert.Equal(5, result.Acknowledged);
        var read = kafka.Read(topic);
        Assert.Equal(5, read.Count);
        foreach (var message in read)
        {
            var (typeId, content) = rows[Guid.Parse(KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.MessageId)!)];
            Assert.Equal(content, message.Message.Value);
            Assert.Equal(typeId.ToString(System.Globalization.CultureInfo.InvariantCulture), KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.Type));
            Assert.Equal(OutboxContentTypes.Json, KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.ContentType));
        }
        Assert.Equal(rows.Keys.Order(), read.Select(message => Guid.Parse(KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.MessageId)!)).Order());
    }

    [Fact]
    public async Task StoppedBroker_DispatchIsAnOutage_AndSpendsNoRetries()
    {
        var broker = KafkaPublisherFixture.Broker();
        await broker.StartAsync();
        try
        {
            var topic = await KafkaPublisherFixture.CreateTopicAsync(broker.GetBootstrapAddress());
            // A short message timeout turns the stopped broker into a delivery report quickly, well before the batch deadline.
            await using var publisher = new KafkaOutboxPublisher(
                new ProducerConfig { BootstrapServers = broker.GetBootstrapAddress(), LingerMs = 1, MessageTimeoutMs = 3000 },
                new KafkaOutboxPublisherOptions { Topic = topic });
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current };

            await WriteAsync(source, 1);
            Assert.Equal(1, (await Dispatcher(store, publisher, batchPublish: false).DispatchAsync()).Acknowledged);

            await broker.StopAsync();
            foreach (var batchPublish in new[] { false, true })
            {
                await WriteAsync(source, 3);
                var result = await Dispatcher(store, publisher, batchPublish).DispatchAsync();

                Assert.True(result.PublisherUnavailable, $"batchPublish: {batchPublish}");
                Assert.Equal(0, result.Retried);
                await using var db = TestDbContextFactory.CreateDbContext();
                Assert.All(await db.OutboxMessages.ToListAsync(), row =>
                {
                    Assert.Equal(0, row.RetryCount);
                    Assert.Null(row.FailedPermanentlyOnUtc);
                });
            }
        }
        finally { await broker.DisposeAsync(); }
    }
}
