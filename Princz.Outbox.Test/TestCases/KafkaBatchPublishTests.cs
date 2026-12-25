using System.Text.Json;
using Confluent.Kafka;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Transport.Kafka;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The Kafka publisher's batch path, called directly: one result per message, whatever happens to the others.</summary>
[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaBatchPublishTests(KafkaPublisherFixture fixture)
{
    private static OutboxStoredMessage Message(byte[]? content = null) => KafkaPublisherFixture.Message(content);

    private (KafkaOutboxPublisher Publisher, ObservedProducer Producer) Observed(string topic)
    {
        ObservedProducer? observed = null;
        var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic },
            producer => observed = new ObservedProducer(producer));
        return (publisher, observed!);
    }

    [Fact]
    public async Task Batch_IsReportedPerMessage_AndArrivesInOrderWithItsBodies()
    {
        var topic = await fixture.CreateTopicAsync();
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic });
        var messages = Enumerable.Range(0, 100).Select(i => Message(BitConverter.GetBytes(i))).ToArray();
        var results = KafkaPublisherFixture.Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 16);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        // One partition, and the idempotent producer keeps the producing order.
        var read = fixture.Read(topic);
        Assert.Equal(messages.Select(message => message.Id.ToString("D")), read.Select(result => KafkaPublisherFixture.Header(result, KafkaOutboxHeaders.MessageId)));
        Assert.Equal(messages.Select(message => message.Content.ToArray()), read.Select(result => result.Message.Value));
    }

    [Fact]
    public async Task MixedFormatsInOneBatch_UseEachRowsStoredFormatEncodingBytesAndOptionalHeaders()
    {
        var topic = await fixture.CreateTopicAsync();
        var json = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var serializer = new MessagePackOutboxSerializer(useLz4: true, legacySerializer: json);
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new KafkaOutboxPublisherOptions { Topic = topic, Serializer = serializer });
        var payload = new MessagePackOutboxTests.Event { OutboxMessageId = OutboxMessageIds.New(), Text = "mixed" };
        var large = new MessagePackOutboxTests.Event { OutboxMessageId = OutboxMessageIds.New(), Text = new string('x', 8192) };
        var small = serializer.Serialize(payload);
        var compressed = serializer.Serialize(large);
        Assert.Equal(OutboxContentEncoding.MessagePackLz4BlockArray, compressed.Encoding);
        var traceParent = $"00-{System.Diagnostics.ActivityTraceId.CreateRandom()}-{System.Diagnostics.ActivitySpanId.CreateRandom()}-01";
        var correlation = Guid.NewGuid();
        // Optional headers alternate, so a message after one that had them shows whether anything leaked into the reused message.
        var rows = new (OutboxStoredMessage Row, string ContentType, string? Encoding)[]
        {
            (new(OutboxMessageIds.New(), 1, compressed.Content, 0, OutboxContentFormat.MessagePack, compressed.Encoding, System.Text.Encoding.ASCII.GetBytes(traceParent), correlation),
                OutboxContentTypes.MessagePack, OutboxContentTypes.MessagePackLz4BlockArrayEncoding),
            (new(OutboxMessageIds.New(), 2, small.Content, 0, OutboxContentFormat.MessagePack, small.Encoding), OutboxContentTypes.MessagePack, null),
            (new(OutboxMessageIds.New(), 3, json.Serialize(payload).Content, 0, OutboxContentFormat.Json, OutboxContentEncoding.None, System.Text.Encoding.ASCII.GetBytes(traceParent)),
                OutboxContentTypes.Json, null),
            (new(OutboxMessageIds.New(), 4, "{\"a\":1}"u8.ToArray(), 0, OutboxContentFormat.Raw, OutboxContentEncoding.None, null, correlation),
                OutboxContentTypes.OctetStream, null),
            // A custom format that no serializer maps.
            (new(OutboxMessageIds.New(), 5, new byte[] { 1, 2, 3 }, 0, (OutboxContentFormat)1000, OutboxContentEncoding.None), OutboxContentTypes.OctetStream, null),
        };
        using var batch = OutboxMessageBatch.CopyFrom(rows.Select(row => row.Row).ToArray());
        var results = KafkaPublisherFixture.Unset(rows.Length);

        await publisher.PublishBatchAsync(batch, results, maxInFlight: 2);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var read = fixture.Read(topic);
        Assert.Equal(rows.Length, read.Count);
        for (var i = 0; i < rows.Length; i++)
        {
            var (row, contentType, encoding) = rows[i];
            var message = read[i];
            Assert.Equal(row.Id.ToString("D"), KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.MessageId));
            Assert.Equal(row.TypeId.ToString(System.Globalization.CultureInfo.InvariantCulture), KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.Type));
            Assert.Equal(contentType, KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.ContentType));
            Assert.Equal(encoding, KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.ContentEncoding));
            Assert.Equal(row.TraceParent.IsEmpty ? null : System.Text.Encoding.ASCII.GetString(row.TraceParent.Span), KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.TraceParent));
            Assert.Equal(row.CorrelationId?.ToString("D"), KafkaPublisherFixture.Header(message, KafkaOutboxHeaders.CorrelationId));
            Assert.Equal(row.Content.ToArray(), message.Message.Value);
        }
        var decoded = Assert.IsType<MessagePackOutboxTests.Event>(
            serializer.DeserializeMemory(read[0].Message.Value, typeof(MessagePackOutboxTests.Event), rows[0].Row.Format, rows[0].Row.Encoding));
        Assert.Equal(large.Text, decoded.Text);
    }

    [Fact]
    public async Task Batch_NeverHasMoreThanTheLimitProducedAndUnreported()
    {
        var topic = await fixture.CreateTopicAsync();
        var (publisher, producer) = Observed(topic);
        await using (publisher)
        {
            // No report is handled until the window is full, so the batch must fill it, and can only go on by reading a report.
            producer.Reports.Reset();
            producer.AfterProduce = produced => { if (produced == 4) producer.Reports.Set(); };
            var messages = Enumerable.Range(0, 40).Select(_ => Message()).ToArray();
            var results = KafkaPublisherFixture.Unset(messages.Length);

            await publisher.PublishBatchAsync(messages, results, maxInFlight: 4);

            Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
            Assert.Equal(4, producer.MostUnreported);
            Assert.Equal(40, producer.Produced);
        }
    }

    [Fact]
    public async Task OversizedMessage_IsRejectedAlone_WhileTheRestOfTheBatchIsPublished()
    {
        var topic = await fixture.CreateTopicAsync();
        var config = fixture.Producer();
        // The producer refuses a larger message inside Produce, before anything is sent.
        config.MessageMaxBytes = 10_000;
        await using var publisher = new KafkaOutboxPublisher(config, new KafkaOutboxPublisherOptions { Topic = topic });
        var messages = new[] { Message([0]), Message([1]), Message(new byte[20_000]), Message([3]), Message([4]) };
        var results = KafkaPublisherFixture.Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: 2);

        Assert.Equal(OutboxPublishStatus.Rejected, results[2].Status);
        Assert.Contains(nameof(ErrorCode.MsgSizeTooLarge), results[2].Error);
        Assert.All(results.Where((_, i) => i != 2), result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal([0, 1, 3, 4], fixture.Read(topic).Select(result => (int)result.Message.Value[0]));
    }

    [Fact]
    public async Task SmallMessagesSharingABrokerBatchOverTheTopicLimit_PublishAfterIsolatedRetries()
    {
        var topic = await fixture.CreateTopicAsync(new Dictionary<string, string> { ["max.message.bytes"] = "2048" });
        var config = fixture.Producer();
        // A long linger puts every message of the batch into one record batch, which the broker measures as a whole.
        config.LingerMs = 200;
        await using var publisher = new KafkaOutboxPublisher(config, new KafkaOutboxPublisherOptions { Topic = topic });
        var messages = Enumerable.Range(0, 20).Select(i => Message(Enumerable.Repeat((byte)i, 200).ToArray())).ToArray();
        var results = KafkaPublisherFixture.Unset(messages.Length);

        await publisher.PublishBatchAsync(messages, results, maxInFlight: messages.Length);

        // Each message fits the limit alone. The dispatcher can retry it without charging the failed batch.
        Assert.All(results, result =>
        {
            Assert.Equal(OutboxPublishStatus.Interrupted, result.Status);
            Assert.Contains(nameof(ErrorCode.MsgSizeTooLarge), result.Error);
        });
        var isolated = await Task.WhenAll(messages.Select(message => publisher.PublishAloneAsync(message).AsTask()));
        Assert.All(isolated, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(20, fixture.Read(topic).Count);
    }

    [Fact]
    public async Task UnknownTopic_IsUnavailableForTheWholeBatch_SoNothingIsCharged()
    {
        var config = fixture.Producer();
        config.AllowAutoCreateTopics = false;
        config.TopicMetadataPropagationMaxMs = 1000;
        await using var publisher = new KafkaOutboxPublisher(config, new KafkaOutboxPublisherOptions { Topic = $"outbox-missing-{Guid.NewGuid():N}" });
        var results = KafkaPublisherFixture.Unset(3);

        await publisher.PublishBatchAsync([Message(), Message(), Message()], results, maxInFlight: 3);

        // Whether librdkafka fails the rest from their reports or refuses them once the topic is known missing. With nothing
        // published, the dispatcher counts the batch as an outage.
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Unavailable, result.Status));
    }

    [Fact]
    public async Task OneMissingTopicOfSeveral_IsUnavailableForItsMessages_AndTheOthersArePublished()
    {
        var topic = await fixture.CreateTopicAsync();
        var missing = $"outbox-missing-{Guid.NewGuid():N}";
        var config = fixture.Producer();
        config.AllowAutoCreateTopics = false;
        config.TopicMetadataPropagationMaxMs = 1000;
        await using var publisher = new KafkaOutboxPublisher(config,
            new KafkaOutboxPublisherOptions { Topic = topic, TopicForType = type => type == 2 ? missing : null });
        var results = KafkaPublisherFixture.Unset(4);

        await publisher.PublishBatchAsync(
            [
                KafkaPublisherFixture.Message([1]), KafkaPublisherFixture.Message([2], typeId: 2),
                KafkaPublisherFixture.Message([3]), KafkaPublisherFixture.Message([4], typeId: 2),
            ], results, maxInFlight: 4);

        // The missing topic does not stop the batch, so the dispatcher charges its messages and the others complete.
        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Unavailable, OutboxPublishStatus.Published, OutboxPublishStatus.Unavailable],
            results.Select(result => result.Status));
        // Another topic took messages, so the missing one is these messages' own missing destination.
        Assert.Equal([false, true, false, true], results.Select(result => result.DestinationMissing));
        Assert.Equal([1, 3], fixture.Read(topic).Select(result => (int)result.Message.Value[0]));
    }

    [Fact]
    public async Task FullProducerQueue_IsWaitedOut_AndAtTheDeadlineTheRestIsNotSent()
    {
        var topic = await fixture.CreateTopicAsync();
        var (publisher, producer) = Observed(topic);
        await using (publisher)
        {
            producer.RefuseAsFull = 3;
            var results = KafkaPublisherFixture.Unset(3);
            await publisher.PublishBatchAsync([Message([1]), Message([2]), Message([3])], results, maxInFlight: 3);
            Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));

            using var deadline = new CancellationTokenSource();
            producer.RefuseAsFull = int.MaxValue;
            producer.OnQueueFull = refused => { if (refused == 6) deadline.Cancel(); };
            var held = KafkaPublisherFixture.Unset(2);
            await publisher.PublishBatchAsync([Message([4]), Message([5])], held, maxInFlight: 2, deadline.Token);

            Assert.All(held, result => Assert.Equal(OutboxPublishStatus.NotSent, result.Status));
            Assert.Equal(3, producer.Produced);
            Assert.Equal([1, 2, 3], fixture.Read(topic).Select(result => (int)result.Message.Value[0]));
        }
    }

    [Fact]
    public async Task FullProducerQueueWithMessagesInFlight_WaitsForTheOldestReport_AndKeepsTheOrder()
    {
        var topic = await fixture.CreateTopicAsync();
        var (publisher, producer) = Observed(topic);
        await using (publisher)
        {
            // The third Produce is refused while two are produced and unread, so the batch must read the oldest before retrying.
            producer.AfterProduce = produced => { if (produced == 2) producer.RefuseAsFull = 1; };
            var refused = 0;
            producer.OnQueueFull = count => refused = count;
            var results = KafkaPublisherFixture.Unset(5);

            await publisher.PublishBatchAsync([Message([1]), Message([2]), Message([3]), Message([4]), Message([5])], results, maxInFlight: 5);

            Assert.Equal(1, refused);
            Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
            Assert.Equal(5, producer.Produced);
            Assert.Equal([1, 2, 3, 4, 5], fixture.Read(topic).Select(result => (int)result.Message.Value[0]));
        }
    }

    [Fact]
    public async Task DeadlineWhileWaiting_ProducedAreUnavailable_TheRestNotSent_AndLateReportsWriteNothing()
    {
        var topic = await fixture.CreateTopicAsync();
        var (publisher, producer) = Observed(topic);
        await using (publisher)
        {
            using var deadline = new CancellationTokenSource();
            producer.Reports.Reset();
            producer.AfterProduce = produced => { if (produced == 2) deadline.Cancel(); };
            var results = KafkaPublisherFixture.Unset(4);

            await publisher.PublishBatchAsync([Message([1]), Message([2]), Message([3]), Message([4])], results, maxInFlight: 2, deadline.Token);
            var returned = results.ToArray();
            producer.AfterProduce = null;
            producer.Reports.Set();
            var next = KafkaPublisherFixture.Unset(2);
            await publisher.PublishBatchAsync([Message([5]), Message([6])], next, maxInFlight: 2);

            Assert.Equal([OutboxPublishStatus.Unavailable, OutboxPublishStatus.Unavailable, OutboxPublishStatus.NotSent, OutboxPublishStatus.NotSent],
                returned.Select(result => result.Status));
            // The late reports of the first two settled only their own waiters: the caller's results stay as returned.
            Assert.Equal(returned, results);
            Assert.All(next, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
            // Both produced messages still arrive (the duplicates that at-least-once allows); the unsent ones never do.
            Assert.Equal([1, 2, 5, 6], fixture.Read(topic).Select(result => (int)result.Message.Value[0]));
        }
    }
}
