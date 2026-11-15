using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using RabbitMQ.Client;
using Xunit;
using Amqp10 = RabbitMQ.AMQP.Client;

namespace Princz.Outbox.Test.TestCases;

/// <summary>What a stored row looks like when it arrives: over AMQP 0.9.1 as from the direct publisher, and over AMQP 1.0.</summary>
public sealed class RabbitMqAmqp10MessageTests(RabbitMqAmqp10Fixture fixture) : IClassFixture<RabbitMqAmqp10Fixture>
{
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private const string Json = "{\"a\":1}";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static OutboxStoredMessage Stored(ReadOnlyMemory<byte> content, Guid? id = null, bool traced = false, Guid? correlation = null,
        OutboxContentEncoding encoding = OutboxContentEncoding.None) =>
        new(id ?? OutboxMessageIds.New(), 42, content, 0, OutboxContentFormat.Json, encoding,
            traced ? Encoding.ASCII.GetBytes(Trace) : default, correlation);

    private static Amqp10.IMessage Create(in OutboxStoredMessage stored, RabbitMqAmqp10IdFormat idFormat = RabbitMqAmqp10IdFormat.Text) =>
        Amqp10Messages.Create(stored, OutboxContentTypes.Json, OutboxContentTypes.ContentEncoding(stored.Encoding), "42", idFormat,
            deliverAtUnixMilliseconds: null);

    /// <summary>Declares a durable queue, publishes <paramref name="stored"/> to it over AMQP 1.0 and reads it back over AMQP 0.9.1.</summary>
    private async Task<BasicGetResult> RoundTripAsync(OutboxStoredMessage stored, RabbitMqAmqp10IdFormat idFormat = RabbitMqAmqp10IdFormat.Text)
    {
        await using var amqp091 = await fixture.ConnectAmqp091Async();
        await using var channel = await amqp091.CreateChannelAsync();
        var queue = await DeclareQueueAsync(channel);
        var amqp10 = await fixture.ConnectAmqp10Async();
        try
        {
            var publisher = await amqp10.PublisherBuilder().Queue(queue).BuildAsync();
            var result = await publisher.PublishAsync(Create(stored, idFormat));
            Assert.Equal(Amqp10.OutcomeState.Accepted, result.Outcome.State);
            return await GetAsync(channel, queue);
        }
        finally { await amqp10.CloseAsync(); }
    }

    internal static async Task<string> DeclareQueueAsync(IChannel channel, IDictionary<string, object?>? arguments = null)
    {
        var queue = "outbox-amqp10-" + Guid.NewGuid().ToString("N");
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: arguments);
        return queue;
    }

    /// <summary>The next message of the queue, waited for: an accepted publish is in the queue, but a get may still race its delivery to the reader.</summary>
    internal static async Task<BasicGetResult> GetAsync(IChannel channel, string queue)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (true)
        {
            if (await channel.BasicGetAsync(queue, autoAck: true) is { } got) return got;
            Assert.True(DateTime.UtcNow < deadline, $"No message arrived in {queue}.");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// The writers refuse an id without a plausible time, but a store of the host's own can hold any Guid. Where a time
    /// ordered id has its time, a random one has 48 arbitrary bits, which can be past the last date .NET can express.
    /// </summary>
    [Fact]
    public async Task Message_WhoseIdCarriesNoDate_IsPublishedWithoutACreationTime()
    {
        var id = new Guid("ffffffff-ffff-4fff-bfff-ffffffffffff");
        Assert.True(OutboxMessageIds.GetUnixMilliseconds(id) > (DateTime.MaxValue - DateTime.UnixEpoch).TotalMilliseconds);

        var got = await RoundTripAsync(Stored(Encoding.UTF8.GetBytes(Json), id));

        Assert.Equal(id.ToString("D"), got.BasicProperties.MessageId);
        Assert.False(got.BasicProperties.IsTimestampPresent());
        Assert.Equal(Json, Encoding.UTF8.GetString(got.Body.Span));
    }

    [Fact]
    public async Task Message_ReadOverAmqp091_HasThePropertiesOfTheDirectPublisher()
    {
        var id = OutboxMessageIds.New();
        var correlation = Guid.NewGuid();

        var got = await RoundTripAsync(Stored(Encoding.UTF8.GetBytes(Json), id, traced: true, correlation));

        var p = got.BasicProperties;
        Assert.Equal(id.ToString("D"), p.MessageId);
        Assert.Equal("42", p.Type);
        Assert.Equal(OutboxMessageIds.GetUnixMilliseconds(id) / 1000, p.Timestamp.UnixTime);
        Assert.Equal(OutboxContentTypes.Json, p.ContentType);
        Assert.Null(p.ContentEncoding);
        Assert.Equal(correlation.ToString("D"), p.CorrelationId);
        Assert.Equal(DeliveryModes.Persistent, p.DeliveryMode);
        Assert.Equal(Trace, Encoding.UTF8.GetString((byte[])p.Headers!["traceparent"]!));
        Assert.Equal(Json, Encoding.UTF8.GetString(got.Body.Span));
    }

    [Fact]
    public async Task Message_WithoutTraceOrCorrelation_HasNoHeadersAndNoCorrelationId()
    {
        var got = await RoundTripAsync(Stored(Encoding.UTF8.GetBytes(Json)));

        var p = got.BasicProperties;
        Assert.Null(p.CorrelationId);
        Assert.True(p.Headers is null || !p.Headers.ContainsKey("traceparent"));
    }

    [Fact]
    public async Task Message_ReadOverAmqp10_HasSubjectCreationTimeInMillisecondsAndTheTraceProperty()
    {
        var id = OutboxMessageIds.New();
        var message = await ReadOverAmqp10Async(Stored(Encoding.UTF8.GetBytes(Json), id, traced: true));

        Assert.Equal("42", message.Subject());
        Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(OutboxMessageIds.GetUnixMilliseconds(id)), message.CreationTime().ToUniversalTime());
        Assert.Equal(Trace, message.Property("traceparent"));
        Assert.Equal("42", message.Annotation("x-basic-type"));
        Assert.Equal(id.ToString("D"), message.MessageId());
        Assert.Equal(Json, Encoding.UTF8.GetString(message.Body()));
    }

    [Fact]
    public async Task IdFormatUuid_ReadOverAmqp10_IsAGuid_AndOverAmqp091_IsUrnUuidText()
    {
        var id = OutboxMessageIds.New();
        var correlation = Guid.NewGuid();
        var stored = Stored(Encoding.UTF8.GetBytes(Json), id, correlation: correlation);

        var message = await ReadOverAmqp10Async(stored, RabbitMqAmqp10IdFormat.Uuid);
        var got = await RoundTripAsync(stored, RabbitMqAmqp10IdFormat.Uuid);

        Assert.Equal(id, Assert.IsType<Guid>(message.MessageId()));
        Assert.Equal(correlation, Assert.IsType<Guid>(message.CorrelationId()));
        Assert.Equal("urn:uuid:" + id.ToString("D"), got.BasicProperties.MessageId);
        Assert.Equal("urn:uuid:" + correlation.ToString("D"), got.BasicProperties.CorrelationId);
    }

    [Fact]
    public async Task ContentEncoding_OfACompressedRow_IsSent()
    {
        var got = await RoundTripAsync(Stored(new byte[] { 1, 2, 3 }, encoding: OutboxContentEncoding.ZstdDictionary));

        Assert.Equal(OutboxContentTypes.ZstdDictionaryEncoding, got.BasicProperties.ContentEncoding);
    }

    [Fact]
    public async Task Content_ASliceOfALargerArray_ArrivesWithoutItsNeighbours()
    {
        var slab = Encoding.UTF8.GetBytes("XXXX" + Json + "YYYY");

        var got = await RoundTripAsync(Stored(slab.AsMemory(4, Json.Length)));

        Assert.Equal(Json, Encoding.UTF8.GetString(got.Body.Span));
    }

    [Fact]
    public async Task Content_Empty_ArrivesEmpty()
    {
        var got = await RoundTripAsync(Stored(ReadOnlyMemory<byte>.Empty));

        Assert.Equal(0, got.Body.Length);
    }

    [Fact]
    public async Task Content_ThatIsNotAnArray_ArrivesByteForByte()
    {
        var expected = new byte[1000];
        Random.Shared.NextBytes(expected);
        var native = new NoArrayBytes(expected).Memory;
        Assert.False(MemoryMarshal.TryGetArray<byte>(native, out _));

        var got = await RoundTripAsync(Stored(native));

        Assert.Equal(expected, got.Body.ToArray());
    }

    [Fact]
    public async Task Content_ChangedRightAfterPublishReturnedItsTask_DoesNotChangeWhatArrives()
    {
        await using var amqp091 = await fixture.ConnectAmqp091Async();
        await using var channel = await amqp091.CreateChannelAsync();
        var queue = await DeclareQueueAsync(channel);
        var amqp10 = await fixture.ConnectAmqp10Async();
        try
        {
            var publisher = await amqp10.PublisherBuilder().Queue(queue).BuildAsync();
            // Large enough to span several frames, so a body read after the call would show.
            var source = new byte[256 * 1024];
            Array.Fill(source, (byte)'A');

            var pending = publisher.PublishAsync(Create(Stored(source)));
            Array.Fill(source, (byte)'Z');
            Assert.Equal(Amqp10.OutcomeState.Accepted, (await pending).Outcome.State);

            var got = await GetAsync(channel, queue);
            Assert.Equal(source.Length, got.Body.Length);
            Assert.Equal(-1, got.Body.Span.IndexOfAnyExcept((byte)'A'));
        }
        finally { await amqp10.CloseAsync(); }
    }

    /// <summary>Publishes over AMQP 1.0 and reads over AMQP 1.0, so the typed properties are seen as they were sent.</summary>
    private async Task<Amqp10.IMessage> ReadOverAmqp10Async(OutboxStoredMessage stored, RabbitMqAmqp10IdFormat idFormat = RabbitMqAmqp10IdFormat.Text)
    {
        await using var amqp091 = await fixture.ConnectAmqp091Async();
        await using var channel = await amqp091.CreateChannelAsync();
        var queue = await DeclareQueueAsync(channel);
        var amqp10 = await fixture.ConnectAmqp10Async();
        try
        {
            var publisher = await amqp10.PublisherBuilder().Queue(queue).BuildAsync();
            var result = await publisher.PublishAsync(Create(stored, idFormat));
            Assert.Equal(Amqp10.OutcomeState.Accepted, result.Outcome.State);
            var received = new TaskCompletionSource<Amqp10.IMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var consumer = await amqp10.ConsumerBuilder().Queue(queue).MessageHandler((context, message) =>
            {
                received.TrySetResult(message);
                context.Accept();
                return Task.CompletedTask;
            }).BuildAndStartAsync();
            try { return await received.Task.WaitAsync(Patience); }
            finally { await consumer.CloseAsync(); }
        }
        finally { await amqp10.CloseAsync(); }
    }

    /// <summary>Payload memory that reports no array, as a store with native buffers hands out.</summary>
    private sealed class NoArrayBytes(byte[] content) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => content;
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }
}
