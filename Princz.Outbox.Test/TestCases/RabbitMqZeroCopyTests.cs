using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Xunit;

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

    private Task<IConnection> ConnectAsync() => new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();

    private static OutboxStoredMessage[] Messages(int count, int bytes, IOutboxContentLease? lease) => Enumerable.Range(0, count)
        .Select(_ => new OutboxStoredMessage(OutboxMessageIds.New(), 1, RandomNumberGenerator.GetBytes(bytes), 0, OutboxContentFormat.Raw,
            OutboxContentEncoding.None, ContentLease: lease)).ToArray();

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, what);
            await Task.Delay(10);
        }
    }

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
        var batch = new OutboxPublishResult[messages.Length - half];
        batch.AsSpan().Fill(OutboxPublishResult.NotSent);
        await publisher.PublishBatchAsync(messages[half..], batch, maxInFlight: 8);
        return [.. single, .. batch];
    }

    [Fact]
    public async Task ZeroCopyBody_On_TheSingleAndTheBatchPath_DeliverTheStoredBytes_AndReleaseEveryHold()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ZeroCopyBody = true });
        var lease = new CountingLease();
        // Larger than one frame, so the client writes each body in several pieces.
        var messages = Messages(50, 200 * 1024, lease);

        var results = await PublishBothWaysAsync(publisher, messages);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var delivered = await ConsumeAsync(reader, queue, messages.Length);
        Assert.All(messages, message => Assert.True(message.Content.Span.SequenceEqual(delivered[message.Id])));
        Assert.Equal(50, lease.Retained);
        await WaitUntilAsync(() => lease.Released == 50, "The client did not release every hold.");
    }

    [Fact]
    public async Task ZeroCopyBody_Off_NeverRetains()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue });
        var lease = new CountingLease();
        var messages = Messages(10, 4096, lease);

        var results = await PublishBothWaysAsync(publisher, messages);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var delivered = await ConsumeAsync(reader, queue, messages.Length);
        Assert.All(messages, message => Assert.True(message.Content.Span.SequenceEqual(delivered[message.Id])));
        Assert.Equal(0, lease.Retained);
    }

    [Fact]
    public async Task ZeroCopyBody_On_AMessageWithoutALease_IsPublishedThroughTheCopy()
    {
        await using var connection = await ConnectAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ZeroCopyBody = true });
        var messages = Messages(10, 4096, lease: null);

        var results = await PublishBothWaysAsync(publisher, messages);

        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        var delivered = await ConsumeAsync(reader, queue, messages.Length);
        Assert.All(messages, message => Assert.True(message.Content.Span.SequenceEqual(delivered[message.Id])));
    }

    [Fact]
    public async Task ZeroCopyBody_AnUnroutableMessage_ReleasesItsHold()
    {
        await using var connection = await ConnectAsync();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = "zero-copy-no-such-queue-" + Guid.NewGuid().ToString("N"), ZeroCopyBody = true });
        var lease = new CountingLease();

        var result = await publisher.PublishAsync(Messages(1, 4096, lease)[0]);

        Assert.Equal(OutboxPublishStatus.Unavailable, result.Status);
        Assert.Equal(1, lease.Retained);
        await WaitUntilAsync(() => lease.Released == 1, "The client did not release the hold of a returned message.");
    }

    [Fact]
    public async Task ZeroCopyBody_APublishOnAChannelThatClosed_ReleasesItsHold()
    {
        await using var connection = await ConnectAsync();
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
        await WaitUntilAsync(() => lease.Released == 2, "The client did not release the holds of a closed channel.");
    }

    [Fact]
    public async Task ZeroCopyBody_ACanceledPublish_TakesNoHold()
    {
        await using var connection = await ConnectAsync();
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
        await using var direct = await ConnectAsync();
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
            var results = new OutboxPublishResult[count];
            results.AsSpan().Fill(OutboxPublishResult.NotSent);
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
            var released = DateTime.UtcNow.AddSeconds(30);
            while (!hold.IsReleased)
            {
                Assert.True(DateTime.UtcNow < released, "The client never released the first batch's payload.");
                await Task.Delay(20);
            }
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

    private static void Fill(OutboxMessageBatch batch, int length, byte value)
    {
        batch.ReservePayload(length).Span.Fill(value);
        batch.Add(OutboxMessageIds.New(), 1, length, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
    }
}

/// <summary>The zero-copy path under a real dispatcher and the Npgsql store, whose pooled batches hand out the lease.</summary>
public sealed class RabbitMqZeroCopyDispatchTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatch_WithZeroCopyBody_CompletesEveryRow_WithItsOwnBytes(bool batchPublish)
    {
        const int count = 300;
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            await using var reader = await connection.CreateChannelAsync();
            var queue = (await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue, ZeroCopyBody = true });
            var contents = new Dictionary<Guid, byte[]>();
            await using (var db = TestDbContextFactory.CreateDbContext())
            {
                await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
                for (var i = 0; i < count; i++)
                {
                    var id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddMilliseconds(i));
                    // From less than a frame to several frames.
                    contents[id] = RandomNumberGenerator.GetBytes(Random.Shared.Next(1024, 64 * 1024));
                    db.OutboxMessages.Add(new OutboxMessageEntity
                    {
                        Id = id, TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = contents[id],
                    });
                }
                await db.SaveChangesAsync();
            }
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Layout = TestLayout.Current };
            var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions
            {
                BatchSize = 100, PublishParallelism = 16, BatchPublish = batchPublish,
                PublishBatchTimeout = TimeSpan.FromSeconds(30), RetryIntervals = [TimeSpan.FromMinutes(1)],
            }), NullLogger<OutboxDispatcher>.Instance);

            var acknowledged = 0;
            for (var round = 0; round < 10 && acknowledged < count; round++) acknowledged += (await dispatcher.DispatchAsync()).Acknowledged;

            Assert.Equal(count, acknowledged);
            await using (var db = TestDbContextFactory.CreateDbContext())
                Assert.Equal(count, await db.OutboxMessages.CountAsync(message => message.ProcessedOnUtc != null && message.RetryCount == 0));
            var delivered = new Dictionary<Guid, byte[]>();
            while (await reader.BasicGetAsync(queue, autoAck: true) is { } message)
                delivered.Add(Guid.Parse(message.BasicProperties.MessageId!), message.Body.ToArray());
            Assert.Equal(count, delivered.Count);
            Assert.All(contents, row => Assert.True(row.Value.AsSpan().SequenceEqual(delivered[row.Key])));
        }
        finally { await broker.DisposeAsync(); }
    }
}
