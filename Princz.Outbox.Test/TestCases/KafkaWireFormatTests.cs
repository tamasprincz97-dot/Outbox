using System.Text;
using Confluent.Kafka;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record KafkaMassTransitOrder(int Number);
public sealed record KafkaWolverineOrder(int Number);
public sealed record KafkaPlainOrder(int Number);
public sealed record KafkaLateRegisteredOrder(int Number);

[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaWireFormatTests(KafkaPublisherFixture fixture)
{
    private const int MassTransitType = 9771, WolverineType = 9772, PlainType = 9773, LateType = 9779;
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(2);

    static KafkaWireFormatTests()
    {
        MessageTypeHelper.Add(MassTransitType, typeof(KafkaMassTransitOrder));
        MessageTypeHelper.Add(WolverineType, typeof(KafkaWolverineOrder));
        MessageTypeHelper.Add(PlainType, typeof(KafkaPlainOrder));
    }

    private static OutboxStoredMessage Row(int type, bool correlated = true, OutboxContentFormat format = OutboxContentFormat.Json) =>
        new(OutboxMessageIds.New(), type, "{}"u8.ToArray(), 0, format, OutboxContentEncoding.None,
            Encoding.ASCII.GetBytes(Trace), correlated ? Guid.NewGuid() : null);

    [Fact]
    public async Task MassTransitAndWolverineFormats_CarryTheSameHeadersAndTopic_OnBatchAndIsolatedPaths()
    {
        var own = await fixture.CreateTopicAsync();
        var target = await fixture.CreateTopicAsync();
        var formats = new OutboxWireFormats().MassTransit<KafkaMassTransitOrder>(m => m.ToTopic(target))
            .Wolverine<KafkaWolverineOrder>(w => w.ToTopic(target));
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new()
        {
            Topic = own, TopicForType = _ => own, WireFormats = formats,
        });

        var transit = Row(MassTransitType);
        var noCorrelation = Row(MassTransitType, correlated: false);
        var wolverine = Row(WolverineType);
        var isolated = Row(WolverineType);
        var isolatedTransit = Row(MassTransitType);
        var results = KafkaPublisherFixture.Unset(3);
        await publisher.PublishBatchAsync([transit, noCorrelation, wolverine], results, maxInFlight: 3);
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(isolated)).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(isolatedTransit)).Status);

        var received = fixture.Read(target).ToDictionary(record => Guid.Parse(KafkaPublisherFixture.Header(record, "message-id")!));
        Assert.Equal(5, received.Count);
        Assert.Empty(fixture.Read(own));
        foreach (var row in new[] { transit, noCorrelation, isolatedTransit })
        {
            var record = received[row.Id];
            Assert.Equal(row.Id.ToString("D"), KafkaPublisherFixture.Header(record, "MessageId"));
            Assert.Equal(row.CorrelationId?.ToString("D"), KafkaPublisherFixture.Header(record, "CorrelationId"));
            Assert.Equal(Trace, KafkaPublisherFixture.Header(record, "MT-Activity-Id"));
        }
        foreach (var row in new[] { wolverine, isolated })
        {
            var record = received[row.Id];
            Assert.Equal(row.Id.ToString("D"), KafkaPublisherFixture.Header(record, "id"));
            Assert.Equal(typeof(KafkaWolverineOrder).FullName, KafkaPublisherFixture.Header(record, "message-type"));
            Assert.Equal(Trace, KafkaPublisherFixture.Header(record, "parent-id"));
        }
    }

    [Fact]
    public async Task MissingFormatTopic_IsFailedForItsRows_AndDoesNotBlockPlainRows()
    {
        var topic = await fixture.CreateTopicAsync();
        var missing = $"outbox-missing-{Guid.NewGuid():N}";
        var config = fixture.Producer();
        config.TopicMetadataPropagationMaxMs = 1000;
        var formats = new OutboxWireFormats().MassTransit<KafkaMassTransitOrder>(m => m.ToTopic(missing).RetryMissingDestinationAfter(Retry));
        await using var publisher = new KafkaOutboxPublisher(config, new() { Topic = topic, WireFormats = formats });
        var results = KafkaPublisherFixture.Unset(4);

        await publisher.PublishBatchAsync([Row(PlainType), Row(MassTransitType), Row(PlainType), Row(MassTransitType)],
            results, maxInFlight: 4);

        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Failed, OutboxPublishStatus.Published, OutboxPublishStatus.Failed],
            results.Select(result => result.Status));
        Assert.Equal(Retry, results[1].RetryAfter);
        Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAloneAsync(Row(MassTransitType))).Status);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = fixture.BootstrapServers }).Build();
        Assert.DoesNotContain(admin.GetMetadata(TimeSpan.FromSeconds(5)).Topics, t => t.Topic == missing);
    }

    [Theory]
    [InlineData(null, "false")]
    [InlineData(false, "false")]
    [InlineData(true, "true")]
    public async Task WireFormats_DisableAutomaticTopicCreation_UnlessExplicitlySet(bool? configured, string expected)
    {
        var config = fixture.Producer();
        config.AllowAutoCreateTopics = configured;
        await using var publisher = new KafkaOutboxPublisher(config, new()
        {
            Topic = "outbox-wire", WireFormats = new OutboxWireFormats(),
        });

        Assert.Equal(bool.Parse(expected), bool.Parse(publisher.Settings["allow.auto.create.topics"]));
        Assert.Equal(configured, config.AllowAutoCreateTopics);
    }

    [Fact]
    public async Task UnknownAndInvalidRows_AreRejectedBeforeSending_OnEveryPublishPath()
    {
        var topic = await fixture.CreateTopicAsync();
        var formats = new OutboxWireFormats().Wolverine<KafkaLateRegisteredOrder>(w => w.ToTopic(topic));
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new() { Topic = topic, WireFormats = formats });
        var row = Row(LateType);
        var invalid = Row(MassTransitType, format: OutboxContentFormat.Raw);

        Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(row)).Status);
        Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAloneAsync(row)).Status);
        var batch = KafkaPublisherFixture.Unset(1);
        await publisher.PublishBatchAsync([row], batch, maxInFlight: 1);
        Assert.Equal(OutboxPublishStatus.UnknownType, batch[0].Status);

        MessageTypeHelper.Add(LateType, typeof(KafkaLateRegisteredOrder));
        invalid = invalid with { TypeId = LateType };
        Assert.Equal(OutboxPublishStatus.Rejected, (await publisher.PublishAsync(invalid)).Status);
        Assert.Equal(OutboxPublishStatus.Rejected, (await publisher.PublishAloneAsync(invalid)).Status);
        await publisher.PublishBatchAsync([invalid], batch, maxInFlight: 1);
        Assert.Equal(OutboxPublishStatus.Rejected, batch[0].Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);
    }

    [Fact]
    public async Task ConcurrentPublishes_FromDifferentThreads_KeepTheirOwnRowIds()
    {
        var topic = await fixture.CreateTopicAsync();
        var formats = new OutboxWireFormats().Wolverine<KafkaWolverineOrder>(w => w.ToTopic(topic));
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new() { Topic = topic, WireFormats = formats });
        var rows = Enumerable.Range(0, 8).Select(_ => Row(WolverineType)).ToArray();
        var sends = rows.Select(row => Task.Factory.StartNew(() => publisher.PublishAsync(row).AsTask(),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToArray();

        Assert.All(await Task.WhenAll(sends), result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var received = fixture.Read(topic);
        Assert.Equal(rows.Select(row => row.Id.ToString("D")).Order(),
            received.Select(record => KafkaPublisherFixture.Header(record, "id")).Order());
        Assert.All(received, record => Assert.Equal(KafkaPublisherFixture.Header(record, "message-id"),
            KafkaPublisherFixture.Header(record, "id")));
    }

    [Fact]
    public async Task PublishersOnTheSameThread_KeepTheHeadersOfTheirOwnRegistries()
    {
        var topic = await fixture.CreateTopicAsync();
        var transit = new OutboxWireFormats().MassTransit<KafkaWolverineOrder>(m => m.ToTopic(topic));
        var wolverine = new OutboxWireFormats().Wolverine<KafkaWolverineOrder>(w => w.ToTopic(topic));
        await using var first = new KafkaOutboxPublisher(fixture.Producer(), new() { Topic = topic, WireFormats = transit });
        await using var second = new KafkaOutboxPublisher(fixture.Producer(), new() { Topic = topic, WireFormats = wolverine });
        var a = Row(WolverineType);
        var b = Row(WolverineType);
        var firstSend = first.PublishAsync(a);
        var secondSend = second.PublishAsync(b);

        Assert.Equal(OutboxPublishStatus.Published, (await firstSend).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await secondSend).Status);
        var received = fixture.Read(topic).ToDictionary(record => KafkaPublisherFixture.Header(record, "message-id")!);
        Assert.Equal(a.Id.ToString("D"), KafkaPublisherFixture.Header(received[a.Id.ToString("D")], "MessageId"));
        Assert.Null(KafkaPublisherFixture.Header(received[a.Id.ToString("D")], "id"));
        Assert.Equal(b.Id.ToString("D"), KafkaPublisherFixture.Header(received[b.Id.ToString("D")], "id"));
        Assert.Null(KafkaPublisherFixture.Header(received[b.Id.ToString("D")], "MessageId"));
    }

    [Fact]
    public void Create_RefusesFormatsForAnotherTransport()
    {
        Assert.Throws<InvalidOperationException>(() => new KafkaOutboxPublisher(fixture.Producer(), new()
        {
            Topic = "outbox-plain", WireFormats = new OutboxWireFormats().Wolverine<KafkaWolverineOrder>(w => w.MassTransitInterop()),
        }));
        Assert.Throws<InvalidOperationException>(() => new KafkaOutboxPublisher(fixture.Producer(), new()
        {
            Topic = "outbox-plain", WireFormats = new OutboxWireFormats().MassTransit<KafkaMassTransitOrder>(m => m.SendToQueue("rabbit-only")),
        }));
    }

    /// <summary>An outside id takes the place of the row id in the header of the library and of both formats.</summary>
    [Fact]
    public async Task AnOutsideId_IsTheMessageIdInEveryHeader()
    {
        var topic = await fixture.CreateTopicAsync();
        var formats = new OutboxWireFormats().MassTransit<KafkaMassTransitOrder>(m => m.ToTopic(topic)).Wolverine<KafkaWolverineOrder>(w => w.ToTopic(topic));
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new() { Topic = topic, WireFormats = formats });
        int[] types = [MassTransitType, WolverineType, PlainType];
        var outside = types.Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        for (var i = 0; i < types.Length; i++)
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row(types[i]).WithOutsideId(Guid.Parse(outside[i])))).Status);

        var received = fixture.Read(topic).ToDictionary(record => KafkaPublisherFixture.Header(record, "message-id")!);
        Assert.Equal(outside.Order(), received.Keys.Order());
        Assert.Equal(outside[0], KafkaPublisherFixture.Header(received[outside[0]], "MessageId"));
        Assert.Equal(outside[1], KafkaPublisherFixture.Header(received[outside[1]], "id"));
    }

    /// <summary>Headers of the row travel as text beside the library's own, which a client reads last and so win, and nothing
    /// stays for the next message.</summary>
    [Fact]
    public async Task HeadersOfTheRow_AreSent_AndDoNotReachTheNextMessage()
    {
        var topic = await fixture.CreateTopicAsync();
        var formats = new OutboxWireFormats().MassTransit<KafkaMassTransitOrder>(m => m.ToTopic(topic)).Wolverine<KafkaWolverineOrder>(w => w.ToTopic(topic));
        await using var publisher = new KafkaOutboxPublisher(fixture.Producer(), new() { Topic = topic, WireFormats = formats });
        foreach (var type in new[] { PlainType, MassTransitType, WolverineType })
        {
            var row = Row(type).WithMetadata("""{"v":2,"conversationId":"aaaaaaaa-0000-4000-8000-000000000001","headers":{"flag":true,"message-id":"forged","ratio":2.0,"size":7,"tenant":"\u00e9szak"}}""");
            var next = Row(type);
            Assert.Equal(OutboxPublishResult.Published, await publisher.PublishAsync(row));
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(next)).Status);
            var received = fixture.Read(topic).ToDictionary(record => KafkaPublisherFixture.Header(record, "message-id")!);
            string?[] Sent(OutboxStoredMessage m) => [.. new[] { "flag", "ratio", "size", "tenant" }.Select(name => KafkaPublisherFixture.Header(received[m.Id.ToString("D")], name))];
            Assert.Equal(["True", "2", "7", "\u00e9szak"], Sent(row));
            Assert.Equal([null, null, null, null], Sent(next));
            Assert.Equal(type == MassTransitType ? "aaaaaaaa-0000-4000-8000-000000000001" : null, KafkaPublisherFixture.Header(received[row.Id.ToString("D")], "ConversationId"));
            Assert.Null(KafkaPublisherFixture.Header(received[next.Id.ToString("D")], "ConversationId"));
        }
    }
}
