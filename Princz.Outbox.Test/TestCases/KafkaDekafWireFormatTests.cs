using System.Text;
using Dekaf.Errors;
using Dekaf.Producer;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record DekafTransitOrder(int Number);
public sealed record DekafWolverineOrder(int Number);
public sealed record DekafPlainOrder(int Number);

[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaDekafWireFormatTests(KafkaPublisherFixture fixture)
{
    private const int TransitType = 9781, WolverineType = 9782, PlainType = 9783, UnknownType = 9789;
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    static KafkaDekafWireFormatTests()
    {
        MessageTypeHelper.Add(TransitType, typeof(DekafTransitOrder));
        MessageTypeHelper.Add(WolverineType, typeof(DekafWolverineOrder));
        MessageTypeHelper.Add(PlainType, typeof(DekafPlainOrder));
    }

    private static OutboxStoredMessage Row(int type, bool correlated = true) =>
        new(OutboxMessageIds.New(), type, "{}"u8.ToArray(), 0, OutboxContentFormat.Json, OutboxContentEncoding.None,
            Encoding.ASCII.GetBytes(Trace), correlated ? Guid.NewGuid() : null);

    [Fact]
    public async Task BothWireFormats_UseTheConfiguredTopicAndHeaders_OnSingleBatchAndAlone()
    {
        var own = await fixture.CreateTopicAsync();
        var target = await fixture.CreateTopicAsync();
        var formats = new OutboxWireFormats().MassTransit<DekafTransitOrder>(m => m.ToTopic(target))
            .Wolverine<DekafWolverineOrder>(w => w.ToTopic(target));
        await using var publisher = fixture.Publisher(own, options =>
        {
            options.TopicForType = _ => own;
            options.WireFormats = formats;
        });
        var transit = Row(TransitType);
        var noCorrelation = Row(TransitType, correlated: false);
        var wolverine = Row(WolverineType);
        var isolated = Row(WolverineType);
        var results = KafkaPublisherFixture.Unset(2);
        await publisher.PublishBatchAsync([transit, wolverine], results, maxInFlight: 2);
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(noCorrelation)).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(isolated)).Status);
        Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(Row(UnknownType))).Status);
        Assert.Equal(OutboxPublishStatus.Rejected,
            (await publisher.PublishAsync(Row(TransitType) with { Format = OutboxContentFormat.Raw })).Status);

        var received = fixture.Read(target).ToDictionary(record => Guid.Parse(KafkaPublisherFixture.Header(record, "message-id")!));
        Assert.Equal(4, received.Count);
        Assert.Empty(fixture.Read(own));
        foreach (var row in new[] { transit, noCorrelation })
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
            Assert.Equal(typeof(DekafWolverineOrder).FullName, KafkaPublisherFixture.Header(record, "message-type"));
            Assert.Equal(Trace, KafkaPublisherFixture.Header(record, "parent-id"));
        }
    }

    [Fact]
    public async Task CachedMissingTopic_PreservesEachRowsOwnFailureClassification()
    {
        var own = await fixture.CreateTopicAsync();
        var missing = $"outbox-missing-{Guid.NewGuid():N}";
        var transitRetry = TimeSpan.FromMinutes(2);
        var wolverineRetry = TimeSpan.FromMinutes(3);
        var formats = new OutboxWireFormats()
            .MassTransit<DekafTransitOrder>(m => m.ToTopic(missing).RetryMissingDestinationAfter(transitRetry))
            .Wolverine<DekafWolverineOrder>(w => w.ToTopic(missing).RetryMissingDestinationAfter(wolverineRetry));
        var attempted = 0;
        var error = new KafkaTimeoutException(TimeoutKind.Metadata, TimeSpan.Zero, TimeSpan.Zero, "no metadata");
        await using var publisher = fixture.Publisher(own, options =>
        {
            options.TopicForType = _ => missing;
            options.WireFormats = formats;
        }, produce: (_, _, _, _, _, _) =>
        {
            attempted++;
            return ValueTask.FromException<RecordMetadata>(error);
        });

        var first = await publisher.PublishAsync(Row(TransitType));
        var second = await publisher.PublishAsync(Row(WolverineType));
        var unformatted = await publisher.PublishAsync(Row(PlainType));

        Assert.Equal(OutboxPublishStatus.Failed, first.Status);
        Assert.Equal(OutboxPublishStatus.Failed, second.Status);
        Assert.Equal(transitRetry, first.RetryAfter);
        Assert.Equal(wolverineRetry, second.RetryAfter);
        Assert.Equal(OutboxPublishStatus.Unavailable, unformatted.Status);
        Assert.Equal(1, attempted);
    }

    [Fact]
    public async Task MissingFormatTopic_FailsOnlyItsRowsInAMixedBatch()
    {
        var own = await fixture.CreateTopicAsync();
        var missing = $"outbox-missing-{Guid.NewGuid():N}";
        var formats = new OutboxWireFormats().Wolverine<DekafWolverineOrder>(w => w.ToTopic(missing));
        await using var publisher = fixture.Publisher(own, options => options.WireFormats = formats);
        var results = KafkaPublisherFixture.Unset(4);
        await publisher.PublishBatchAsync([Row(PlainType), Row(WolverineType), Row(PlainType), Row(WolverineType)], results, maxInFlight: 4);
        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Failed, OutboxPublishStatus.Published, OutboxPublishStatus.Failed],
            results.Select(result => result.Status));
        Assert.Equal(2, fixture.Read(own).Count);
        Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAloneAsync(Row(WolverineType))).Status);
    }

    /// <summary>An outside id takes the place of the row id in the header of the library and of both formats.</summary>
    [Fact]
    public async Task AnOutsideId_IsTheMessageIdInEveryHeader()
    {
        var topic = await fixture.CreateTopicAsync();
        var formats = new OutboxWireFormats().MassTransit<DekafTransitOrder>(m => m.ToTopic(topic)).Wolverine<DekafWolverineOrder>(w => w.ToTopic(topic));
        await using var publisher = fixture.Publisher(topic, options => options.WireFormats = formats);
        int[] types = [TransitType, WolverineType, PlainType];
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
        var formats = new OutboxWireFormats().MassTransit<DekafTransitOrder>(m => m.ToTopic(topic)).Wolverine<DekafWolverineOrder>(w => w.ToTopic(topic));
        await using var publisher = fixture.Publisher(topic, options => options.WireFormats = formats);
        foreach (var type in new[] { PlainType, TransitType, WolverineType })
        {
            var row = Row(type).WithMetadata("""{"v":2,"conversationId":"aaaaaaaa-0000-4000-8000-000000000001","headers":{"flag":true,"message-id":"forged","ratio":2.0,"size":7,"tenant":"\u00e9szak"}}""");
            var next = Row(type);
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(next)).Status);
            var received = fixture.Read(topic).ToDictionary(record => KafkaPublisherFixture.Header(record, "message-id")!);
            string?[] Sent(OutboxStoredMessage m) => [.. new[] { "flag", "ratio", "size", "tenant" }.Select(name => KafkaPublisherFixture.Header(received[m.Id.ToString("D")], name))];
            Assert.Equal(["True", "2", "7", "\u00e9szak"], Sent(row));
            Assert.Equal([null, null, null, null], Sent(next));
            Assert.Equal(type == TransitType ? "aaaaaaaa-0000-4000-8000-000000000001" : null, KafkaPublisherFixture.Header(received[row.Id.ToString("D")], "ConversationId"));
            Assert.Null(KafkaPublisherFixture.Header(received[next.Id.ToString("D")], "ConversationId"));
        }
    }
}
