using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;
using static Princz.Outbox.Test.TestCases.RabbitMqPublisherFastPathTests;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Which message in flight a basic.return belongs to. An outside id need not be unique, so the publish number in the header
/// MT-Outbox-Seq names the message together with the id; a returned message must never read as published.
/// </summary>
public sealed class RabbitMqReturnMatchingTests
{
    private const string Header = RabbitMqConfirmedChannel.SequenceHeader;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static OutboxStoredMessage Row() =>
        new(OutboxMessageIds.New(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    private sealed class Sends(ILogger? logger = null) : IDisposable
    {
        internal readonly ConfirmingChannel Channel = new(capacity: 10, nack: null) { Paused = true };
        private RabbitMqConfirmedChannel? _confirms;

        internal Send Arm(ulong sequence, OutboxStoredMessage message, CancellationToken deadline = default)
        {
            var waiter = (_confirms ??= new RabbitMqConfirmedChannel(Channel, zeroCopy: false, logger))
                .Arm(sequence, new CachedString(""), new CachedString("well"), message, "application/octet-stream", null, "1", null);
            // The properties go back to the pool with the waiter, so what was sent is copied here.
            var sent = new BasicProperties { MessageId = waiter.Properties.MessageId, Timestamp = waiter.Properties.Timestamp };
            if (waiter.Properties.Headers is { } headers) sent.Headers = new Dictionary<string, object?>(headers);
            return new Send(sent, waiter.WaitAsync(deadline).AsTask());
        }

        public void Dispose() => Channel.Dispose();
    }

    private sealed record Send(BasicProperties Properties, Task Confirmed);

    private static async Task AssertReturnedAsync(Send send) =>
        await Assert.ThrowsAsync<PublishReturnException>(() => send.Confirmed.WaitAsync(Limit));

    [Fact]
    public void AnOutsideId_IsSentWithItsPublishNumber_AndTheTimeOfTheRow()
    {
        using var sends = new Sends();
        var row = Row();
        var outside = Guid.NewGuid();

        var with = sends.Arm(70, row.WithOutsideId(outside)).Properties;
        var without = sends.Arm(71, row).Properties;

        Assert.Equal(outside.ToString("D"), with.MessageId);
        Assert.Equal(70L, Assert.IsType<long>(with.Headers![Header]));
        Assert.Equal(row.Id.ToString("D"), without.MessageId);
        Assert.False(without.Headers?.ContainsKey(Header) ?? false);
        Assert.Equal(without.Timestamp, with.Timestamp);
    }

    [Fact]
    public void HeadersOfTheRow_AreSentTyped_AndAreGoneFromTheNextMessage()
    {
        using var sends = new Sends();
        var with = sends.Arm(1, Row().WithMetadata("""{"v":2,"headers":{"flag":true,"ratio":2.0,"size":7,"tenant":"north"}}""")).Properties;
        var without = sends.Arm(2, Row()).Properties;

        Assert.Equal(["True", 2.0, 7L, "north"], new[] { "flag", "ratio", "size", "tenant" }.Select(name => with.Headers![name]));
        Assert.Equal(4, with.Headers!.Count);
        Assert.True(without.Headers is null or { Count: 0 });
    }

    // 64 slots: numbers a multiple of 64 apart share one, so the ring has grown or set a send aside by then.
    [Theory]
    [InlineData(1, 2)]
    [InlineData(63, 64)]
    [InlineData(1, 65)]
    [InlineData(64, 192)]
    public async Task TwoInFlight_WithOneOutsideId_TheReturnedOneIsNotPublished_AndTheOtherIs(ulong first, ulong second)
    {
        var shared = Guid.NewGuid();
        foreach (var laterIsReturned in new[] { true, false })
        {
            using var sends = new Sends();
            var one = sends.Arm(first, Row().WithOutsideId(shared));
            var two = sends.Arm(second, Row().WithOutsideId(shared));
            var (returned, routed) = laterIsReturned ? (two, one) : (one, two);

            await sends.Channel.ReturnAsync(returned.Properties);
            await sends.Channel.AckAsync(first);
            await sends.Channel.AckAsync(second);

            await AssertReturnedAsync(returned);
            await routed.Confirmed.WaitAsync(Limit);
        }
    }

    // The header is an old copy, for example of a forwarded message: the number alone does not decide.
    [Fact]
    public async Task AnOrdinaryMessage_WhoseHeadersHoldAnOldNumber_IsFoundByItsRowId()
    {
        using var sends = new Sends();
        var named = sends.Arm(5, Row().WithOutsideId(Guid.NewGuid()));
        var ordinary = sends.Arm(6, Row());

        await sends.Channel.ReturnAsync(new BasicProperties
        {
            MessageId = ordinary.Properties.MessageId, Headers = new Dictionary<string, object?> { [Header] = 5L },
        });
        await sends.Channel.AckAsync(6, multiple: true);

        await AssertReturnedAsync(ordinary);
        await named.Confirmed.WaitAsync(Limit);
    }

    // No call stores this name, but a row written by hand could: the publisher leaves it to its own number.
    [Fact]
    public async Task AnOrdinaryRow_WhoseStoredHeadersHoldAnOldNumber_IsFoundByItsRowId()
    {
        using var sends = new Sends();
        var named = sends.Arm(5, Row().WithOutsideId(Guid.NewGuid()));
        var ordinary = sends.Arm(6, Row().WithMetadata("""{"v":2,"headers":{"MT-Outbox-Seq":5,"tenant":"north"}}"""));
        var outside = sends.Arm(7, Row().WithMetadata($$$"""{"v":2,"messageId":"{{{Guid.NewGuid()}}}","headers":{"MT-Outbox-Seq":5}}"""));
        Assert.Equal(5L, ordinary.Properties.Headers![Header]);
        Assert.Equal("north", ordinary.Properties.Headers["tenant"]);
        Assert.Equal(7L, outside.Properties.Headers![Header]);

        await sends.Channel.ReturnAsync(ordinary.Properties);
        await sends.Channel.AckAsync(7, multiple: true);

        await AssertReturnedAsync(ordinary);
        await named.Confirmed.WaitAsync(Limit);
        await outside.Confirmed.WaitAsync(Limit);
    }

    public static TheoryData<object?> UnexpectedNumbers => [null, "5", 5, 5UL, -5L, 0L, long.MaxValue, 5.0, true, new byte[] { 5 }, new List<object?> { 5L }];

    [Theory]
    [MemberData(nameof(UnexpectedNumbers))]
    public async Task AnUnexpectedHeader_DoesNotThrow_AndTheRowIdStillFindsTheMessage(object? value)
    {
        using var sends = new Sends();
        var named = sends.Arm(5, Row().WithOutsideId(Guid.NewGuid()));
        var ordinary = sends.Arm(6, Row());
        var headers = new Dictionary<string, object?> { [Header] = value };

        await sends.Channel.ReturnAsync(new BasicProperties { MessageId = named.Properties.MessageId, Headers = headers });
        await sends.Channel.ReturnAsync(new BasicProperties { MessageId = ordinary.Properties.MessageId, Headers = headers });
        await sends.Channel.AckAsync(6, multiple: true);

        await AssertReturnedAsync(ordinary);
        // Its return had no usable number, so nothing ties it to this message.
        await named.Confirmed.WaitAsync(Limit);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("no guid")]
    [InlineData(null)]
    public async Task ANumberWithAnotherId_IsNotPublished_ButTriedAgain_AndCountedAndLogged(string? id)
    {
        using var counted = new Unmatched();
        var log = new TestLog();
        using var sends = new Sends(log);
        var named = sends.Arm(5, Row().WithOutsideId(Guid.NewGuid()));
        var ordinary = sends.Arm(6, Row());
        var properties = new BasicProperties { Headers = new Dictionary<string, object?> { [Header] = 5L } };
        if (id is not null) properties.MessageId = id == "other" ? Guid.NewGuid().ToString("D") : id;

        await sends.Channel.ReturnAsync(properties);
        await sends.Channel.AckAsync(6, multiple: true);

        await Assert.ThrowsAsync<RabbitMqUnmatchedReturnException>(() => named.Confirmed.WaitAsync(Limit));
        await ordinary.Confirmed.WaitAsync(Limit);
        Assert.Equal(1, counted.Total);
        Assert.Contains("fits no message in flight", Assert.Single(log.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANumberOfAnOrdinaryMessage_NamesNothing()
    {
        using var counted = new Unmatched();
        using var sends = new Sends();
        var ordinary = sends.Arm(6, Row());

        await sends.Channel.ReturnAsync(new BasicProperties
        {
            MessageId = Guid.NewGuid().ToString("D"), Headers = new Dictionary<string, object?> { [Header] = 6L },
        });
        await sends.Channel.AckAsync(6);

        await ordinary.Confirmed.WaitAsync(Limit);
        Assert.Equal(1, counted.Total);
    }

    // The client swallows what a handler throws, and the ack that follows would then publish the message.
    [Fact]
    public async Task ALoggerThatThrows_ChangesNothing()
    {
        using var sends = new Sends(new TestLog { Throws = true });
        var named = sends.Arm(5, Row().WithOutsideId(Guid.NewGuid()));

        await sends.Channel.ReturnAsync(new BasicProperties
        {
            MessageId = "x", Headers = new Dictionary<string, object?> { [Header] = 5L },
        });
        await sends.Channel.AckAsync(5);

        await Assert.ThrowsAsync<RabbitMqUnmatchedReturnException>(() => named.Confirmed.WaitAsync(Limit));
    }

    // The return of an abandoned try carries that try's number, so it leaves the retry alone.
    [Fact]
    public async Task AReturn_OfAnAbandonedTryWithAnOutsideId_DoesNotReachItsRetry_NorCount()
    {
        using var counted = new Unmatched();
        using var sends = new Sends();
        var row = Row().WithOutsideId(Guid.NewGuid());
        using var deadline = new CancellationTokenSource();
        var first = sends.Arm(1, row, deadline.Token);
        await deadline.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Confirmed);
        var retry = sends.Arm(65, row);

        await sends.Channel.ReturnAsync(first.Properties);
        await sends.Channel.AckAsync(65, multiple: true);

        await retry.Confirmed.WaitAsync(Limit);
        Assert.Equal(0, counted.Total);
    }

    // An outside id equal to the row id says nothing more than the row id, so the message stays an ordinary one.
    [Fact]
    public async Task AnOutsideIdEqualToTheRowId_IsSentAsAnOrdinaryMessage()
    {
        using var sends = new Sends();
        var row = Row();
        var send = sends.Arm(1, row.WithOutsideId(row.Id));

        Assert.False(send.Properties.Headers?.ContainsKey(Header) ?? false);
        await sends.Channel.ReturnAsync(send.Properties);
        await sends.Channel.AckAsync(1);
        await AssertReturnedAsync(send);
    }

    /// <summary>What the dispatcher sees: a retry, not a published message and not a charged failure.</summary>
    [Fact]
    public async Task ThePublisher_ReportsANumberWithAnotherId_AsUnavailable()
    {
        using var connection = new FakeConnection(capacity: 10);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection.Proxy,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "well", ChannelCount = 1 });
        var channel = Assert.Single(connection.Channels);
        channel.Paused = true;

        var send = publisher.PublishAsync(Row().WithOutsideId(Guid.NewGuid())).AsTask();
        await channel.ReturnAsync(new BasicProperties
        {
            MessageId = Guid.NewGuid().ToString("D"), Headers = new Dictionary<string, object?> { [Header] = 1L }
        });
        await channel.AckAsync(1);

        Assert.Equal(OutboxPublishStatus.Unavailable, (await send.WaitAsync(Limit)).Status);
        channel.Paused = false;
        await publisher.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    /// <summary>Counts outbox.unmatched_returns of the test's own flow of execution only.</summary>
    private sealed class Unmatched : IDisposable
    {
        private static readonly AsyncLocal<Unmatched?> Current = new();
        private readonly MeterListener _listener = new();
        internal long Total;

        internal Unmatched()
        {
            Current.Value = this;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == OutboxInstrumentation.MeterName && instrument.Name == "outbox.unmatched_returns")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) =>
            {
                if (ReferenceEquals(Current.Value, this)) Interlocked.Add(ref Total, value);
            });
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class TestLog : ILogger
    {
        internal readonly List<string> Lines = [];
        internal bool Throws;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Throws) throw new InvalidOperationException("The log is gone.");
            Lines.Add(formatter(state, exception));
        }
    }
}
