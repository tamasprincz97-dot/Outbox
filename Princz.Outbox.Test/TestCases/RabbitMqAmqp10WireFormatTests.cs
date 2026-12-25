using System.Text;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record AmqpEnvelopeOrder(int Number);
public sealed record AmqpNativeOrder(int Number);
public sealed record AmqpPlainOrder(int Number);

public sealed class RabbitMqAmqp10WireFormatTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    private const int EnvelopeType = 9761, NativeType = 9762, PlainType = 9763, UnknownType = 9769;
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(2);

    static RabbitMqAmqp10WireFormatTests()
    {
        MessageTypeHelper.Add(EnvelopeType, typeof(AmqpEnvelopeOrder));
        MessageTypeHelper.Add(NativeType, typeof(AmqpNativeOrder));
        MessageTypeHelper.Add(PlainType, typeof(AmqpPlainOrder));
    }

    private static OutboxStoredMessage Message(int type, OutboxContentFormat format = OutboxContentFormat.Json, int number = 1) =>
        new(OutboxMessageIds.New(), type, Encoding.UTF8.GetBytes($$"""{"Number":{{number}}}"""), 0, format,
            OutboxContentEncoding.None, Encoding.ASCII.GetBytes(Trace), Guid.NewGuid());

    private Task<Amqp10TestBroker> OpenAsync() => Amqp10TestBroker.OpenAsync(fixture.ConnectionString);

    [Fact]
    public async Task EnvelopeAndNativeRows_ReachTheirOwnQueues_WithTextIdsAndFrameworkHeaders()
    {
        await using var broker = await OpenAsync();
        var own = await broker.DeclareQueueAsync();
        var envelopeQueue = await broker.DeclareQueueAsync();
        var nativeQueue = await broker.DeclareQueueAsync();
        var formats = new OutboxWireFormats().MassTransit<AmqpEnvelopeOrder>(m => m.SendToQueue(envelopeQueue))
            .Wolverine<AmqpNativeOrder>(w => w.SendToQueue(nativeQueue));
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new()
        {
            RoutingKey = own, RoutingKeyForType = _ => own, IdFormat = RabbitMqAmqp10IdFormat.Uuid, WireFormats = formats,
        });
        var envelopeRow = Message(EnvelopeType);
        var nativeRow = Message(NativeType);

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(envelopeRow)).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(nativeRow)).Status);
        Assert.Equal(0u, await broker.Channel.MessageCountAsync(own));
        Assert.Equal(3, publisher.LinkCount);
        var envelope = await broker.GetAsync(envelopeQueue);
        var native = await broker.GetAsync(nativeQueue);

        formats.ResolveAmqp(EnvelopeType, out var format);
        var writer = Assert.IsType<MassTransitEnvelope>(format?.Envelope);
        var expected = new byte[writer.GetLength(envelopeRow)];
        writer.Write(envelopeRow, expected);
        Assert.Equal(expected, envelope.Body.ToArray());
        Assert.Equal(envelopeRow.Id.ToString("D"), envelope.BasicProperties.MessageId);
        Assert.Equal(envelopeRow.CorrelationId?.ToString("D"), envelope.BasicProperties.CorrelationId);
        Assert.Equal(OutboxWireFormats.MassTransitContentType, envelope.BasicProperties.ContentType);
        Assert.Equal(Trace, Encoding.UTF8.GetString(Assert.IsType<byte[]>(envelope.BasicProperties.Headers!["MT-Activity-Id"])));
        Assert.Equal(nativeRow.Content.ToArray(), native.Body.ToArray());
        Assert.Equal(typeof(AmqpNativeOrder).FullName, native.BasicProperties.Type);
        Assert.Equal(Trace, Encoding.UTF8.GetString(Assert.IsType<byte[]>(native.BasicProperties.Headers!["parent-id"])));
    }

    [Fact]
    public async Task FormatDestination_AtThePublishersOwnAddress_HasASeparateLink()
    {
        await using var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync();
        var formats = new OutboxWireFormats().MassTransit<AmqpEnvelopeOrder>(m => m.SendToQueue(queue))
            .Wolverine<AmqpNativeOrder>(w => w.SendToQueue(queue));
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new()
        {
            RoutingKey = queue, WireFormats = formats,
        });
        Assert.Equal(1, publisher.LinkCount);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message(EnvelopeType))).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message(NativeType))).Status);
        Assert.Equal(2, publisher.LinkCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingFormatDestination_IsFailed_AndPlainMessagesStillPublish(bool exchange)
    {
        await using var broker = await OpenAsync();
        var own = await broker.DeclareQueueAsync();
        var missing = Amqp10TestBroker.NewName();
        var formats = new OutboxWireFormats().Wolverine<AmqpNativeOrder>(w =>
        {
            if (exchange) w.ToExchange(missing);
            else w.SendToQueue(missing);
            w.RetryMissingDestinationAfter(Retry);
        });
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new()
        {
            RoutingKey = own, WireFormats = formats,
        });

        var results = await Task.WhenAll(publisher.PublishAsync(Message(PlainType)).AsTask(),
            publisher.PublishAsync(Message(NativeType)).AsTask(), publisher.PublishAsync(Message(PlainType)).AsTask(),
            publisher.PublishAsync(Message(NativeType)).AsTask());

        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Failed, OutboxPublishStatus.Published, OutboxPublishStatus.Failed],
            results.Select(r => r.Status));
        Assert.Equal(Retry, results[1].RetryAfter);
        Assert.Equal(Retry, results[3].RetryAfter);
    }

    /// <summary>
    /// With wire formats the publisher's own queue is not its only target: while that queue is missing, formatted messages
    /// still go to theirs, so a plain message finds its destination missing instead of reporting an outage.
    /// </summary>
    [Fact]
    public async Task MissingOwnQueue_WithWireFormats_IsAMissingDestination_AndFormattedMessagesStillPublish()
    {
        await using var broker = await OpenAsync();
        var own = await broker.DeclareQueueAsync();
        var formatQueue = await broker.DeclareQueueAsync();
        var formats = new OutboxWireFormats().Wolverine<AmqpNativeOrder>(w => w.SendToQueue(formatQueue));
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new()
        {
            RoutingKey = own, WireFormats = formats,
        });
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message(PlainType))).Status);

        await broker.Channel.QueueDeleteAsync(own);
        // The first sends after the delete may meet the old link, which the client refuses; the link is then opened again.
        var plain = await publisher.PublishAsync(Message(PlainType));
        for (var i = 0; i < 10 && !plain.DestinationMissing; i++)
        {
            await Task.Delay(50);
            plain = await publisher.PublishAsync(Message(PlainType));
        }

        Assert.Equal(OutboxPublishStatus.Unavailable, plain.Status);
        Assert.True(plain.DestinationMissing, plain.Status + ": " + plain.Error);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message(NativeType))).Status);
    }

    [Fact]
    public async Task UnboundFormatExchange_IsFailed_WhileTheConnectionIsOpen()
    {
        await using var broker = await OpenAsync();
        var own = await broker.DeclareQueueAsync();
        var exchange = await broker.DeclareExchangeAsync();
        var formats = new OutboxWireFormats().MassTransit<AmqpEnvelopeOrder>(m => m.Publish().EntityName(exchange));
        // Only the first connect reaches the broker, so a closed connection cannot be replaced.
        var connects = 0;
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(ct => Interlocked.Increment(ref connects) == 1
            ? broker.ConnectAsync(ct)
            : Task.FromException<RabbitMQ.AMQP.Client.IConnection>(new TimeoutException("No broker.")), new()
        {
            RoutingKey = own, WireFormats = formats,
        });
        Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAsync(Message(EnvelopeType))).Status);
        await publisher.Connection.CloseAsync();
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(Message(EnvelopeType))).Status);
    }

    [Fact]
    public async Task WithWireFormats_UnknownTypesAndNonJsonRowsAreNotSent()
    {
        await using var broker = await OpenAsync();
        var own = await broker.DeclareQueueAsync();
        var formats = new OutboxWireFormats().Wolverine<AmqpNativeOrder>(w => w.SendToQueue(own));
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new()
        {
            RoutingKey = own, WireFormats = formats,
        });
        Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(Message(UnknownType))).Status);
        Assert.Equal(OutboxPublishStatus.Rejected, (await publisher.PublishAsync(Message(NativeType, OutboxContentFormat.Raw))).Status);
        Assert.Equal(0u, await broker.Channel.MessageCountAsync(own));
    }

    [Fact]
    public async Task ConcurrentEnvelopes_ArriveWithTheirOwnBytes()
    {
        await using var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync();
        var formats = new OutboxWireFormats().MassTransit<AmqpEnvelopeOrder>(m => m.SendToQueue(queue));
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new()
        {
            RoutingKey = queue, WireFormats = formats,
        });
        var rows = Enumerable.Range(0, 32).Select(number => Message(EnvelopeType, number: number))
            .ToDictionary(row => row.Id.ToString("D"));
        var results = await Task.WhenAll(rows.Values.Select(row => publisher.PublishAsync(row).AsTask()));
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));

        formats.ResolveAmqp(EnvelopeType, out var format);
        var writer = Assert.IsType<MassTransitEnvelope>(format?.Envelope);
        for (var i = 0; i < results.Length; i++)
        {
            var received = await broker.GetAsync(queue);
            Assert.True(rows.Remove(received.BasicProperties.MessageId!, out var row));
            var expected = new byte[writer.GetLength(row)];
            writer.Write(row, expected);
            Assert.Equal(expected, received.Body.ToArray());
        }
    }

    [Fact]
    public async Task Create_RejectsARegistryWithNoRabbitMqDestination()
    {
        await using var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync();
        var formats = new OutboxWireFormats().MassTransit<AmqpEnvelopeOrder>(m => m.ToTopic("kafka-only"));
        // Checked before anything connects: a connect would fail with another exception.
        await Assert.ThrowsAsync<InvalidOperationException>(() => RabbitMqAmqp10OutboxPublisher.CreateAsync(
            _ => Task.FromException<RabbitMQ.AMQP.Client.IConnection>(new TimeoutException()),
            new RabbitMqAmqp10OutboxPublisherOptions { RoutingKey = queue, WireFormats = formats }).AsTask());
    }

    [Fact]
    public async Task EnvelopeSizeLimit_IncludesTheWrapper()
    {
        await using var broker = await OpenAsync();
        var queue = await broker.DeclareQueueAsync();
        var row = Message(EnvelopeType);
        var formats = new OutboxWireFormats().MassTransit<AmqpEnvelopeOrder>(m => m.SendToQueue(queue));
        await using var publisher = await RabbitMqAmqp10OutboxPublisher.CreateAsync(broker.Settings, new()
        {
            RoutingKey = queue, WireFormats = formats, MaxMessageBytes = row.Content.Length,
        });
        Assert.Equal(OutboxPublishStatus.Rejected, (await publisher.PublishAsync(row)).Status);
        Assert.Equal(0u, await broker.Channel.MessageCountAsync(queue));
    }
}
