using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Dekaf;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.KafkaDekaf;
using Xunit;
using DekafHeaders = Dekaf.Serialization.Headers;

namespace Princz.Outbox.Test.TestCases;

/// <summary>What the tests of the Dekaf publisher share. The broker is the Kafka collection's; a Confluent consumer reads back.</summary>
internal static class KafkaDekafTestSupport
{
    /// <summary>
    /// Short client timeouts, so a broker problem ends a test in seconds: the delivery timeout must be at least the request
    /// timeout plus the linger, or Dekaf refuses the configuration.
    /// </summary>
    internal static Action<ProducerBuilder<byte[], ReadOnlyMemory<byte>>> Configure(string bootstrapServers, int seconds = 6) => builder => builder
        .WithBootstrapServers(bootstrapServers)
        .WithRequestTimeout(TimeSpan.FromSeconds(seconds - 1))
        .WithDeliveryTimeout(TimeSpan.FromSeconds(seconds))
        .WithMaxBlock(TimeSpan.FromSeconds(seconds));

    internal static KafkaDekafOutboxPublisher Publisher(this KafkaPublisherFixture fixture, string topic,
        Action<KafkaDekafOutboxPublisherOptions>? options = null, KafkaDekafOutboxPublisher.Fire? fire = null, int seconds = 6,
        KafkaDekafOutboxPublisher.Produce? produce = null)
    {
        var settings = new KafkaDekafOutboxPublisherOptions { Topic = topic };
        options?.Invoke(settings);
        return new KafkaDekafOutboxPublisher(Configure(fixture.BootstrapServers, seconds), settings, produce, fire);
    }

    /// <summary>The call the publisher makes when no test replaces it.</summary>
    internal static readonly KafkaDekafOutboxPublisher.Fire Real = static (producer, topic, key, value, headers, handler) =>
        producer.FireAsync(topic, key, value, headers, partition: null, timestamp: null, handler);

    internal static readonly ValueTask Appended = ValueTask.CompletedTask;
}

/// <summary>The Dekaf publisher against a real broker, and with the call into the client replaced where a test needs to hold or fail it.</summary>
[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaDekafOutboxPublisherTests(KafkaPublisherFixture fixture)
{
    private static OutboxStoredMessage Message(byte[]? content = null, int typeId = 1, string? traceParent = null, Guid? correlationId = null) =>
        KafkaPublisherFixture.Message(content, typeId, traceParent, correlationId);

    private static void AssertStatus(OutboxPublishStatus expected, OutboxPublishResult result) =>
        Assert.True(expected == result.Status, $"Expected {expected}, got {result.Status}: {result.Error}");

    [Fact]
    public void HeaderNames_AreTheConfluentPublishersNames()
    {
        Assert.Equal(KafkaOutboxHeaders.MessageId, KafkaDekafOutboxHeaders.MessageId);
        Assert.Equal(KafkaOutboxHeaders.Type, KafkaDekafOutboxHeaders.Type);
        Assert.Equal(KafkaOutboxHeaders.ContentType, KafkaDekafOutboxHeaders.ContentType);
        Assert.Equal(KafkaOutboxHeaders.ContentEncoding, KafkaDekafOutboxHeaders.ContentEncoding);
        Assert.Equal(KafkaOutboxHeaders.CorrelationId, KafkaDekafOutboxHeaders.CorrelationId);
        Assert.Equal(KafkaOutboxHeaders.TraceParent, KafkaDekafOutboxHeaders.TraceParent);
    }

    [Fact]
    public async Task StoredTraceparentAndCorrelation_AreSentOnlyWhenPresent_AndTimestampIsTheSendTime()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(topic);
        const string trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        var correlation = Guid.NewGuid();
        // An id from an hour ago: the record must carry the send time, not the id's.
        var old = new OutboxStoredMessage(OutboxMessageIds.New(DateTimeOffset.UtcNow.AddHours(-1)), 42, new byte[] { 7, 8, 9 }, 0,
            OutboxContentFormat.Json, OutboxContentEncoding.ZstdDictionary, System.Text.Encoding.ASCII.GetBytes(trace), correlation);
        var plain = Message([1, 2]);
        var before = DateTime.UtcNow.AddSeconds(-5);

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(old));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(plain));

        var read = fixture.Read(topic);
        Assert.Equal(2, read.Count);
        var first = read[0];
        Assert.Equal(new byte[] { 7, 8, 9 }, first.Message.Value);
        Assert.Null(first.Message.Key);
        Assert.Equal(old.Id.ToString("D"), KafkaPublisherFixture.Header(first, KafkaDekafOutboxHeaders.MessageId));
        Assert.Equal("42", KafkaPublisherFixture.Header(first, KafkaDekafOutboxHeaders.Type));
        Assert.Equal(OutboxContentTypes.Json, KafkaPublisherFixture.Header(first, KafkaDekafOutboxHeaders.ContentType));
        Assert.Equal(OutboxContentTypes.ContentEncoding(OutboxContentEncoding.ZstdDictionary), KafkaPublisherFixture.Header(first, KafkaDekafOutboxHeaders.ContentEncoding));
        Assert.Equal(correlation.ToString("D"), KafkaPublisherFixture.Header(first, KafkaDekafOutboxHeaders.CorrelationId));
        Assert.Equal(trace, KafkaPublisherFixture.Header(first, KafkaDekafOutboxHeaders.TraceParent));
        Assert.InRange(first.Message.Timestamp.UtcDateTime, before, DateTime.UtcNow.AddSeconds(5));
        var second = read[1];
        Assert.Equal(new byte[] { 1, 2 }, second.Message.Value);
        Assert.Equal(["message-id", "type", "content-type"], second.Message.Headers.Select(header => header.Key));
    }

    /// <summary>
    /// Dekaf's awaited produce call starts a span when the host listens to its activity source and then adds a traceparent
    /// of its own after the stored one; its call with a delivery handler adds none. Pinned so a client update that changes
    /// either is noticed, because the README tells hosts what a consumer finds.
    /// </summary>
    [Fact]
    public async Task HostListeningToDekafsActivitySource_KeepsTheStoredTraceparentFirst_AndOnlyTheSinglePathGetsASecondOne()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Dekaf",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(topic);
        const string trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message([1], traceParent: trace)));
        var batch = KafkaPublisherFixture.Unset(2);
        await publisher.PublishBatchAsync([Message([2], traceParent: trace), Message([3], traceParent: trace)], batch, 4);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(Message([4], traceParent: trace)));

        Assert.All(batch, result => AssertStatus(OutboxPublishStatus.Published, result));
        static string[] TraceParents(Confluent.Kafka.ConsumeResult<byte[]?, byte[]> record) =>
            [.. record.Message.Headers.Where(header => header.Key == KafkaDekafOutboxHeaders.TraceParent)
                .Select(header => System.Text.Encoding.ASCII.GetString(header.GetValueBytes()))];
        var read = fixture.Read(topic).ToDictionary(record => record.Message.Value[0], TraceParents);
        Assert.Equal(2, read[1].Length);
        Assert.Equal(trace, read[1][0]);
        Assert.NotEqual(trace, read[1][1]);
        Assert.Equal([trace], read[2]);
        Assert.Equal([trace], read[3]);
        Assert.Equal([trace], read[4]);
    }

    [Fact]
    public async Task TopicForType_RoutesByType_AndNullFallsBackToTheDefault()
    {
        var fallback = await fixture.CreateTopicAsync();
        var special = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(fallback, options => options.TopicForType = id => id == 7 ? special : null);

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message([1], typeId: 7)));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message([2], typeId: 8)));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message([3], typeId: 7)));

        Assert.Equal([[1], [3]], fixture.Read(special).Select(record => record.Message.Value));
        Assert.Equal([[2]], fixture.Read(fallback).Select(record => record.Message.Value));
    }

    [Fact]
    public async Task ExplicitContentType_OverridesTheStoredFormat()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(topic, options => options.ContentType = "application/vnd.test");

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));

        Assert.Equal("application/vnd.test", KafkaPublisherFixture.Header(Assert.Single(fixture.Read(topic)), KafkaDekafOutboxHeaders.ContentType));
    }

    [Fact]
    public async Task KeyByCorrelationId_SendsTheCorrelationTextAsTheKey_OnBothProducers_AndNoKeyWithoutOne()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(topic, options => options.KeyByCorrelationId = true);
        var correlation = Guid.NewGuid();

        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message([1], correlationId: correlation)));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAloneAsync(Message([2], correlationId: correlation)));
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message([3])));

        var read = fixture.Read(topic);
        Assert.Equal(3, read.Count);
        var keyed = read.Where(record => record.Message.Key is not null).ToList();
        Assert.Equal(2, keyed.Count);
        Assert.All(keyed, record => Assert.Equal(correlation.ToString("D"), System.Text.Encoding.ASCII.GetString(record.Message.Key!)));
        Assert.Null(read.Single(record => record.Message.Value.SequenceEqual(new byte[] { 3 })).Message.Key);
    }

    /// <summary>
    /// A host that moves from the Confluent publisher to this one on a topic with several partitions keeps each correlation
    /// id on its partition: librdkafka places a key by CRC32 and Dekaf by Murmur2 unless it is told otherwise.
    /// </summary>
    [Fact]
    public async Task KeyByCorrelationId_PlacesAKeyOnThePartitionTheConfluentPublisherPlacesItOn()
    {
        const int Partitions = 6;
        var topic = $"outbox-{Guid.NewGuid():N}";
        using (var admin = new Confluent.Kafka.AdminClientBuilder(new Confluent.Kafka.AdminClientConfig { BootstrapServers = fixture.BootstrapServers }).Build())
            await admin.CreateTopicsAsync([new Confluent.Kafka.Admin.TopicSpecification { Name = topic, NumPartitions = Partitions, ReplicationFactor = 1 }]);
        var correlations = Enumerable.Range(0, 48).Select(_ => Guid.NewGuid()).ToArray();
        await using (var confluent = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic, KeyByCorrelationId = true }))
            foreach (var correlation in correlations) AssertStatus(OutboxPublishStatus.Published, await confluent.PublishAsync(Message([1], correlationId: correlation)));
        await using (var dekaf = fixture.Publisher(topic, options => options.KeyByCorrelationId = true))
        {
            // Half through each path: the single publish and the batch hand records to the client by different calls.
            foreach (var correlation in correlations[..24]) AssertStatus(OutboxPublishStatus.Published, await dekaf.PublishAsync(Message([2], correlationId: correlation)));
            var results = KafkaPublisherFixture.Unset(24);
            await dekaf.PublishBatchAsync(correlations[24..].Select(correlation => Message([2], correlationId: correlation)).ToArray(), results, maxInFlight: 8);
            Assert.All(results, result => AssertStatus(OutboxPublishStatus.Published, result));
        }

        var partitionsByKey = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        using var consumer = new Confluent.Kafka.ConsumerBuilder<byte[]?, byte[]>(new Confluent.Kafka.ConsumerConfig
        {
            BootstrapServers = fixture.BootstrapServers, GroupId = $"outbox-test-{Guid.NewGuid():N}", EnableAutoCommit = false, EnablePartitionEof = true,
        }).Build();
        consumer.Assign(Enumerable.Range(0, Partitions).Select(partition => new Confluent.Kafka.TopicPartitionOffset(topic, partition, Confluent.Kafka.Offset.Beginning)));
        var ended = new HashSet<int>();
        var patience = Stopwatch.StartNew();
        while (ended.Count < Partitions)
        {
            Assert.True(patience.Elapsed < TimeSpan.FromSeconds(30), "The topic was not read to its end.");
            if (consumer.Consume(TimeSpan.FromMilliseconds(500)) is not { } read) continue;
            if (read.IsPartitionEOF)
            {
                ended.Add(read.Partition.Value);
                continue;
            }
            // ! Every message of this test has a key.
            var key = System.Text.Encoding.ASCII.GetString(read.Message.Key!);
            if (!partitionsByKey.TryGetValue(key, out var seen)) partitionsByKey[key] = seen = [];
            seen.Add(read.Partition.Value);
        }
        Assert.Equal(correlations.Length, partitionsByKey.Count);
        // 48 keys over 6 partitions: a test that passed by every key landing on one partition would prove nothing.
        Assert.True(partitionsByKey.Values.SelectMany(partitions => partitions).Distinct().Count() > 1, "Every key landed on one partition.");
        Assert.All(partitionsByKey, placed => Assert.True(placed.Value.Count == 1,
            $"{placed.Key} is on partitions {string.Join(", ", placed.Value)}: the two publishers placed it differently."));
    }

    /// <summary>Each record in flight has its own header arrays: a publish that reused another's would send a wrong id.</summary>
    [Fact]
    public async Task ConcurrentPublishes_AreAllPublished_WithExactBodiesAndTheirOwnIds()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(topic);
        var messages = Enumerable.Range(0, 600).Select(i =>
        {
            var id = OutboxMessageIds.New();
            // The body repeats the id, so a header that belongs to another record shows.
            var body = id.ToByteArray().Concat(new byte[i % 97]).ToArray();
            return new OutboxStoredMessage(id, 1, body, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None,
                CorrelationId: i % 3 == 0 ? Guid.NewGuid() : null);
        }).ToArray();

        var results = new OutboxPublishResult[messages.Length];
        await Parallel.ForAsync(0, messages.Length, new ParallelOptions { MaxDegreeOfParallelism = 32 },
            async (i, ct) => results[i] = await publisher.PublishAsync(messages[i], ct));

        Assert.All(results, result => AssertStatus(OutboxPublishStatus.Published, result));
        var read = fixture.Read(topic);
        Assert.Equal(messages.Length, read.Count);
        var expected = messages.ToDictionary(message => message.Id);
        foreach (var record in read)
        {
            var id = Guid.Parse(KafkaPublisherFixture.Header(record, KafkaDekafOutboxHeaders.MessageId)!);
            Assert.True(expected.Remove(id, out var message), "A record arrived twice or with an id that was not sent.");
            Assert.Equal(message.Content.ToArray(), record.Message.Value);
            Assert.Equal(id, new Guid(record.Message.Value.AsSpan(0, 16)));
            Assert.Equal(message.CorrelationId?.ToString("D"), KafkaPublisherFixture.Header(record, KafkaDekafOutboxHeaders.CorrelationId));
        }
        Assert.Empty(expected);
        Assert.Equal(0, publisher.InFlight);
    }

    /// <summary>The client waits its whole maximum block for a topic it cannot find; only the first publish may pay that.</summary>
    [Fact]
    public async Task UnknownTopic_IsUnavailable_AndTheNextPublishSharesTheResultWithoutWaitingAgain()
    {
        var existing = await fixture.CreateTopicAsync();
        var missing = $"outbox-missing-{Guid.NewGuid():N}";
        await using var publisher = fixture.Publisher(existing, options => options.TopicForType = id => id == 9 ? missing : null, seconds: 3);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));

        var first = await publisher.PublishAsync(Message(typeId: 9));
        var clock = Stopwatch.StartNew();
        var second = await publisher.PublishAsync(Message(typeId: 9));
        var secondTook = clock.Elapsed;

        AssertStatus(OutboxPublishStatus.Unavailable, first);
        Assert.Contains(missing, first.Error);
        AssertStatus(OutboxPublishStatus.Unavailable, second);
        Assert.Equal(first.Error, second.Error);
        // 2 s, not 1: waiting again would block the full 3 s maximum block (seconds: 3), so 2 s still tells the two apart
        // and leaves a slow shared runner room.
        Assert.True(secondTook < TimeSpan.FromSeconds(2), $"The second publish waited {secondTook}.");
        // The other topic is not held back by the missing one.
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
    }

    [Fact]
    public async Task ATopicCreatedAfterItWasNotFound_IsPublishedToOnceTheFailureIsNoLongerFresh()
    {
        var topic = $"outbox-late-{Guid.NewGuid():N}";
        await using var publisher = fixture.Publisher(topic, seconds: 3);
        AssertStatus(OutboxPublishStatus.Unavailable, await publisher.PublishAsync(Message()));

        using (var admin = new Confluent.Kafka.AdminClientBuilder(new Confluent.Kafka.AdminClientConfig { BootstrapServers = fixture.BootstrapServers }).Build())
            await admin.CreateTopicsAsync([new Confluent.Kafka.Admin.TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);

        var patience = Stopwatch.StartNew();
        OutboxPublishResult result;
        while ((result = await publisher.PublishAsync(Message([5]))).Status != OutboxPublishStatus.Published)
        {
            AssertStatus(OutboxPublishStatus.Unavailable, result);
            Assert.True(patience.Elapsed < TimeSpan.FromSeconds(30), "The topic exists and was not published to.");
            await Task.Delay(100);
        }
        Assert.Contains(fixture.Read(topic), record => record.Message.Value.SequenceEqual(new byte[] { 5 }));
    }

    [Fact]
    public async Task MessageOverTheTopicLimit_IsRejectedAlone_WhileTheRestOfTheBatchIsPublished()
    {
        var topic = await fixture.CreateTopicAsync(new Dictionary<string, string> { ["max.message.bytes"] = "3000" });
        await using var publisher = fixture.Publisher(topic);
        var messages = Enumerable.Range(0, 6).Select(i => Message(i == 2 ? new byte[5000] : [(byte)i])).ToArray();
        var results = KafkaPublisherFixture.Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 16);

        for (var i = 0; i < results.Length; i++)
            AssertStatus(i == 2 ? OutboxPublishStatus.Rejected : OutboxPublishStatus.Published, results[i]);
        Assert.Contains(nameof(ErrorCode.MessageTooLarge), results[2].Error);
        Assert.Equal(5, fixture.Read(topic).Count);
    }

    /// <summary>
    /// Dekaf 1.29.0's builder cannot raise the client's request size limit of 1 MiB, and the client answers a larger value
    /// with an ArgumentOutOfRangeException, which would be retried. The publisher's own limit dead-letters it at once.
    /// </summary>
    [Fact]
    public async Task MessageOverMaxMessageBytes_IsRejectedWithoutBeingSent_OnEveryPath_AndTheLargestAllowedIsPublished()
    {
        var topic = await fixture.CreateTopicAsync(new Dictionary<string, string> { ["max.message.bytes"] = "4000000" });
        await using var publisher = fixture.Publisher(topic);
        var tooLarge = Message(new byte[KafkaDekafOutboxPublisherOptions.DefaultMaxMessageBytes + 1]);
        var largest = new OutboxStoredMessage(OutboxMessageIds.New(), 1, new byte[KafkaDekafOutboxPublisherOptions.DefaultMaxMessageBytes], 0,
            OutboxContentFormat.Json, OutboxContentEncoding.ZstdDictionary,
            System.Text.Encoding.ASCII.GetBytes("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"), Guid.NewGuid());

        var single = await publisher.PublishAsync(tooLarge);
        var alone = await publisher.PublishAloneAsync(tooLarge);
        var batch = KafkaPublisherFixture.Unset(2);
        await publisher.PublishBatchAsync([tooLarge, largest], batch, 4);

        AssertStatus(OutboxPublishStatus.Rejected, single);
        Assert.Contains("MaxMessageBytes", single.Error);
        AssertStatus(OutboxPublishStatus.Rejected, alone);
        AssertStatus(OutboxPublishStatus.Rejected, batch[0]);
        AssertStatus(OutboxPublishStatus.Published, batch[1]);
        Assert.Equal(KafkaDekafOutboxPublisherOptions.DefaultMaxMessageBytes, Assert.Single(fixture.Read(topic)).Message.Value.Length);
        Assert.Equal(0, publisher.InFlight);
    }

    [Fact]
    public async Task Batch_IsReportedPerMessage_AndArrivesInOrderWithItsBodies()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(topic);
        var messages = Enumerable.Range(0, 250).Select(i => Message(BitConverter.GetBytes(i))).ToArray();
        var results = KafkaPublisherFixture.Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 16);

        Assert.All(results, result => AssertStatus(OutboxPublishStatus.Published, result));
        var read = fixture.Read(topic);
        Assert.Equal(Enumerable.Range(0, 250), read.Select(record => BitConverter.ToInt32(record.Message.Value)));
        Assert.Equal(messages.Select(message => message.Id.ToString("D")),
            read.Select(record => KafkaPublisherFixture.Header(record, KafkaDekafOutboxHeaders.MessageId)));
        Assert.Equal(0, publisher.InFlight);
    }

    [Fact]
    public async Task Batch_NeverHasMoreThanTheLimitHandedOverAndUnreported()
    {
        var topic = await fixture.CreateTopicAsync();
        int handedOver = 0, reported = 0, most = 0;
        await using var publisher = fixture.Publisher(topic, fire: (producer, name, key, value, headers, handler) =>
        {
            var outstanding = Interlocked.Increment(ref handedOver) - Volatile.Read(ref reported);
            int seen;
            while (outstanding > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, outstanding, seen) != seen) { }
            return KafkaDekafTestSupport.Real(producer, name, key, value, headers, (metadata, error) =>
            {
                Interlocked.Increment(ref reported);
                handler(metadata, error);
            });
        });
        var messages = Enumerable.Range(0, 200).Select(i => Message([(byte)i])).ToArray();
        var results = KafkaPublisherFixture.Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 8);

        Assert.All(results, result => AssertStatus(OutboxPublishStatus.Published, result));
        Assert.InRange(most, 1, 8);
        Assert.Equal(200, handedOver);
    }

    [Fact]
    public async Task UnknownTopic_IsUnavailableForTheWholeBatch_AndOnlyItsFirstMessageWaits()
    {
        var existing = await fixture.CreateTopicAsync();
        var missing = $"outbox-missing-{Guid.NewGuid():N}";
        await using var publisher = fixture.Publisher(existing, options => options.TopicForType = id => id == 9 ? missing : null, seconds: 3);
        var messages = Enumerable.Range(0, 20).Select(i => Message([(byte)i], typeId: i % 2 == 0 ? 9 : 1)).ToArray();
        var results = KafkaPublisherFixture.Unset(messages.Length);
        var clock = Stopwatch.StartNew();

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 16);

        for (var i = 0; i < results.Length; i++)
            AssertStatus(i % 2 == 0 ? OutboxPublishStatus.Unavailable : OutboxPublishStatus.Published, results[i]);
        // One maximum block of three seconds, not ten of them.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"The batch took {clock.Elapsed}.");
        Assert.Equal(10, fixture.Read(existing).Count);
    }

    [Fact]
    public async Task PreCanceledPublish_Throws_AndSendsNothing()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(topic);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishAsync(Message(), canceled.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishAloneAsync(Message(), canceled.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            publisher.PublishBatchAsync([Message()], KafkaPublisherFixture.Unset(1), 4, canceled.Token).AsTask());

        Assert.Empty(fixture.Read(topic));
    }

    /// <summary>No broker listens there: the start fails after the maximum block, and the publishes behind it must not each wait that long.</summary>
    [Fact]
    public async Task UnreachableBroker_IsAnOutage_AndPublishesBehindTheFailedStartShareIt()
    {
        await using var publisher = new KafkaDekafOutboxPublisher(KafkaDekafTestSupport.Configure("127.0.0.1:1", seconds: 3),
            new KafkaDekafOutboxPublisherOptions { Topic = "outbox-unreachable" });
        var clock = Stopwatch.StartNew();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => publisher.PublishAsync(Message()).AsTask()));
        var batch = KafkaPublisherFixture.Unset(3);
        await publisher.PublishBatchAsync([Message(), Message(), Message()], batch, 4);

        Assert.All(results.Concat(batch), result => AssertStatus(OutboxPublishStatus.Outage, result));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Eleven publishes took {clock.Elapsed}; one start takes three seconds.");
    }

    [Fact]
    public async Task DisposeDuringConcurrentPublishes_WaitsForThem_AndLaterCallsReportAnOutage()
    {
        var topic = await fixture.CreateTopicAsync();
        var publisher = fixture.Publisher(topic);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));
        var publishes = Enumerable.Range(0, 200).Select(i => publisher.PublishAsync(Message([(byte)i])).AsTask()).ToArray();

        await publisher.DisposeAsync();
        await publisher.DisposeAsync();

        var results = await Task.WhenAll(publishes);
        // Each was published before the producer closed, or met the closed publisher; none is charged as its own failure.
        Assert.All(results, result => Assert.Contains(result.Status, new[] { OutboxPublishStatus.Published, OutboxPublishStatus.Outage, OutboxPublishStatus.Unavailable }));
        // A record whose report did not come before the producer closed may have arrived all the same.
        var published = results.Count(result => result.Status == OutboxPublishStatus.Published);
        var unknown = results.Count(result => result.Status == OutboxPublishStatus.Unavailable);
        Assert.InRange(fixture.Read(topic).Count, 1 + published, 1 + published + unknown);
        AssertStatus(OutboxPublishStatus.Outage, await publisher.PublishAsync(Message()));
        AssertStatus(OutboxPublishStatus.Outage, await publisher.PublishAloneAsync(Message()));
        var batch = KafkaPublisherFixture.Unset(2);
        await publisher.PublishBatchAsync([Message(), Message()], batch, 4);
        Assert.All(batch, result => AssertStatus(OutboxPublishStatus.Outage, result));
    }
}

/// <summary>The Dekaf publisher with the call into the client replaced, so a test decides when and how a record is reported.</summary>
[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaDekafHandOverTests(KafkaPublisherFixture fixture)
{
    private static OutboxStoredMessage Message(byte[]? content = null, int typeId = 1) => KafkaPublisherFixture.Message(content, typeId);

    private static void AssertStatus(OutboxPublishStatus expected, OutboxPublishResult result) =>
        Assert.True(expected == result.Status, $"Expected {expected}, got {result.Status}: {result.Error}");

    private static readonly RecordMetadata Delivered = default;

    /// <summary>Takes every record without sending it and keeps its handler, so the test reports it when it wants.</summary>
    private sealed class HeldClient
    {
        public ConcurrentQueue<(Action<RecordMetadata, Exception?> Handler, DekafHeaders Headers, byte[]? Key)> Records { get; } = new();
        public int Outstanding;
        public int MostOutstanding;

        public ValueTask Fire(IKafkaProducer<byte[], ReadOnlyMemory<byte>> producer, string topic, byte[]? key, ReadOnlyMemory<byte> value,
            DekafHeaders headers, Action<RecordMetadata, Exception?> handler)
        {
            var outstanding = Interlocked.Increment(ref Outstanding);
            int seen;
            while (outstanding > (seen = Volatile.Read(ref MostOutstanding)) && Interlocked.CompareExchange(ref MostOutstanding, outstanding, seen) != seen) { }
            Records.Enqueue((handler, headers, key));
            return KafkaDekafTestSupport.Appended;
        }

        public void Report(Exception? error = null)
        {
            Assert.True(Records.TryDequeue(out var record), "No record is with the client.");
            Interlocked.Decrement(ref Outstanding);
            record.Handler(default, error);
        }

        public async Task WaitForAsync(int records)
        {
            var patience = Stopwatch.StartNew();
            while (Records.Count < records)
            {
                Assert.True(patience.Elapsed < TimeSpan.FromSeconds(30), $"{Records.Count} of {records} records reached the client.");
                await Task.Delay(10);
            }
        }
    }

    /// <summary>One message through the batch path, which hands records over with a delivery handler.</summary>
    private static async Task<OutboxPublishResult> HandOverAsync(KafkaDekafOutboxPublisher publisher, CancellationToken ct = default)
    {
        var results = KafkaPublisherFixture.Unset(1);
        await publisher.PublishBatchAsync([Message()], results, maxInFlight: 4, ct);
        return results[0];
    }

    [Fact]
    public async Task CanceledWaitForTheReport_IsUnavailable_AndTheLateReportDoesNotReachTheNextSend()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        await using var publisher = fixture.Publisher(topic, fire: client.Fire);
        using var deadline = new CancellationTokenSource();
        var abandoned = HandOverAsync(publisher, deadline.Token);
        await client.WaitForAsync(1);

        await deadline.CancelAsync();
        var result = await abandoned;
        var next = HandOverAsync(publisher);
        await client.WaitForAsync(2);
        // The first record's report comes now, late, and as a failure: the second publish must not get it.
        client.Report(new KafkaException(ErrorCode.InvalidRecord, "late"));
        await Task.Delay(100);

        AssertStatus(OutboxPublishStatus.Unavailable, result);
        Assert.Contains("may still arrive", result.Error);
        Assert.False(next.IsCompleted, "The next publish took the report of the one before it.");
        client.Report();
        AssertStatus(OutboxPublishStatus.Published, await next);
        Assert.Equal(0, publisher.InFlight);
    }

    /// <summary>
    /// While the client's hand-over is pending it may still read the content and the headers, and it takes no token: the
    /// publish stays until it completes, also past the deadline.
    /// </summary>
    [Fact]
    public async Task PendingHandOver_IsWaitedOutPastTheDeadline_BecauseTheClientMayStillReadTheMessage()
    {
        var topic = await fixture.CreateTopicAsync();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<RecordMetadata, Exception?>? handler = null;
        await using var publisher = fixture.Publisher(topic, fire: (_, _, _, _, _, report) =>
        {
            handler = report;
            return new ValueTask(pending.Task);
        });
        using var deadline = new CancellationTokenSource();
        var batch = HandOverAsync(publisher, deadline.Token);
        while (handler is null) await Task.Delay(10);

        await deadline.CancelAsync();
        await Task.Delay(200);
        Assert.False(batch.IsCompleted, "The publish returned while the client could still read the message.");

        // The buffer stayed full for the maximum block: the client gives the failure to the handler, then ends the hand-over.
        handler(default, new KafkaTimeoutException(TimeoutKind.MaxBlock, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), "buffer full"));
        pending.SetResult();
        AssertStatus(OutboxPublishStatus.Unavailable, await batch);
        Assert.Equal(0, publisher.InFlight);
    }

    /// <summary>The client's contract is that a hand-over never fails; if one does and no report came, the record is settled once all the same.</summary>
    [Fact]
    public async Task HandOverThatFailsOutsideTheHandler_SettlesTheRecordOnce()
    {
        var topic = await fixture.CreateTopicAsync();
        Action<RecordMetadata, Exception?>? handler = null;
        await using var publisher = fixture.Publisher(topic, fire: (_, _, _, _, _, report) =>
        {
            handler = report;
            return ValueTask.FromException(new KafkaException(ErrorCode.NotEnoughReplicas, "append failed"));
        });

        var result = await HandOverAsync(publisher);
        // A report that comes after all changes nothing and is not counted again.
        handler!(default, null);

        AssertStatus(OutboxPublishStatus.Unavailable, result);
        Assert.Equal(0, publisher.InFlight);
    }

    [Fact]
    public async Task ACallTheClientRefuses_BecauseItIsDisposed_IsAnOutage_AndLeavesNothingInFlight()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = fixture.Publisher(topic,
            fire: (_, _, _, _, _, _) => throw new ObjectDisposedException("KafkaProducer"),
            produce: (_, _, _, _, _, _) => throw new ObjectDisposedException("KafkaProducer"));

        var single = await publisher.PublishAsync(Message());
        var alone = await publisher.PublishAloneAsync(Message());
        var batch = KafkaPublisherFixture.Unset(3);
        await publisher.PublishBatchAsync([Message(), Message(), Message()], batch, 4);

        AssertStatus(OutboxPublishStatus.Outage, single);
        AssertStatus(OutboxPublishStatus.Outage, alone);
        Assert.All(batch, result => AssertStatus(OutboxPublishStatus.Outage, result));
        Assert.Equal(0, publisher.InFlight);
    }

    /// <summary>
    /// The broker's answer that a topic is unknown reaches the result as a missing destination on every path when TopicForType
    /// is set, and as a plain Unavailable with one topic.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownTopicAnswer_IsAMissingDestination_OnEveryPath_OnlyWithSeveralTopics(bool topicForType)
    {
        var topic = await fixture.CreateTopicAsync();
        static KafkaException Unknown() => new(ErrorCode.UnknownTopicOrPartition, "unknown topic");
        await using var publisher = fixture.Publisher(topic,
            options => { if (topicForType) options.TopicForType = static _ => null; },
            fire: (_, _, _, _, _, report) =>
            {
                report(default, Unknown());
                return ValueTask.CompletedTask;
            },
            produce: (_, _, _, _, _, _) => throw Unknown());

        var single = await publisher.PublishAsync(Message());
        var batch = KafkaPublisherFixture.Unset(2);
        await publisher.PublishBatchAsync([Message(), Message()], batch, 4);

        Assert.All(batch.Append(single), result =>
        {
            AssertStatus(OutboxPublishStatus.Unavailable, result);
            Assert.Equal(topicForType, result.DestinationMissing);
        });
    }

    /// <summary>A second report for one record is against the client's contract; it must not count the record out twice.</summary>
    [Fact]
    public async Task ASecondReportForOneRecord_IsIgnored()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        await using var publisher = fixture.Publisher(topic, fire: client.Fire);
        var publish = HandOverAsync(publisher);
        await client.WaitForAsync(1);
        Assert.True(client.Records.TryPeek(out var record));

        record.Handler(Delivered, null);
        record.Handler(Delivered, new KafkaException(ErrorCode.InvalidRecord, "second"));

        AssertStatus(OutboxPublishStatus.Published, await publish);
        Assert.Equal(0, publisher.InFlight);
    }

    /// <summary>
    /// The client gives a batch-wide rejection to every record of the batch. In the shared producer that is not the record's
    /// own failure, on either of its paths; sent alone it is.
    /// </summary>
    [Fact]
    public async Task ABatchWideRejection_IsInterrupted_AndRejectedWhenTheRecordWasSentAlone()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        await using var publisher = fixture.Publisher(topic, fire: client.Fire,
            produce: (_, _, _, _, _, _) => ValueTask.FromException<RecordMetadata>(new KafkaException(ErrorCode.InvalidRecord, "Produce failed: InvalidRecord")));

        var single = await publisher.PublishAsync(Message());
        var shared = HandOverAsync(publisher);
        await client.WaitForAsync(1);
        client.Report(new KafkaException(ErrorCode.InvalidRecord, "Produce failed: InvalidRecord"));
        var alone = publisher.PublishAloneAsync(Message()).AsTask();
        await client.WaitForAsync(1);
        client.Report(new KafkaException(ErrorCode.InvalidRecord, "Produce failed: InvalidRecord"));

        AssertStatus(OutboxPublishStatus.Interrupted, single);
        AssertStatus(OutboxPublishStatus.Interrupted, await shared);
        AssertStatus(OutboxPublishStatus.Rejected, await alone);
        Assert.Equal(0, publisher.InFlight);
    }

    /// <summary>
    /// The awaited call takes the token: at the deadline the publish returns, and the record may or may not be with the
    /// client. Its header arrays may be, so the next publish gets new ones; after a delivered record they are used again.
    /// </summary>
    [Fact]
    public async Task CanceledSinglePublish_IsUnavailable_AndItsHeaderArraysAreNotUsedAgain()
    {
        var topic = await fixture.CreateTopicAsync();
        var calls = new ConcurrentQueue<(byte[] Id, TaskCompletionSource<RecordMetadata> Outcome)>();
        await using var publisher = fixture.Publisher(topic, produce: (_, _, _, _, headers, ct) =>
        {
            Assert.True(MemoryMarshal.TryGetArray(headers[0].Value, out var id));
            var outcome = new TaskCompletionSource<RecordMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
            calls.Enqueue((id.Array!, outcome));
            return new ValueTask<RecordMetadata>(outcome.Task.WaitAsync(ct));
        });

        async Task<(OutboxPublishResult Result, byte[] Id)> PublishAsync(bool deliver)
        {
            using var deadline = new CancellationTokenSource();
            var publish = publisher.PublishAsync(Message(), deadline.Token).AsTask();
            while (calls.IsEmpty) await Task.Delay(10);
            Assert.True(calls.TryDequeue(out var call));
            if (deliver) call.Outcome.SetResult(default);
            else await deadline.CancelAsync();
            return (await publish, call.Id);
        }

        var first = await PublishAsync(deliver: true);
        var second = await PublishAsync(deliver: true);
        var canceled = await PublishAsync(deliver: false);
        var afterCanceled = await PublishAsync(deliver: true);

        AssertStatus(OutboxPublishStatus.Published, first.Result);
        Assert.Same(first.Id, second.Id);
        AssertStatus(OutboxPublishStatus.Unavailable, canceled.Result);
        Assert.Contains("may still arrive", canceled.Result.Error);
        Assert.Same(second.Id, canceled.Id);
        Assert.NotSame(canceled.Id, afterCanceled.Id);
        Assert.Equal(0, publisher.InFlight);
    }

    /// <summary>
    /// Kafka has no setting for one record per batch, so the isolated producer gets the next record only when the one before
    /// it was reported, also when that one's caller stopped waiting at its deadline.
    /// </summary>
    [Fact]
    public async Task PublishAlone_HandsOverOneRecordAtATime_AlsoAfterACallerGaveUpWaiting()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        await using var publisher = fixture.Publisher(topic, fire: client.Fire);
        using var deadline = new CancellationTokenSource();
        var first = publisher.PublishAloneAsync(Message(), deadline.Token).AsTask();
        await client.WaitForAsync(1);
        var others = Enumerable.Range(0, 5).Select(_ => publisher.PublishAloneAsync(Message()).AsTask()).ToArray();
        using var held = new CancellationTokenSource();
        var heldBack = publisher.PublishAloneAsync(Message(), held.Token).AsTask();

        await deadline.CancelAsync();
        AssertStatus(OutboxPublishStatus.Unavailable, await first);
        await Task.Delay(200);
        // The first record is still with the client, so none of the others was handed over.
        Assert.Single(client.Records);
        await held.CancelAsync();
        AssertStatus(OutboxPublishStatus.NotSent, await heldBack);

        for (var reported = 0; reported < 6; reported++)
        {
            await client.WaitForAsync(1);
            client.Report();
        }
        Assert.All(await Task.WhenAll(others), result => AssertStatus(OutboxPublishStatus.Published, result));
        Assert.Equal(1, client.MostOutstanding);
    }

    /// <summary>
    /// The header arrays of a record are written again only after the client delivered it. After a failure the next record
    /// gets new ones, so a client that reported a failure and appended the record later could not send the wrong bytes.
    /// </summary>
    [Fact]
    public async Task AfterAFailedDelivery_TheNextRecordGetsNewHeaderArrays_AndAfterADeliveredOneTheSameOnes()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        await using var publisher = fixture.Publisher(topic, fire: client.Fire);

        async Task<byte[]> IdArrayOfNextPublishAsync(Exception? outcome)
        {
            var publish = HandOverAsync(publisher);
            await client.WaitForAsync(1);
            Assert.True(client.Records.TryPeek(out var record));
            Assert.True(MemoryMarshal.TryGetArray(record.Headers[0].Value, out var id));
            client.Report(outcome);
            await publish;
            return id.Array!;
        }

        var first = await IdArrayOfNextPublishAsync(outcome: null);
        var afterDelivered = await IdArrayOfNextPublishAsync(new KafkaTimeoutException(TimeoutKind.Delivery, TimeSpan.Zero, TimeSpan.Zero, "timed out"));
        var afterFailed = await IdArrayOfNextPublishAsync(outcome: null);

        Assert.Same(first, afterDelivered);
        Assert.NotSame(afterDelivered, afterFailed);
    }

    [Fact]
    public async Task DeadlineInABatch_HandedOverAreUnavailable_TheRestNotSent_AndLateReportsWriteNothing()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        await using var publisher = fixture.Publisher(topic, fire: client.Fire);
        var messages = Enumerable.Range(0, 10).Select(i => Message([(byte)i])).ToArray();
        var results = KafkaPublisherFixture.Unset(messages.Length);
        using var deadline = new CancellationTokenSource();
        var batch = publisher.PublishBatchAsync(messages, results, maxInFlight: 4, deadline.Token).AsTask();
        await client.WaitForAsync(4);
        client.Report();
        await client.WaitForAsync(4);

        await deadline.CancelAsync();
        await batch;
        var atReturn = results.ToArray();
        while (client.Records.TryDequeue(out var late)) late.Handler(default, null);

        AssertStatus(OutboxPublishStatus.Published, atReturn[0]);
        for (var i = 1; i <= 4; i++) AssertStatus(OutboxPublishStatus.Unavailable, atReturn[i]);
        for (var i = 5; i < 10; i++) AssertStatus(OutboxPublishStatus.NotSent, atReturn[i]);
        Assert.Equal(atReturn, results);
        Assert.Equal(0, publisher.InFlight);
    }

    [Fact]
    public async Task DisposeAfterTheDrainDeadline_SettlesWhatTheClientNeverReported()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        var publisher = new KafkaDekafOutboxPublisher(KafkaDekafTestSupport.Configure(fixture.BootstrapServers),
            new KafkaDekafOutboxPublisherOptions { Topic = topic }, produce: null, client.Fire, drainTimeout: TimeSpan.FromMilliseconds(200));
        var alone = publisher.PublishAloneAsync(Message()).AsTask();
        var results = KafkaPublisherFixture.Unset(2);
        var batch = publisher.PublishBatchAsync([Message(), Message()], results, 4).AsTask();
        await client.WaitForAsync(3);

        await publisher.DisposeAsync();

        AssertStatus(OutboxPublishStatus.Unavailable, await alone.WaitAsync(TimeSpan.FromSeconds(30)));
        await batch.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(results, result => AssertStatus(OutboxPublishStatus.Unavailable, result));
        Assert.Equal(0, publisher.InFlight);
    }

    private static string? Unroutable(int typeId) => typeId == 9 ? throw new InvalidOperationException("No topic is known for type 9.") : null;

    /// <summary>
    /// A TopicForType that throws fails its own message, as on the Confluent publisher. It must not keep the isolated
    /// producer's turn, which would hold back every later retry, nor take the other results of a batch with it.
    /// </summary>
    [Fact]
    public async Task TopicForTypeThatThrows_FailsItsOwnMessage_OnEveryPath_AndTheRecordsAfterItStillGo()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        await using var publisher = fixture.Publisher(topic, options => options.TopicForType = Unroutable, fire: client.Fire,
            produce: static (_, _, _, _, _, _) => ValueTask.FromResult(Delivered));

        var single = await publisher.PublishAsync(Message(typeId: 9));
        AssertStatus(OutboxPublishStatus.Failed, single);
        Assert.Contains("No topic is known for type 9.", single.Error, StringComparison.Ordinal);
        AssertStatus(OutboxPublishStatus.Published, await publisher.PublishAsync(Message()));

        AssertStatus(OutboxPublishStatus.Failed, await publisher.PublishAloneAsync(Message(typeId: 9)));
        var alone = publisher.PublishAloneAsync(Message()).AsTask();
        await client.WaitForAsync(1);
        client.Report();
        AssertStatus(OutboxPublishStatus.Published, await alone);

        var results = KafkaPublisherFixture.Unset(3);
        var batch = publisher.PublishBatchAsync([Message(), Message(typeId: 9), Message()], results, maxInFlight: 4).AsTask();
        await client.WaitForAsync(2);
        client.Report();
        client.Report();
        await batch;
        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Failed, OutboxPublishStatus.Published], results.Select(result => result.Status));
        Assert.Equal(0, publisher.InFlight);
    }

    /// <summary>A message list whose second read throws, as a caller's bug would.</summary>
    private sealed class BrokenList(OutboxStoredMessage first) : IReadOnlyList<OutboxStoredMessage>
    {
        public int Count => 2;
        public OutboxStoredMessage this[int index] => index == 0 ? first : throw new InvalidOperationException("The list is broken.");
        public IEnumerator<OutboxStoredMessage> GetEnumerator() => throw new NotSupportedException();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => throw new NotSupportedException();
    }

    /// <summary>A batch that ends in an exception gives up its wait for the records it handed over, so their waiters are used again.</summary>
    [Fact]
    public async Task BatchThatThrows_LetsGoOfTheRecordsItHandedOver()
    {
        var topic = await fixture.CreateTopicAsync();
        var client = new HeldClient();
        await using var publisher = fixture.Publisher(topic, fire: client.Fire);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            publisher.PublishBatchAsync(new BrokenList(Message()), KafkaPublisherFixture.Unset(2), maxInFlight: 4).AsTask());
        Assert.True(client.Records.TryPeek(out var abandoned));
        client.Report();
        Assert.Equal(0, publisher.InFlight);

        var next = HandOverAsync(publisher);
        await client.WaitForAsync(1);
        Assert.True(client.Records.TryPeek(out var reused));
        client.Report();
        AssertStatus(OutboxPublishStatus.Published, await next);
        // A delivered record's waiter comes back with its header arrays, so the same headers mean the same waiter.
        Assert.Same(abandoned.Headers, reused.Headers);
    }

    [Fact]
    public void Classify_MapsEachErrorToItsOutcome()
    {
        static KafkaTimeoutException Timeout(TimeoutKind kind) => new(kind, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), kind.ToString());
        (Exception? Error, OutboxPublishStatus Shared, OutboxPublishStatus Alone)[] cases =
        [
            (null, OutboxPublishStatus.Published, OutboxPublishStatus.Published),
            (new ProduceException(ErrorCode.MessageTooLarge, "too large"), OutboxPublishStatus.Rejected, OutboxPublishStatus.Rejected),
            (new KafkaException(ErrorCode.MessageTooLarge, "too large"), OutboxPublishStatus.Rejected, OutboxPublishStatus.Rejected),
            (new KafkaException(ErrorCode.InvalidRecord, "x"), OutboxPublishStatus.Interrupted, OutboxPublishStatus.Rejected),
            (new KafkaException(ErrorCode.CorruptMessage, "x"), OutboxPublishStatus.Interrupted, OutboxPublishStatus.Rejected),
            (new KafkaException(ErrorCode.RecordListTooLarge, "x"), OutboxPublishStatus.Interrupted, OutboxPublishStatus.Rejected),
            (Timeout(TimeoutKind.Delivery), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (Timeout(TimeoutKind.MaxBlock), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (Timeout(TimeoutKind.Metadata), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new ProduceException("Topic 'x' not found or has no partitions"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new ProduceException(ProduceErrorKind.Purged, "purged"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new ProduceException(ProduceErrorKind.ArenaAllocationFailed, "no memory"), OutboxPublishStatus.Outage, OutboxPublishStatus.Outage),
            (new ProduceException(ErrorCode.NotEnoughReplicas, "failed after 3 retries"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new ObjectDisposedException("BrokerSender"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new KafkaException(ErrorCode.UnknownTopicOrPartition, "x"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new KafkaException(ErrorCode.InvalidTopicException, "x"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new AuthorizationException(ErrorCode.TopicAuthorizationFailed, "x"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new KafkaException(ErrorCode.NotLeaderOrFollower, "x"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new KafkaException(ErrorCode.RequestTimedOut, "x"), OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable),
            (new AuthorizationException(ErrorCode.ClusterAuthorizationFailed, "x"), OutboxPublishStatus.Outage, OutboxPublishStatus.Outage),
            (new AuthenticationException("bad credentials"), OutboxPublishStatus.Outage, OutboxPublishStatus.Outage),
            (new AuthenticationException(ErrorCode.SaslAuthenticationFailed, "bad credentials"), OutboxPublishStatus.Outage, OutboxPublishStatus.Outage),
            (new KafkaException(ErrorCode.UnsupportedVersion, "x"), OutboxPublishStatus.Outage, OutboxPublishStatus.Outage),
            (new KafkaException(ErrorCode.ProducerFenced, "x"), OutboxPublishStatus.Outage, OutboxPublishStatus.Outage),
            (new KafkaException(ErrorCode.OutOfOrderSequenceNumber, "x"), OutboxPublishStatus.Outage, OutboxPublishStatus.Outage),
            (new KafkaException(ErrorCode.InvalidTimestamp, "x"), OutboxPublishStatus.Failed, OutboxPublishStatus.Failed),
            (new KafkaException(ErrorCode.PolicyViolation, "x"), OutboxPublishStatus.Failed, OutboxPublishStatus.Failed),
            (new KafkaException("no code"), OutboxPublishStatus.Failed, OutboxPublishStatus.Failed),
            (new InvalidOperationException("a bug"), OutboxPublishStatus.Failed, OutboxPublishStatus.Failed),
        ];

        foreach (var (error, shared, alone) in cases)
        {
            var whenShared = KafkaDekafOutboxPublisher.Classify(error, isolated: false);
            var whenAlone = KafkaDekafOutboxPublisher.Classify(error, isolated: true);
            Assert.True(shared == whenShared.Status, $"{error?.GetType().Name} {(error as KafkaException)?.ErrorCode}: expected {shared}, got {whenShared.Status}");
            Assert.True(alone == whenAlone.Status, $"{error?.GetType().Name} {(error as KafkaException)?.ErrorCode} alone: expected {alone}, got {whenAlone.Status}");
            if (error is not null) Assert.Contains(error.Message, whenShared.Error);
        }
    }

    /// <summary>
    /// The broker's answer that a topic is missing or closed says that the destination is missing when the publisher has more
    /// than one. A metadata timeout and a produce error without a code do not: brokers that are down look the same.
    /// </summary>
    [Fact]
    public void Classify_ABrokersAnswerThatATopicIsMissing_IsAMissingDestination_OnlyWithSeveralTopics()
    {
        static KafkaTimeoutException Metadata() => new(TimeoutKind.Metadata, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), "metadata");
        (Exception Error, bool Missing)[] cases =
        [
            (new KafkaException(ErrorCode.UnknownTopicOrPartition, "x"), true),
            (new KafkaException(ErrorCode.InvalidTopicException, "x"), true),
            (new AuthorizationException(ErrorCode.TopicAuthorizationFailed, "x"), true),
            (Metadata(), false),
            (new ProduceException("Topic 'x' not found or has no partitions"), false),
            (new KafkaException(ErrorCode.RequestTimedOut, "x"), false),
        ];

        foreach (var (error, missing) in cases)
        {
            var several = KafkaDekafOutboxPublisher.Classify(error, isolated: false, manyDestinations: true);
            Assert.Equal(OutboxPublishStatus.Unavailable, several.Status);
            Assert.True(missing == several.DestinationMissing, $"{error.GetType().Name} {(error as KafkaException)?.ErrorCode}: expected {missing}");
            Assert.False(KafkaDekafOutboxPublisher.Classify(error, isolated: false).DestinationMissing);
        }
    }

    [Fact]
    public void Constructor_RejectsAMissingTopic_ABlankContentType_AndAConfigurationDekafRefuses()
    {
        var configure = KafkaDekafTestSupport.Configure(fixture.BootstrapServers);
        Assert.Throws<ArgumentException>(() => new KafkaDekafOutboxPublisher(configure, new KafkaDekafOutboxPublisherOptions()));
        Assert.Throws<ArgumentException>(() => new KafkaDekafOutboxPublisher(configure, new KafkaDekafOutboxPublisherOptions { Topic = "t", ContentType = " " }));
        // The delivery timeout must cover the request timeout and the linger.
        Assert.Throws<InvalidOperationException>(() => new KafkaDekafOutboxPublisher(
            builder => builder.WithBootstrapServers(fixture.BootstrapServers).WithDeliveryTimeout(TimeSpan.FromSeconds(1)),
            new KafkaDekafOutboxPublisherOptions { Topic = "t" }));
    }
}

/// <summary>
/// The header state of a Dekaf record, kept as a value inside its waiter. No broker: the waiter is driven by hand, as the
/// client's handler and the sender would drive it.
/// </summary>
public sealed class KafkaDekafRecordHeadersTests
{
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private static readonly KafkaTimeoutException DeliveryTimedOut = new(TimeoutKind.Delivery, TimeSpan.Zero, TimeSpan.Zero, "timed out");

    private static OutboxStoredMessage Message(string traceParent = Trace) => new(OutboxMessageIds.New(), 1, new byte[] { 1 }, 0,
        OutboxContentFormat.Json, OutboxContentEncoding.None, System.Text.Encoding.ASCII.GetBytes(traceParent));

    private static DekafHeaders Fill(ref KafkaDekafRecordHeaders headers, in OutboxStoredMessage message) =>
        headers.Fill(message, keyByCorrelationId: false, [1], [2], contentEncoding: null, out _);

    private static byte[] ArrayOf(ReadOnlyMemory<byte> value)
    {
        Assert.True(MemoryMarshal.TryGetArray(value, out var segment));
        return segment.Array!;
    }

    // The id is the first header, the traceparent the last.
    private static byte[] IdArray(DekafHeaders headers) => ArrayOf(headers[0].Value);
    private static byte[] TraceArray(DekafHeaders headers) => ArrayOf(headers[headers.Count - 1].Value);

    /// <summary>Never connects: the waiters below need an owner, and disposal must not wait for the count they leave behind.</summary>
    private static KafkaDekafOutboxPublisher Owner() => new(builder => builder.WithBootstrapServers("localhost:1"),
        new KafkaDekafOutboxPublisherOptions { Topic = "t" }, produce: null, fire: null, drainTimeout: TimeSpan.FromMilliseconds(1));

    /// <summary>
    /// A traceparent has one length, so its buffer is made once and reused; a longer one grows it. Filled through a
    /// reference the grown buffer stays, and a copy, as the single send's pool pushes back, carries it on.
    /// </summary>
    [Fact]
    public void TraceBuffer_IsReusedWhileItFits_AndAGrownOneIsKept()
    {
        var headers = new KafkaDekafRecordHeaders();
        var first = TraceArray(Fill(ref headers, Message()));
        Assert.Same(first, TraceArray(Fill(ref headers, Message())));

        var longer = Trace + "-00";
        var grownHeaders = Fill(ref headers, Message(longer));
        var grown = TraceArray(grownHeaders);
        Assert.NotSame(first, grown);
        Assert.Equal(longer, System.Text.Encoding.ASCII.GetString(grownHeaders[grownHeaders.Count - 1].Value.Span));

        var pushedBack = headers;
        var shorter = Fill(ref pushedBack, Message());
        Assert.Same(grown, TraceArray(shorter));
        Assert.Equal(Trace, System.Text.Encoding.ASCII.GetString(shorter[shorter.Count - 1].Value.Span));
    }

    /// <summary>
    /// After a failed delivery the waiter's next record gets new header arrays, while the headers the client was given keep
    /// the failed record's bytes for as long as the client reads them; after a delivered record the same arrays come back.
    /// </summary>
    [Fact]
    public async Task Waiter_RenewsItsHeadersInPlaceAfterAFailure_AndTheClientsOldHeadersKeepTheirBytes()
    {
        await using var owner = Owner();
        var topic = new KafkaDekafOutboxPublisher.Topic("t");
        var waiter = new KafkaDekafDeliveryWaiter(owner);

        waiter.Arm(topic, probe: false);
        var failed = Fill(ref waiter.Headers, Message());
        var failedId = failed[0].Value.ToArray();
        var failedTrace = TraceArray(failed);
        waiter.Settle(DeliveryTimedOut, KafkaDekafOutboxPublisher.Classify(DeliveryTimedOut, isolated: false));
        Assert.Equal(OutboxPublishStatus.Unavailable, (await waiter.WaitAsync(CancellationToken.None)).Status);

        waiter.Arm(topic, probe: false);
        var renewed = Fill(ref waiter.Headers, Message());
        Assert.NotSame(failed, renewed);
        Assert.NotSame(IdArray(failed), IdArray(renewed));
        Assert.NotSame(failedTrace, TraceArray(renewed));
        // Late client access: what the client holds for the failed record is untouched by the next fill.
        Assert.Equal(failedId, failed[0].Value.ToArray());
        waiter.Settle(null, OutboxPublishResult.Published);
        Assert.Equal(OutboxPublishStatus.Published, (await waiter.WaitAsync(CancellationToken.None)).Status);

        waiter.Arm(topic, probe: false);
        var reused = Fill(ref waiter.Headers, Message());
        Assert.Same(renewed, reused);
        Assert.Same(TraceArray(renewed), TraceArray(reused));
    }

    /// <summary>
    /// A sender that stops waiting leaves the record and its headers with the client: nothing writes them until the client
    /// reports. A late delivered report keeps the arrays for the next record; a late failure renews them.
    /// </summary>
    [Fact]
    public async Task CanceledWait_LeavesTheHeadersToTheClient_UntilItsLateReport()
    {
        await using var owner = Owner();
        var topic = new KafkaDekafOutboxPublisher.Topic("t");
        var waiter = new KafkaDekafDeliveryWaiter(owner);

        async Task<DekafHeaders> CancelThenReportLateAsync(Exception? late)
        {
            waiter.Arm(topic, probe: false);
            var sent = Fill(ref waiter.Headers, Message());
            var id = sent[0].Value.ToArray();
            using var deadline = new CancellationTokenSource();
            var wait = waiter.WaitAsync(deadline.Token);
            await deadline.CancelAsync();
            var result = await wait;
            Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
            Assert.Contains("may still arrive", result.Error, StringComparison.Ordinal);
            Assert.Equal(id, sent[0].Value.ToArray());
            waiter.Settle(late, KafkaDekafOutboxPublisher.Classify(late, isolated: false));
            return sent;
        }

        var delivered = await CancelThenReportLateAsync(late: null);
        var afterDelivered = await CancelThenReportLateAsync(DeliveryTimedOut);
        Assert.Same(delivered, afterDelivered);

        waiter.Arm(topic, probe: false);
        Assert.NotSame(afterDelivered, Fill(ref waiter.Headers, Message()));
    }
}

/// <summary>The Dekaf publisher under the dispatcher, with rows in PostgreSQL.</summary>
[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaDekafDispatchTests(TestDbInDockerFixture fixture, KafkaPublisherFixture kafka) : TestDbTestBase(fixture)
{
    private static ProductAddedEvent Event(string name) =>
        new() { Id = 1, Name = name, CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() };

    private async Task WriteAsync(NpgsqlDataSource source, int count)
    {
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        await using var unit = await new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System,
            layout: TestLayout.Current, schema: TestSchema.Current).CreateUnitOfWorkAsync();
        for (var i = 0; i < count; i++) unit.AddOutboxMessage(Event($"kafka-dekaf-{i}"));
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
        await using var publisher = kafka.Publisher(topic);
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
            var (typeId, content) = rows[Guid.Parse(KafkaPublisherFixture.Header(message, KafkaDekafOutboxHeaders.MessageId)!)];
            Assert.Equal(content, message.Message.Value);
            Assert.Equal(typeId.ToString(System.Globalization.CultureInfo.InvariantCulture), KafkaPublisherFixture.Header(message, KafkaDekafOutboxHeaders.Type));
            Assert.Equal(OutboxContentTypes.Json, KafkaPublisherFixture.Header(message, KafkaDekafOutboxHeaders.ContentType));
        }
        Assert.Equal(rows.Keys.Order(), read.Select(message => Guid.Parse(KafkaPublisherFixture.Header(message, KafkaDekafOutboxHeaders.MessageId)!)).Order());
    }

    [Fact]
    public async Task StoppedBroker_DispatchIsAnOutage_AndSpendsNoRetries()
    {
        var broker = KafkaPublisherFixture.Broker();
        await broker.StartAsync();
        try
        {
            var topic = await KafkaPublisherFixture.CreateTopicAsync(broker.GetBootstrapAddress());
            // Short client timeouts turn the stopped broker into a delivery timeout quickly, well before the batch deadline.
            await using var publisher = new KafkaDekafOutboxPublisher(KafkaDekafTestSupport.Configure(broker.GetBootstrapAddress(), seconds: 3),
                new KafkaDekafOutboxPublisherOptions { Topic = topic });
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
