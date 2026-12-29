using System.Text;
using NATS.Client.Core;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.Nats;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record NatsNativeOrder(int Number);
public sealed record NatsPlainOrder(int Number);
public sealed record NatsLateRegisteredOrder(int Number);

public sealed class NatsWireFormatTests(NatsPublisherFixture fixture) : IClassFixture<NatsPublisherFixture>
{
    private const int NativeType = 9791, PlainType = 9792, LateType = 9799;
    private const string Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(2);

    static NatsWireFormatTests()
    {
        MessageTypeHelper.Add(NativeType, typeof(NatsNativeOrder));
        MessageTypeHelper.Add(PlainType, typeof(NatsPlainOrder));
    }

    private static OutboxStoredMessage Row(int type, OutboxContentFormat format = OutboxContentFormat.Json) =>
        new(OutboxMessageIds.New(), type, "{}"u8.ToArray(), 0, format, OutboxContentEncoding.None,
            Encoding.ASCII.GetBytes(Trace), Guid.NewGuid());

    [Fact]
    public async Task WolverineFormat_UsesTheSubjectInsteadOfTheTopicOrSubjectSelector()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (ownStream, own) = await NatsTestServer.CreateStreamAsync(connection);
        var (stream, target) = await NatsTestServer.CreateStreamAsync(connection);
        var formats = new OutboxWireFormats().Wolverine<NatsNativeOrder>(w => w.ToTopic("orders-kafka").ToSubject(target));
        await using var publisher = new NatsOutboxPublisher(connection, new()
        {
            Subject = own, SubjectForType = _ => own, WireFormats = formats,
        });
        var row = Row(NativeType);

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);
        var received = Assert.Single(await NatsTestServer.ReadAllAsync(stream));
        Assert.Equal(0, await NatsTestServer.CountAsync(ownStream));
        Assert.Equal(row.Id.ToString("D"), NatsTestServer.Header(received, "id"));
        Assert.Equal(row.Id.ToString("D"), NatsTestServer.Header(received, NatsOutboxHeaders.MessageId));
        Assert.Equal(row.CorrelationId?.ToString("D"), NatsTestServer.Header(received, NatsOutboxHeaders.CorrelationId));
        Assert.Equal(typeof(NatsNativeOrder).FullName, NatsTestServer.Header(received, "message-type"));
        Assert.Equal(Trace, NatsTestServer.Header(received, "parent-id"));
    }

    [Fact]
    public async Task MissingFormatSubject_IsFailedInMixedBatch_AndItsOutageTakesPrecedence()
    {
        var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        await using var ownedConnection = connection;
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var formats = new OutboxWireFormats().Wolverine<NatsNativeOrder>(w =>
            w.ToSubject($"missing_{Guid.NewGuid():N}").RetryMissingDestinationAfter(Retry));
        await using var publisher = new NatsOutboxPublisher(connection, new() { Subject = subject, WireFormats = formats });
        var results = NatsTestServer.Unset(4);

        await publisher.PublishBatchAsync([Row(PlainType), Row(NativeType), Row(PlainType), Row(NativeType)], results, maxInFlight: 4);

        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Failed, OutboxPublishStatus.Published, OutboxPublishStatus.Failed],
            results.Select(result => result.Status));
        Assert.Equal(Retry, results[1].RetryAfter);
        Assert.Equal(Retry, results[3].RetryAfter);
        Assert.Equal(2, await NatsTestServer.CountAsync(stream));

        await connection.DisposeAsync();
        Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(Row(NativeType))).Status);
    }

    [Fact]
    public async Task UnknownTypeIsNotCached_AndNonJsonRowsAreRejected()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var formats = new OutboxWireFormats().Wolverine<NatsLateRegisteredOrder>(w => w.ToSubject(subject));
        await using var publisher = new NatsOutboxPublisher(connection, new() { Subject = subject, WireFormats = formats });

        Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(Row(LateType))).Status);
        MessageTypeHelper.Add(LateType, typeof(NatsLateRegisteredOrder));
        Assert.Equal(OutboxPublishStatus.Rejected, (await publisher.PublishAsync(Row(LateType, OutboxContentFormat.Raw))).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row(LateType))).Status);
        Assert.Equal(1, await NatsTestServer.CountAsync(stream));
    }

    [Fact]
    public async Task Latin1TypeNameAndContentType_ArriveUnchanged_WhenBothSidesUseLatin1Headers()
    {
        const string name = "Bestellung.Gr\u00f6\u00dfe", contentType = "application/vnd.gr\u00f6\u00dfe+json";
        await using var connection = new NatsConnection(new NatsOpts { Url = fixture.Url, HeaderEncoding = Encoding.Latin1 });
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var formats = new OutboxWireFormats().Wolverine<NatsNativeOrder>(w => w.ToSubject(subject).TypeName(name));
        await using var publisher = new NatsOutboxPublisher(connection, new() { Subject = subject, WireFormats = formats, ContentType = contentType });

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row(NativeType))).Status);
        var received = Assert.Single(await NatsTestServer.ReadAllAsync(stream));
        Assert.Equal(name, NatsTestServer.Header(received, NatsOutboxHeaders.Type));
        Assert.Equal(name, NatsTestServer.Header(received, "message-type"));
        Assert.Equal(contentType, NatsTestServer.Header(received, NatsOutboxHeaders.ContentType));
    }

    [Fact]
    public async Task Create_RefusesMassTransitFormats()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        Assert.Throws<InvalidOperationException>(() => new NatsOutboxPublisher(connection, new()
        {
            Subject = "orders", WireFormats = new OutboxWireFormats().MassTransit<NatsNativeOrder>(),
        }));
    }

    /// <summary>
    /// JetStream drops a second message with the same Nats-Msg-Id, so that header keeps the row id: two messages with one
    /// outside id both arrive, and each carries it in a header of its own.
    /// </summary>
    [Fact]
    public async Task AnOutsideId_HasAHeaderOfItsOwn_AndTwoMessagesWithOneBothArrive()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var formats = new OutboxWireFormats().Wolverine<NatsNativeOrder>(w => w.ToSubject(subject));
        await using var publisher = new NatsOutboxPublisher(connection, new() { Subject = subject, WireFormats = formats });
        var outside = Guid.NewGuid();
        OutboxStoredMessage[] rows = [Row(NativeType).WithOutsideId(outside), Row(PlainType).WithOutsideId(outside), Row(PlainType)];

        foreach (var row in rows) Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);

        var received = await NatsTestServer.ReadAllAsync(stream);
        Assert.Equal(rows.Select(row => row.Id.ToString("D")), received.Select(m => NatsTestServer.Header(m, NatsOutboxHeaders.MessageId)));
        Assert.Equal([outside.ToString("D"), outside.ToString("D"), null], received.Select(m => NatsTestServer.Header(m, NatsOutboxHeaders.OutsideMessageId)));
        Assert.Equal(outside.ToString("D"), NatsTestServer.Header(received[0], "id"));
    }

    [Fact]
    public async Task HeadersOfTheRow_AreSent_AndTheLibrarysOwnWin()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection, new() { Subject = subject });
        var row = Row(PlainType).WithMetadata("""{"v":2,"headers":{"empty":"","flag":true,"Nats-Msg-Id":"forged","ratio":2.5,"size":7,"tenant":"north west"}}""");

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row(PlainType))).Status);

        var received = await NatsTestServer.ReadAllAsync(stream);
        Assert.Equal(["", "True", "2.5", "7", "north west", row.Id.ToString("D")],
            new[] { "empty", "flag", "ratio", "size", "tenant", NatsOutboxHeaders.MessageId }.Select(name => NatsTestServer.Header(received[0], name)));
        Assert.Null(NatsTestServer.Header(received[1], "tenant"));
    }

    /// <summary>What NATS would change or cut fails its own message only, and nothing of it is sent.</summary>
    [Theory]
    [InlineData("""{"with space":"x"}""")]
    [InlineData("""{"with:colon":"x"}""")]
    [InlineData("""{"\u00e9szak":"x"}""")]
    [InlineData("""{"x":"two\r\nlines"}""")]
    [InlineData("""{"x":"two\nlines"}""")]
    [InlineData("""{"x":" before"}""")]
    [InlineData("""{"x":"after "}""")]
    [InlineData("""{"x":"\u00e9szak"}""")]
    public async Task AHeaderThatNatsCannotCarry_FailsTheMessage(string headers)
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = fixture.Url, HeaderEncoding = Encoding.ASCII });
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        await using var publisher = new NatsOutboxPublisher(connection, new() { Subject = subject });
        var results = NatsTestServer.Unset(3);

        await publisher.PublishBatchAsync([Row(PlainType), Row(PlainType).WithMetadata($$"""{"v":2,"headers":{{headers}}}"""), Row(PlainType)], results, maxInFlight: 3);

        Assert.Equal([OutboxPublishStatus.Published, OutboxPublishStatus.Failed, OutboxPublishStatus.Published], results.Select(r => r.Status));
        Assert.Contains("header", results[1].Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, await NatsTestServer.CountAsync(stream));
    }
}
