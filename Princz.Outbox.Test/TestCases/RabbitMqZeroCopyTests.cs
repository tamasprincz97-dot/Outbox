using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Xunit;
using static Princz.Outbox.Test.TestUtils.Polling;
using static Princz.Outbox.Test.TestUtils.TestBatches;

#pragma warning disable CS0618 // Verify compatibility with existing ZeroCopyBody configurations.

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="RabbitMqOutboxPublisherOptions.ZeroCopyBody"/>: the client sends from the batch's memory, and every hold the
/// publisher takes on that memory is released exactly once, by the client, whatever happens to the publish.
/// </summary>
public sealed class RabbitMqZeroCopyTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    /// <summary>A lease that only counts: its messages own their arrays, so nothing has to be kept alive.</summary>
    private sealed class CountingLease : IOutboxContentLease, IDisposable
    {
        private int _retained, _released;
        public int Retained => Volatile.Read(ref _retained);
        public int Released => Volatile.Read(ref _released);

        public IDisposable Retain()
        {
            Interlocked.Increment(ref _retained);
            return this;
        }

        public void Dispose() => Interlocked.Increment(ref _released);
    }

    private static OutboxStoredMessage[] Messages(int count, int bytes, IOutboxContentLease? lease) => Enumerable.Range(0, count)
        .Select(_ => new OutboxStoredMessage(OutboxMessageIds.New(), 1, RandomNumberGenerator.GetBytes(bytes), 0, OutboxContentFormat.Raw,
            OutboxContentEncoding.None, ContentLease: lease)).ToArray();

    /// <summary>Reads until every expected message has arrived, by message id.</summary>
    private static async Task<Dictionary<Guid, byte[]>> ConsumeAsync(IChannel reader, string queue, int expected)
    {
        var delivered = new Dictionary<Guid, byte[]>();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (delivered.Count < expected)
        {
            if (await reader.BasicGetAsync(queue, autoAck: true) is { } message)
            {
                delivered.Add(Guid.Parse(message.BasicProperties.MessageId!), message.Body.ToArray());
                continue;
            }
            Assert.True(DateTime.UtcNow < deadline, $"{delivered.Count} of {expected} messages arrived.");
            await Task.Delay(20);
        }
        return delivered;
    }

    private static async Task<OutboxPublishResult[]> PublishBothWaysAsync(RabbitMqOutboxPublisher publisher, OutboxStoredMessage[] messages)
    {
        var half = messages.Length / 2;
        var single = await Task.WhenAll(messages[..half].Select(message => publisher.PublishAsync(message).AsTask()));
        var batch = Unset(messages.Length - half);
        await publisher.PublishBatchAsync(messages[half..], batch, maxInFlight: 8);
        return [.. single, .. batch];
    }

    /// <summary>
    /// Publishes <paramref name="count"/> messages of <paramref name="bytes"/> bytes on the single and the batch path. Each
    /// must arrive with its stored bytes, and a lease must have been asked for exactly <paramref name="retained"/> holds.
    /// </summary>
    private async Task PublishBothWays_DeliversTheStoredBytesAsync(bool zeroCopy, CountingLease? lease, int count, int bytes, int retained)
    {
        await using var connection = await fixture.ConnectAmqp091Async();
        await using var reader = await connection.CreateChannelAsync();
        var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ZeroCopyBody = zeroCopy });
        var messages = Messages(count, bytes, lease);

        var results = await PublishBothWaysAsync(publisher, messages);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var delivered = await ConsumeAsync(reader, queue, messages.Length);
        Assert.All(messages, message => Assert.True(message.Content.Span.SequenceEqual(delivered[message.Id])));
        if (lease is null) return;
        Assert.Equal(retained, lease.Retained);
        // Only a hold that was taken is given back, by the client's write loop, which can run just after the publish.
        if (retained > 0) await WaitUntil(() => lease.Released == retained, "the client releases every hold", seconds: 10);
    }

    // 200 KiB is larger than one frame, so the client writes each body in several pieces.
    [Fact]
    public Task ZeroCopyBody_On_TheSingleAndTheBatchPath_DeliverTheStoredBytes_AndReleaseEveryHold() =>
        PublishBothWays_DeliversTheStoredBytesAsync(zeroCopy: true, lease: new CountingLease(), count: 50, bytes: 200 * 1024, retained: 50);

    [Fact]
    public Task ZeroCopyBody_Off_NeverRetains() =>
        PublishBothWays_DeliversTheStoredBytesAsync(zeroCopy: false, lease: new CountingLease(), count: 10, bytes: 4096, retained: 0);

    [Fact]
    public Task ZeroCopyBody_On_AMessageWithoutALease_IsPublishedThroughTheCopy() =>
        PublishBothWays_DeliversTheStoredBytesAsync(zeroCopy: true, lease: null, count: 10, bytes: 4096, retained: 0);

    [Fact]
    public async Task ZeroCopyBody_AnUnroutableMessage_ReleasesItsHold()
    {
        await using var connection = await fixture.ConnectAmqp091Async();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "zero-copy-no-such-queue-" + Guid.NewGuid().ToString("N"), ZeroCopyBody = true });
        var lease = new CountingLease();

        var result = await publisher.PublishAsync(Messages(1, 4096, lease)[0]);

        Assert.Equal(OutboxPublishStatus.Failed, result.Status);
        Assert.Equal(1, lease.Retained);
        await WaitUntil(() => lease.Released == 1, "the client releases the hold of a returned message", seconds: 10);
    }

    [Fact]
    public async Task ZeroCopyBody_APublishOnAChannelThatClosed_ReleasesItsHold()
    {
        await using var connection = await fixture.ConnectAmqp091Async();
        await using var admin = await connection.CreateChannelAsync();
        var exchange = "zero-copy-" + Guid.NewGuid().ToString("N");
        await admin.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: false, autoDelete: false);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "any", ChannelCount = 1, ZeroCopyBody = true });
        // A publish to a missing exchange makes the broker close the channel with 404.
        await admin.ExchangeDeleteAsync(exchange);
        var lease = new CountingLease();
        var messages = Messages(2, 4096, lease);

        // The second publish finds the closed channel and replaces it; the broker closes that one too.
        var first = await publisher.PublishAsync(messages[0]);
        var second = await publisher.PublishAsync(messages[1]);

        Assert.Equal(OutboxPublishStatus.Outage, first.Status);
        Assert.Equal(OutboxPublishStatus.Outage, second.Status);
        Assert.Equal(2, lease.Retained);
        await WaitUntil(() => lease.Released == 2, "the client releases the holds of a closed channel", seconds: 10);
    }

    [Fact]
    public async Task ZeroCopyBody_ACanceledPublish_TakesNoHold()
    {
        await using var connection = await fixture.ConnectAmqp091Async();
        await using var reader = await connection.CreateChannelAsync();
        var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ZeroCopyBody = true });
        var lease = new CountingLease();
        var messages = Messages(2, 4096, lease);
        var results = new OutboxPublishResult[1];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(messages[0], new CancellationToken(canceled: true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await publisher.PublishBatchAsync(messages[1..], results, maxInFlight: 1, new CancellationToken(canceled: true)));

        // The token is checked before a hold is taken, so there is nothing to release.
        Assert.Equal(0, lease.Retained);
        Assert.Equal(0, lease.Released);
    }

    /// <summary>
    /// The case the content lease exists for. The broker stops reading, so the client keeps bodies of the batch in its
    /// write queue past the publish deadline. The batch ends on time and its instance is filled again, as a store's pool
    /// does it. What the client then writes must still be the first batch's bytes.
    /// </summary>
    [Fact]
    public async Task ZeroCopyBody_BrokerStallsPastTheDeadline_TheNextBatchDoesNotChangeWhatArrives()
    {
        const int count = 32, bytes = 1 << 20;
        var broker = new Uri(fixture.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(broker.Host, broker.Port);
        await using var direct = await fixture.ConnectAmqp091Async();
        await using var reader = await direct.CreateChannelAsync();
        // Declared on the direct connection, so reading it does not depend on the stalled one.
        var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        {
            await using var stalled = await new ConnectionFactory { Uri = new UriBuilder(broker) { Host = "127.0.0.1", Port = proxy.Port }.Uri }
                .CreateConnectionAsync();
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(stalled,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ChannelCount = 1, ZeroCopyBody = true });
            using var batch = new OutboxMessageBatch(capacity: count, reusable: true);
            batch.Lease(count);
            // 32 MiB, more than the socket buffers between the client and the proxy hold.
            for (var i = 0; i < count; i++) Fill(batch, bytes, (byte)'A');
            // The batch's hold, to watch: taking one and giving it back leaves the count as it was.
            var hold = (OutboxPayloadHold)batch[0].ContentLease!.Retain();
            hold.Dispose();

            proxy.Pause();
            var results = Unset(count);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var clock = Stopwatch.StartNew();
            try { await publisher.PublishBatchAsync(batch, results, maxInFlight: count, deadline.Token); }
            catch (OperationCanceledException) { }
            // The publisher did not wait for the client to write the bodies.
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"The publish took {clock.Elapsed}.");
            Assert.DoesNotContain(results, result => result.Status == OutboxPublishStatus.Published);
            // Bodies are still in the client's write queue, or this test proves nothing.
            Assert.False(hold.IsIdle);

            // The batch ends, as the store's pool ends it, and the next batch reuses the instance.
            Assert.True(((IPooledResettable)batch).TryReset());
            batch.Lease(count);
            for (var i = 0; i < count; i++) Fill(batch, bytes, (byte)'B');

            proxy.Resume();
            await WaitUntil(() => hold.IsReleased, "the client releases the first batch's payload", seconds: 30);
            // Every body the client wrote is confirmed before the queue is read: the publisher's channel settles in order.
            await publisher.DisposeAsync();
            await stalled.CloseAsync();
            var delivered = new List<byte[]>();
            var quiet = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < quiet)
            {
                if (await reader.BasicGetAsync(queue, autoAck: true) is not { } message)
                {
                    await Task.Delay(50);
                    continue;
                }
                delivered.Add(message.Body.ToArray());
                quiet = DateTime.UtcNow.AddSeconds(2);
            }

            Assert.InRange(delivered.Count, 1, count);
            Assert.All(delivered, body =>
            {
                Assert.Equal(bytes, body.Length);
                Assert.Equal(-1, body.AsSpan().IndexOfAnyExcept((byte)'A'));
            });
            Assert.Equal(-1, batch[0].Content.Span.IndexOfAnyExcept((byte)'B'));
            ((IPooledResettable)batch).TryReset();
        }
    }
}

/// <summary>The zero-copy path under a real dispatcher and the Npgsql store, whose pooled batches hand out the lease.</summary>
public sealed class RabbitMqZeroCopyDispatchTests(TestDbInDockerFixture fixture, RabbitMqPublisherFixture broker)
    : TestDbTestBase(fixture), IClassFixture<RabbitMqPublisherFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatch_WithZeroCopyBody_CompletesEveryRow_WithItsOwnBytes(bool batchPublish)
    {
        const int count = 300;
        await using var connection = await broker.ConnectAmqp091Async();
        await using var reader = await connection.CreateChannelAsync();
        var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ZeroCopyBody = true });
        // From less than a frame to several frames.
        var contents = Enumerable.Range(0, count).Select(_ => RandomNumberGenerator.GetBytes(Random.Shared.Next(1024, 64 * 1024))).ToArray();
        // Stated here because the suites differ in them: ids a millisecond apart, 30 seconds to publish a batch.
        var ids = await SeedAsync(TimeSpan.FromMilliseconds(1), contents);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
        var dispatcher = Dispatcher(store, publisher, TimeSpan.FromSeconds(30), options => options.BatchPublish = batchPublish);

        var acknowledged = 0;
        for (var round = 0; round < 10 && acknowledged < count; round++) acknowledged += (await dispatcher.DispatchAsync()).Acknowledged;

        Assert.Equal(count, acknowledged);
        await using (var db = TestDbContextFactory.CreateDbContext())
            Assert.Equal(count, await db.OutboxMessages.CountAsync(message => message.ProcessedOnUtc != null && message.RetryCount == 0));
        var delivered = new Dictionary<Guid, byte[]>();
        while (await reader.BasicGetAsync(queue, autoAck: true) is { } message)
            delivered.Add(Guid.Parse(message.BasicProperties.MessageId!), message.Body.ToArray());
        Assert.Equal(count, delivered.Count);
        Assert.All(ids.Zip(contents), row => Assert.True(row.Second.AsSpan().SequenceEqual(delivered[row.First])));
    }
}
