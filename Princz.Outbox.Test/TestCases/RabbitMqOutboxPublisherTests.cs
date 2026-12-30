using System.Reflection;
using System.Text.Json;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Testcontainers.RabbitMq;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization.MemoryPack;
using Princz.Outbox.Transport.MassTransit;
using Princz.Outbox.Transport.RabbitMq;

namespace Princz.Outbox.Test.TestCases;

public sealed class RabbitMqOutboxPublisherTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    // Above the broker's default 16 MiB max_message_size, which closes the channel.
    private const int OversizedBytes = 17 * 1024 * 1024;

    [Fact]
    public async Task MixedFormatsInOneBatch_UseEachRowsStoredFormatEncodingAndExactBytes()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var json = new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var serializer = new MessagePackOutboxSerializer(useLz4: true, legacySerializer: json);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, Serializer = serializer });
        var payload = new MessagePackOutboxTests.Event { OutboxMessageId = OutboxMessageIds.New(), Text = "mixed" };
        var large = new MessagePackOutboxTests.Event { OutboxMessageId = OutboxMessageIds.New(), Text = new string('x', 8192) };
        var small = serializer.Serialize(payload);
        var compressed = serializer.Serialize(large);
        Assert.Equal(OutboxContentEncoding.MessagePackLz4BlockArray, compressed.Encoding);
        // (row, expected content-type, expected content-encoding, expected text)
        var rows = new (OutboxStoredMessage Row, string ContentType, string? Encoding, string Text)[]
        {
            // Headers come from the columns.
            (new(Guid.NewGuid(), 1, small.Content, 0, OutboxContentFormat.MessagePack, small.Encoding), OutboxContentTypes.MessagePack, null, payload.Text),
            (new(Guid.NewGuid(), 1, compressed.Content, 0, OutboxContentFormat.MessagePack, compressed.Encoding),
                OutboxContentTypes.MessagePack, OutboxContentTypes.MessagePackLz4BlockArrayEncoding, large.Text),
            (new(Guid.NewGuid(), 1, json.Serialize(payload).Content, 0, OutboxContentFormat.Json, OutboxContentEncoding.None), OutboxContentTypes.Json, null, payload.Text),
        };
        using var batch = OutboxMessageBatch.CopyFrom(rows.Select(row => row.Row).ToArray());
        await Task.WhenAll(batch.Select(message => publisher.PublishAsync(message).AsTask()));
        for (var i = 0; i < rows.Length; i++)
        {
            var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
            Assert.NotNull(delivered);
            var (row, contentType, encoding, text) = rows.Single(row => row.Row.Id == Guid.Parse(delivered.BasicProperties.MessageId!));
            Assert.Equal(contentType, delivered.BasicProperties.ContentType);
            Assert.Equal(encoding, delivered.BasicProperties.ContentEncoding);
            Assert.Equal(row.Content.ToArray(), delivered.Body.ToArray());
            Assert.True(delivered.BasicProperties.Persistent);
            var decoded = Assert.IsType<MessagePackOutboxTests.Event>(
                serializer.DeserializeMemory(delivered.Body, typeof(MessagePackOutboxTests.Event), row.Format, row.Encoding));
            Assert.Equal(text, decoded.Text);
        }
    }

    [Fact]
    public async Task StoredFormat_SetsHeadersWithoutSniffing_EvenWithoutASerializer()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName });
        // The bytes look like JSON; the row's format wins every time, and nothing sniffs the bytes.
        var body = "{\"a\":1}"u8.ToArray();
        await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, body, 0, OutboxContentFormat.MemoryPack, OutboxContentEncoding.None));
        await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, body, 0, OutboxContentFormat.MessagePack, OutboxContentEncoding.MessagePackLz4BlockArray));
        await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, body, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None));
        // A custom format with no serializer to map it.
        await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, body, 0, (OutboxContentFormat)1000, OutboxContentEncoding.None));
        var expected = new (string Type, string? Encoding)[]
        {
            (OutboxContentTypes.MemoryPack, null),
            (OutboxContentTypes.MessagePack, OutboxContentTypes.MessagePackLz4BlockArrayEncoding),
            (OutboxContentTypes.OctetStream, null),
            (OutboxContentTypes.OctetStream, null),
        };
        foreach (var (type, encoding) in expected)
        {
            var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
            Assert.NotNull(delivered);
            Assert.Equal(type, delivered.BasicProperties.ContentType);
            Assert.Equal(encoding, delivered.BasicProperties.ContentEncoding);
        }
    }

    [Fact]
    public async Task StoredTraceparentAndCorrelation_AreSentOnlyWhenPresent_AndTimestampIsTheIdTime()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        // One channel, so the second send reuses the first one's properties and must not inherit its values.
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        var time = new DateTimeOffset(2026, 11, 9, 10, 30, 15, 999, TimeSpan.Zero);
        var traceParent = $"00-{System.Diagnostics.ActivityTraceId.CreateRandom()}-{System.Diagnostics.ActivitySpanId.CreateRandom()}-01";
        var correlation = Guid.NewGuid();
        var full = new OutboxStoredMessage(OutboxMessageIds.New(time), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw,
            OutboxContentEncoding.None, System.Text.Encoding.UTF8.GetBytes(traceParent), correlation);
        var bare = new OutboxStoredMessage(OutboxMessageIds.New(time.AddSeconds(5)), 1, new byte[] { 2 }, 0, OutboxContentFormat.Raw,
            OutboxContentEncoding.None);
        await publisher.PublishAsync(full);
        await publisher.PublishAsync(bare);

        var first = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
        Assert.NotNull(first);
        Assert.Equal(full.Id.ToString("D"), first.BasicProperties.MessageId);
        Assert.Equal(traceParent, System.Text.Encoding.UTF8.GetString((byte[])first.BasicProperties.Headers!["traceparent"]!));
        Assert.Equal(correlation.ToString("D"), first.BasicProperties.CorrelationId);
        Assert.Equal(time.ToUnixTimeSeconds(), first.BasicProperties.Timestamp.UnixTime);

        var second = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
        Assert.NotNull(second);
        Assert.Equal(bare.Id.ToString("D"), second.BasicProperties.MessageId);
        Assert.False(second.BasicProperties.Headers?.ContainsKey("traceparent") ?? false);
        Assert.Null(second.BasicProperties.CorrelationId);
        Assert.Equal(time.AddSeconds(5).ToUnixTimeSeconds(), second.BasicProperties.Timestamp.UnixTime);
    }

    [Fact]
    public async Task RoutingKeyForType_IsResolvedOncePerType_AndNullFallsBackToTheDefault()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var fallback = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var routed = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
        {
            RoutingKey = fallback.QueueName,
            RoutingKeyForType = typeId =>
            {
                calls.AddOrUpdate(typeId, 1, static (_, count) => count + 1);
                return typeId == 7 ? routed.QueueName : null;
            },
        });
        OutboxStoredMessage Message(int typeId) => new(OutboxMessageIds.New(), typeId, new byte[] { (byte)typeId }, 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None);

        for (var i = 0; i < 3; i++)
        {
            await publisher.PublishAsync(Message(7));
            await publisher.PublishAsync(Message(8));
        }

        Assert.Equal(new Dictionary<int, int> { [7] = 1, [8] = 1 }, calls.OrderBy(pair => pair.Key).ToDictionary());
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(new byte[] { 7 }, (await reader.BasicGetAsync(routed.QueueName, autoAck: true))!.Body.ToArray());
            Assert.Equal(new byte[] { 8 }, (await reader.BasicGetAsync(fallback.QueueName, autoAck: true))!.Body.ToArray());
        }
        Assert.Null(await reader.BasicGetAsync(routed.QueueName, autoAck: true));
        Assert.Null(await reader.BasicGetAsync(fallback.QueueName, autoAck: true));
    }

    [Fact]
    public async Task ExplicitContentType_OverridesSerializerMetadata()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var serializer = new MemoryPackOutboxSerializer();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, Serializer = serializer, ContentType = "application/vnd.example.event" });
        var payload = new ProductAddedEvent { Id = 1, Name = "explicit", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() };
        var bytes = serializer.Serialize(payload).Content;
        await publisher.PublishAsync(new OutboxStoredMessage(payload.OutboxMessageId, 1, bytes, 0, serializer.Format, OutboxContentEncoding.None));
        var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
        Assert.NotNull(delivered);
        Assert.Equal("application/vnd.example.event", delivered.BasicProperties.ContentType);
        Assert.Equal(bytes, delivered.Body.ToArray());
    }

    [Fact]
    public async Task ConfirmedConcurrentPublishes_PreserveBodyAndPersistentIdentity()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 4, ContentType = "application/octet-stream" });
        var ids = Enumerable.Range(0, 24).Select(_ => Guid.NewGuid()).ToArray();
        await Task.WhenAll(ids.Select(async id =>
        {
            var payload = new byte[51200];
            id.TryWriteBytes(payload);
            payload[^1] = 77;
            using var batch = OutboxMessageBatch.CopyFrom(new[] { new OutboxStoredMessage(id, 1, payload, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None) });
            await publisher.PublishAsync(batch[0]);
        }));
        var received = new HashSet<Guid>();
        for (var i = 0; i < ids.Length; i++)
        {
            var message = await reader.BasicGetAsync(queue.QueueName, autoAck: false);
            Assert.NotNull(message);
            Assert.True(message.BasicProperties.Persistent);
            Assert.Equal("application/octet-stream", message.BasicProperties.ContentType);
            var id = Guid.Parse(message.BasicProperties.MessageId!);
            Assert.Equal(id, new Guid(message.Body.Span[..16]));
            Assert.Equal(77, message.Body.Span[^1]);
            Assert.True(received.Add(id));
            await reader.BasicAckAsync(message.DeliveryTag, multiple: false);
        }
        Assert.Equal(ids.Order(), received.Order());
    }

    [Fact]
    public async Task MandatoryUnroutableMessage_IsTheMessagesFailure()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = $"missing-{Guid.NewGuid():N}" });
        var failure = await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1, 2 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None));
        Assert.Equal(OutboxPublishStatus.Failed, failure.Status);
        Assert.Contains(typeof(PublishReturnException).FullName!, failure.Error);
    }

    [Fact]
    public async Task BrokerClosedChannel_IsRecreatedAfterExchangeIsDeclared()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var exchange = $"outbox-recovery-{Guid.NewGuid():N}";
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "message", ChannelCount = 1 });
        var message = new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 7, 9 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
        var failure = await publisher.PublishAsync(message);
        Assert.Equal(OutboxPublishStatus.Outage, failure.Status);
        Assert.Contains("404", failure.Error);

        await reader.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: false, autoDelete: false);
        try
        {
            await reader.QueueBindAsync(queue.QueueName, exchange, "message");
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(message)).Status);
            var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
            Assert.NotNull(delivered);
            Assert.Equal(message.Id.ToString("D"), delivered.BasicProperties.MessageId);
            Assert.Equal(new byte[] { 7, 9 }, delivered.Body.ToArray());
            Assert.Null(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
        }
        finally { await reader.ExchangeDeleteAsync(exchange); }
    }

    [Fact]
    public async Task MoreConcurrentPublishesThanChannels_AreAllConfirmedInFlightTogether()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var counting = CountingConnection.Wrap(connection);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(counting,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        var ids = Enumerable.Range(0, 256).Select(_ => Guid.NewGuid()).ToArray();
        // When a publish returns, everything written but not yet returned awaits a confirm. One confirm per round trip keeps this at 1.
        var returned = 0;
        var maxUnconfirmed = 0;
        await Task.WhenAll(ids.Select(async id =>
        {
            await publisher.PublishAsync(new OutboxStoredMessage(id, 1, id.ToByteArray(), 0, OutboxContentFormat.Raw, OutboxContentEncoding.None));
            var unconfirmed = CountingConnection.Written(counting) - Interlocked.Increment(ref returned) + 1;
            for (var max = Volatile.Read(ref maxUnconfirmed); unconfirmed > max; max = Volatile.Read(ref maxUnconfirmed))
                if (Interlocked.CompareExchange(ref maxUnconfirmed, unconfirmed, max) == max) break;
        }));
        Assert.True(maxUnconfirmed > 1, "confirmations on one channel were not in flight together");
        var received = new List<Guid>();
        while (await reader.BasicGetAsync(queue.QueueName, autoAck: true) is { } message)
        {
            Assert.Equal(Guid.Parse(message.BasicProperties.MessageId!), new Guid(message.Body.Span));
            received.Add(new Guid(message.Body.Span));
        }
        Assert.Equal(ids.Order(), received.Order());
    }

    [Fact]
    public async Task BrokerNack_FaultsOnlyTheRejectedPublish_AndTheChannelKeepsConfirming()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        // A full queue that rejects publishes makes the broker nack instead of dropping.
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true,
            arguments: new Dictionary<string, object?> { ["x-max-length"] = 1, ["x-overflow"] = "reject-publish" });
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        OutboxStoredMessage Message() => new(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);
        var rejected = await publisher.PublishAsync(Message());
        Assert.Equal(OutboxPublishStatus.Failed, rejected.Status);
        Assert.Contains(typeof(RabbitMQ.Client.Exceptions.PublishException).FullName!, rejected.Error);

        Assert.NotNull(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);
    }

    [Fact]
    public async Task RecoveredConnection_PublishesAgainOnEveryChannel()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var connection = await new ConnectionFactory
            {
                Uri = new Uri(broker.GetConnectionString()), NetworkRecoveryInterval = TimeSpan.FromMilliseconds(200)
            }.CreateConnectionAsync();
            connection.RecoverySucceededAsync += (_, _) => { recovered.TrySetResult(); return Task.CompletedTask; };
            var setup = await connection.CreateChannelAsync();
            var queue = await setup.QueueDeclareAsync($"outbox-recovery-{Guid.NewGuid():N}", durable: true, exclusive: false, autoDelete: false);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 2 });
            for (var i = 0; i < 2; i++) // uses both channels before the drop
                Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);

            // The broker closes the connection; the client recovers it and reopens the same channel objects, whose publish
            // sequence numbers start again.
            Assert.Equal(0L, (await broker.ExecAsync(["rabbitmqctl", "close_all_connections", "recovery test"])).ExitCode);
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            for (var i = 0; i < 4; i++)
                Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Message())).Status);
        }
        finally
        {
            await broker.DisposeAsync();
        }

        static OutboxStoredMessage Message() => new(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
    }

    [Fact]
    public async Task BlockedConnection_IsAnOutageAtOnce_AndPublishesAgainWhenUnblocked()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            connection.ConnectionBlockedAsync += (_, _) => { blocked.TrySetResult(); return Task.CompletedTask; };
            await using var setup = await connection.CreateChannelAsync();
            var queue = await setup.QueueDeclareAsync($"outbox-blocked-{Guid.NewGuid():N}", durable: true, exclusive: false, autoDelete: false);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 2 });

            Assert.Equal(0L, (await broker.ExecAsync(["rabbitmqctl", "set_vm_memory_high_watermark", "0"])).ExitCode);
            // The broker sends its notice only once a publish arrives; such a publish waits until the deadline and is then the
            // same outage, so a due row in flight when the alarm starts is not charged.
            using (var noticed = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                Task<OutboxPublishResult> inFlight;
                do
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(noticed.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(5));
                    inFlight = publisher.PublishAsync(Message(), attempt.Token).AsTask();
                    await inFlight.ContinueWith(static _ => { }, TaskScheduler.Default);
                    noticed.Token.ThrowIfCancellationRequested();
                }
                while (!blocked.Task.IsCompleted);
                Assert.Equal(OutboxPublishStatus.Outage, (await inFlight).Status);
            }

            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
            {
                var single = await publisher.PublishAsync(Message(), limit.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
                var alone = await publisher.PublishAloneAsync(Message(), limit.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
                var results = new OutboxPublishResult[2];
                await publisher.PublishBatchAsync([Message(), Message()], results, 2, limit.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
                foreach (var result in results.Prepend(alone).Prepend(single))
                {
                    Assert.Equal(OutboxPublishStatus.Outage, result.Status);
                    Assert.StartsWith("RabbitMQ blocks publishing on this connection: ", result.Error, StringComparison.Ordinal);
                }
            }
            Assert.True(connection.IsOpen);

            Assert.Equal(0L, (await broker.ExecAsync(["rabbitmqctl", "set_vm_memory_high_watermark", "0.6"])).ExitCode);
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                OutboxPublishResult published;
                do
                {
                    published = await publisher.PublishAsync(Message(), limit.Token);
                    if (published.Status != OutboxPublishStatus.Published) await Task.Delay(100, limit.Token);
                }
                while (published.Status != OutboxPublishStatus.Published);
            }
            Assert.True(connection.IsOpen);
        }
        finally
        {
            await broker.DisposeAsync();
        }

        static OutboxStoredMessage Message() => new(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);
    }

    [Fact]
    public async Task ReplacedChannels_DoNotAccumulateOnARecoveringConnection()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        var recorded = (System.Collections.ICollection)(connection.GetType().GetField("_channels", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RabbitMQ.Client no longer has AutorecoveringConnection._channels; update this test.")).GetValue(connection)!;
        var exchange = $"outbox-leak-{Guid.NewGuid():N}";
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "message", ChannelCount = 1 });
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(OutboxPublishStatus.Outage,
                (await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None))).Status);
        }

        Assert.Single(recorded);
    }

    [Fact]
    public async Task OversizedMessage_InterruptsItsChannelAndOneReplacementServesEveryCaller()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var counting = CountingConnection.Wrap(connection);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(counting,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        Assert.Equal(1, CountingConnection.Created(counting));

        Assert.Equal(OutboxPublishStatus.Interrupted,
            (await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[OversizedBytes], 0, OutboxContentFormat.Raw, OutboxContentEncoding.None))).Status);

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ =>
            publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).AsTask()));
        Assert.All(results, result => Assert.Equal(OutboxPublishStatus.Published, result.Status));
        Assert.Equal(2, CountingConnection.Created(counting));
        Assert.Equal(64u, (await reader.QueueDeclarePassiveAsync(queue.QueueName)).MessageCount);
    }

    [Fact]
    public async Task ClosedChannelSiblings_AreInterruptedNotRejected()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
        var publishes = Enumerable.Range(0, 200).Select(i => publisher.PublishAsync(new OutboxStoredMessage(
            Guid.NewGuid(), 1, i == 100 ? new byte[OversizedBytes] : new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).AsTask()).ToArray();
        var results = await Task.WhenAll(publishes);
        Assert.Contains(results, result => result.Status != OutboxPublishStatus.Published);
        Assert.All(results, result => Assert.True(result.Status is OutboxPublishStatus.Published or OutboxPublishStatus.Interrupted, result.ToString()));
    }

    [Fact]
    public async Task DisposeDuringConcurrentPublishes_WaitsForThemAndThenRejectsNewOnes()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
            new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 2 });
        var publishes = Enumerable.Range(0, 128).Select(_ =>
            publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).AsTask()).ToArray();
        await publisher.DisposeAsync();
        Assert.All(publishes, publish => Assert.Equal(OutboxPublishStatus.Published, publish.Result.Status));
        Assert.Equal(128u, (await reader.QueueDeclarePassiveAsync(queue.QueueName)).MessageCount);
        var late = await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None));
        Assert.Equal(OutboxPublishStatus.Outage, late.Status);
        Assert.True(connection.IsOpen);
    }

    [Fact]
    public async Task PreCanceledPublish_SendsNothingAndDisposalPreservesCallerConnection()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
        await using var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName });
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 9 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None), canceled.Token));
        await publisher.DisposeAsync();
        await publisher.DisposeAsync();
        Assert.True(connection.IsOpen);
        Assert.Null(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
    }
}

/// <summary>Counts channels created through a real connection and how many publishes overlap on them.</summary>
public class CountingConnection : DispatchProxy
{
    private IConnection _inner = null!;
    private int _created;
    private int _written;
    public static IConnection Wrap(IConnection inner)
    {
        var proxy = Create<IConnection, CountingConnection>();
        ((CountingConnection)(object)proxy)._inner = inner;
        return proxy;
    }
    public static int Created(IConnection proxy) => Volatile.Read(ref ((CountingConnection)(object)proxy)._created);
    /// <summary>Sends whose frames the channel has accepted, whether or not the broker has confirmed them yet.</summary>
    public static int Written(IConnection proxy) => Volatile.Read(ref ((CountingConnection)(object)proxy)._written);
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        try
        {
            var result = method!.Invoke(_inner, args);
            if (method.Name != nameof(IConnection.CreateChannelAsync)) return result;
            Interlocked.Increment(ref _created);
            return CreateAsync((Task<IChannel>)result!);
        }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }
    private async Task<IChannel> CreateAsync(Task<IChannel> creating)
    {
        var channel = DispatchProxy.Create<IChannel, CountingChannel>();
        ((CountingChannel)(object)channel).Attach(await creating, this);
        return channel;
    }
    internal async ValueTask Track(ValueTask publishing)
    {
        await publishing;
        Interlocked.Increment(ref _written);
    }
}

public class CountingChannel : DispatchProxy
{
    private IChannel _inner = null!;
    private CountingConnection _owner = null!;
    internal void Attach(IChannel inner, CountingConnection owner) { _inner = inner; _owner = owner; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        try
        {
            var result = method!.Invoke(_inner, args);
            return method.Name == nameof(IChannel.BasicPublishAsync) ? _owner.Track((ValueTask)result!) : result;
        }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }
}

/// <summary>Holds every send of an oversized body until opened, and reports when one is held.</summary>
public sealed class OversizedGate
{
    private TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Held => _held.Task;
    public void Close()
    {
        _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public void Open() => _open.TrySetResult();
    internal async ValueTask PassAsync(Func<ValueTask> send)
    {
        _held.TrySetResult();
        await _open.Task;
        await send();
    }
}

/// <summary>A real connection whose channels pass oversized sends through an <see cref="OversizedGate"/>.</summary>
public class GatedConnection : DispatchProxy
{
    private IConnection _inner = null!;
    private OversizedGate _gate = null!;
    public static IConnection Wrap(IConnection inner, OversizedGate gate)
    {
        var proxy = Create<IConnection, GatedConnection>();
        ((GatedConnection)(object)proxy)._inner = inner;
        ((GatedConnection)(object)proxy)._gate = gate;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        try
        {
            var result = method!.Invoke(_inner, args);
            return method.Name == nameof(IConnection.CreateChannelAsync) ? CreateAsync((Task<IChannel>)result!) : result;
        }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }
    private async Task<IChannel> CreateAsync(Task<IChannel> creating)
    {
        var channel = DispatchProxy.Create<IChannel, GatedChannel>();
        ((GatedChannel)(object)channel).Attach(await creating, _gate);
        return channel;
    }
}

public class GatedChannel : DispatchProxy
{
    private IChannel _inner = null!;
    private OversizedGate _gate = null!;
    internal void Attach(IChannel inner, OversizedGate gate) { _inner = inner; _gate = gate; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == nameof(IChannel.BasicPublishAsync)
            && args![Array.FindIndex(method.GetParameters(), static p => p.Name == "body")] is ReadOnlyMemory<byte> { Length: >= 1024 * 1024 })
        {
            return _gate.PassAsync(() => (ValueTask)Call(method, args)!);
        }

        return Call(method, args);
    }
    private object? Call(MethodInfo method, object?[]? args)
    {
        try { return method.Invoke(_inner, args); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }
}

public sealed class SharedChannelDispatchTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private const int OversizedBytes = 17 * 1024 * 1024;

    // What this suite passes to the shared seeding and dispatcher: ids a second apart, 30 seconds to publish a batch.
    private static readonly TimeSpan IdSpacing = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(30);

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, int parallelism) =>
        Dispatcher(store, publisher, PublishTimeout, options => options.PublishParallelism = parallelism);

    [Fact]
    public async Task OversizedRowOnASharedChannel_SpendsOnlyItsOwnRetry()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
            var contents = Enumerable.Range(0, 50).Select(i => i == 10 ? new byte[OversizedBytes] : new[] { (byte)i }).ToArray();
            await SeedAsync(IdSpacing, contents);
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

            var result = await Dispatcher(store, publisher, parallelism: 16).DispatchAsync();

            Assert.Equal(49, result.Acknowledged);
            Assert.Equal(1, result.Retried);
            await using var db = TestDbContextFactory.CreateDbContext();
            var rows = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
            Assert.Equal(Enumerable.Range(0, 50).Select(i => i == 10 ? 1 : 0), rows.Select(m => m.RetryCount));
            var delivered = new HashSet<string>();
            while (await reader.BasicGetAsync(queue.QueueName, autoAck: true) is { } message) delivered.Add(message.BasicProperties.MessageId!);
            Assert.Equal(rows.Where(m => m.ProcessedOnUtc is not null).Select(m => m.Id.ToString("D")).Order(), delivered.Order());
        }
        finally { await broker.DisposeAsync(); }
    }

    /// <summary>
    /// Batch A republishes its message alone while batch B's oversized send, which closes the shared channel, is still in
    /// flight. The publisher holds A's retry back until B's send has finished, so A is never charged for B's failure. Each
    /// round would give a wrongly charged row another retry, up to the whole budget. Without the hold, A's retry queues
    /// behind B's send on the one channel and is interrupted by it, so the retry-count check below is what proves it.
    /// </summary>
    [Fact]
    public async Task IsolatedRetry_IsNotChargedWhenAnotherBatchClosesTheSharedChannel()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
            var gate = new OversizedGate();
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(GatedConnection.Wrap(connection, gate),
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
            // B's oversized row is older, so B's batch of one reads it and A's batch skips it and reads the healthy row.
            await SeedAsync(IdSpacing, new byte[OversizedBytes], new byte[] { 1 });
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var storeA = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
            using var storeB = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
            var options = Options.Create(new OutboxOptions
            {
                BatchSize = 1, PublishParallelism = 1, PublishBatchTimeout = TimeSpan.FromSeconds(30),
                RetryIntervals = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero]
            });
            var retryingA = new RetriesWhileOtherBatchSends(publisher, gate);
            var dispatcherA = new OutboxDispatcher(storeA, retryingA, options, NullLogger<OutboxDispatcher>.Instance);
            var dispatcherB = new OutboxDispatcher(storeB, publisher, options, NullLogger<OutboxDispatcher>.Instance);

            for (var round = 0; round < options.Value.RetryIntervals.Length; round++)
            {
                gate.Close();
                var b = dispatcherB.DispatchAsync().AsTask();
                await gate.Held.WaitAsync(TimeSpan.FromSeconds(10));
                var a = await dispatcherA.DispatchAsync();
                // B's message fails alone too, so it is charged.
                Assert.Equal(1, (await b).Retried);
                if (a.Acknowledged == 1) break;
            }

            await using var db = TestDbContextFactory.CreateDbContext();
            var healthy = (await db.OutboxMessages.OrderBy(m => m.Id)
                .Select(m => new { m.ProcessedOnUtc, m.RetryCount, m.FailedPermanentlyOnUtc }).ToListAsync())[1];
            Assert.NotNull(healthy.ProcessedOnUtc);
            Assert.Equal(0, healthy.RetryCount);
            Assert.Null(healthy.FailedPermanentlyOnUtc);
            var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
            Assert.NotNull(delivered);
            Assert.Equal(new byte[] { 1 }, delivered.Body.ToArray());
        }
        finally { await broker.DisposeAsync(); }
    }

    /// <summary>
    /// Batch A. Its first send stands for one that B's oversized message interrupted on the shared channel. Its isolated
    /// retry starts while B's send is held, and only then lets B's send go.
    /// </summary>
    private sealed class RetriesWhileOtherBatchSends(IOutboxPublisher inner, OversizedGate gate) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            new(OutboxPublishResult.Interrupted("The channel was closed by another batch."));

        public async ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var retry = inner.PublishAloneAsync(message, ct);
            gate.Open();
            return await retry;
        }
    }

    /// <summary>A send held back behind an isolated retry until its deadline was never sent, so it reports that, not an outage.</summary>
    [Fact]
    public async Task SendHeldBackUntilTheDeadline_ReportsNotSent()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
            var gate = new OversizedGate();
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(GatedConnection.Wrap(connection, gate),
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 1 });
            gate.Close();
            var oversized = publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[OversizedBytes], 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).AsTask();
            await gate.Held.WaitAsync(TimeSpan.FromSeconds(10));
            var alone = publisher.PublishAloneAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).AsTask();

            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            Assert.Equal(OutboxPublishStatus.NotSent,
                (await publisher.PublishAsync(new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { 2 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None), deadline.Token)).Status);

            gate.Open();
            Assert.Equal(OutboxPublishStatus.Interrupted, (await oversized).Status);
            Assert.Equal(OutboxPublishStatus.Published, (await alone).Status);
            var delivered = await reader.BasicGetAsync(queue.QueueName, autoAck: true);
            Assert.Equal(new byte[] { 1 }, delivered!.Body.ToArray());
            Assert.Null(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
        }
        finally { await broker.DisposeAsync(); }
    }

    [Fact]
    public async Task ExchangeDeletedMidBatch_SpendsNoRetriesEvenAfterEarlierConfirms()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            await using var admin = await connection.CreateChannelAsync();
            var queue = await admin.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
            var exchange = $"outbox-deleted-{Guid.NewGuid():N}";
            await admin.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: false, autoDelete: false);
            await admin.QueueBindAsync(queue.QueueName, exchange, "message");
            await using var real = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "message", ChannelCount = 1 });
            await SeedAsync(IdSpacing, Enumerable.Range(0, 20).Select(i => new[] { (byte)i }).ToArray());
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

            var result = await Dispatcher(store, new DeleteExchangeAfterFirstPublish(real, admin, exchange), parallelism: 1).DispatchAsync();

            Assert.Equal(1, result.Acknowledged);
            Assert.Equal(0, result.Retried);
            Assert.Equal(19, result.Released);
            Assert.True(result.PublisherUnavailable);
            await using var db = TestDbContextFactory.CreateDbContext();
            Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Equal(0, m.RetryCount));
        }
        finally { await broker.DisposeAsync(); }
    }

    private sealed class DeleteExchangeAfterFirstPublish(IOutboxPublisher inner, IChannel admin, string exchange) : IOutboxPublisher
    {
        private int _calls;
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var result = await inner.PublishAsync(message, ct);
            if (Interlocked.Increment(ref _calls) == 1) await admin.ExchangeDeleteAsync(exchange, cancellationToken: ct);
            return result;
        }
    }

    [Fact]
    public async Task ConnectionClosedMidBatch_SpendsNoRetriesEvenAfterEarlierConfirms()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            await using (var admin = await connection.CreateChannelAsync())
                await admin.QueueDeclareAsync("outbox-connection-closed", durable: true, exclusive: false, autoDelete: false);
            await using var real = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = "outbox-connection-closed", ChannelCount = 1 });
            await SeedAsync(IdSpacing, Enumerable.Range(0, 20).Select(i => new[] { (byte)i }).ToArray());
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

            var result = await Dispatcher(store, new CloseConnectionAfterFirstPublish(real, connection), parallelism: 1).DispatchAsync();

            Assert.Equal(1, result.Acknowledged);
            Assert.Equal(0, result.Retried);
            Assert.Equal(19, result.Released);
            Assert.True(result.PublisherUnavailable);
            await using var db = TestDbContextFactory.CreateDbContext();
            Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Equal(0, m.RetryCount));
        }
        finally { await broker.DisposeAsync(); }
    }

    private sealed class CloseConnectionAfterFirstPublish(IOutboxPublisher inner, IConnection connection) : IOutboxPublisher
    {
        private int _calls;
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var result = await inner.PublishAsync(message, ct);
            if (Interlocked.Increment(ref _calls) == 1) await connection.CloseAsync(ct);
            return result;
        }
    }

    [Fact]
    public async Task MissingBinding_EveryReturnedMessageIsCharged_AndNothingPauses()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
            await using var unbound = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = $"unbound-{Guid.NewGuid():N}", ChannelCount = 2 });
            await using var bound = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName, ChannelCount = 2 });
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };

            await SeedAsync(IdSpacing, Enumerable.Range(0, 20).Select(i => new[] { (byte)i }).ToArray());
            // The broker answered for each message, so each is charged (W7).
            var charged = await Dispatcher(store, unbound, parallelism: 8).DispatchAsync();
            Assert.False(charged.PublisherUnavailable);
            Assert.Equal(20, charged.Retried);
            Assert.Equal(0, charged.Released);
            await using (var db = TestDbContextFactory.CreateDbContext())
                Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Equal(1, m.RetryCount));

            await SeedAsync(IdSpacing, Enumerable.Range(0, 20).Select(i => new[] { (byte)i }).ToArray());
            var mixed = await Dispatcher(store, new ReturnOnlyThird(bound, unbound), parallelism: 8).DispatchAsync();
            Assert.False(mixed.PublisherUnavailable);
            Assert.Equal(19, mixed.Acknowledged);
            Assert.Equal(1, mixed.Retried);
        }
        finally { await broker.DisposeAsync(); }
    }

    /// <summary>A returned message is its own failure (W7), with one fixed routing key and with a routing key per type.</summary>
    [Fact]
    public async Task Return_IsFailed_WithAFixedRoutingKeyAndWithRoutingKeyForType()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            await using var connection = await new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) }.CreateConnectionAsync();
            var unbound = $"unbound-{Guid.NewGuid():N}";
            await using var fixedKey = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = unbound, ChannelCount = 2 });
            await using var perType = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { RoutingKey = unbound, RoutingKeyForType = static _ => null, ChannelCount = 2 });
            static OutboxStoredMessage Message() => new(OutboxMessageIds.New(), 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

            var one = await fixedKey.PublishAsync(Message());
            var several = await perType.PublishAsync(Message());
            var results = new OutboxPublishResult[2];
            await perType.PublishBatchAsync([Message(), Message()], results, maxInFlight: 2);

            Assert.All(results.Append(several).Append(one), result => Assert.Equal((OutboxPublishStatus.Failed, false), (result.Status, result.DestinationMissing)));
            // The stored text names the routing key without a binding.
            Assert.Contains($"routing key '{unbound}'", several.Error, StringComparison.Ordinal);
        }
        finally { await broker.DisposeAsync(); }
    }

    private sealed class ReturnOnlyThird(IOutboxPublisher bound, IOutboxPublisher unbound) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            (message.Content.Span[0] == 3 ? unbound : bound).PublishAsync(message, ct);
    }

    [Fact]
    public async Task MissingExchange_PausesWithoutSpendingRetriesAndResumesOnceDeclared()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        try
        {
            var factory = new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) };
            await using var connection = await factory.CreateConnectionAsync();
            // Its own connection: a publish already on the wire when the broker closes a channel for the missing exchange
            // reaches a closed channel, and the broker answers that with 504 and closes the publisher's whole connection.
            await using var admin = await factory.CreateConnectionAsync();
            await using var reader = await admin.CreateChannelAsync();
            var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
            var exchange = $"outbox-missing-{Guid.NewGuid():N}";
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { Exchange = exchange, RoutingKey = "message", ChannelCount = 2 });
            await SeedAsync(IdSpacing, Enumerable.Range(0, 20).Select(i => new[] { (byte)i }).ToArray());
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
            var dispatcher = Dispatcher(store, publisher, parallelism: 8);

            var paused = await dispatcher.DispatchAsync();
            Assert.True(paused.PublisherUnavailable);
            Assert.Equal(0, paused.Retried);
            Assert.Equal(20, paused.Released);

            await reader.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: false, autoDelete: true);
            await reader.QueueBindAsync(queue.QueueName, exchange, "message");
            // After such a 504 the connection recovers on its own interval, and until then each dispatch is an outage that
            // releases its rows without charging them.
            var acknowledged = 0;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (acknowledged < 20)
            {
                var resumed = await dispatcher.DispatchAsync(deadline.Token);
                acknowledged += resumed.Acknowledged;
                if (resumed.Acknowledged == 0) await Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token);
            }
            Assert.Equal(20, acknowledged);
            await using var db = TestDbContextFactory.CreateDbContext();
            Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Equal(0, m.RetryCount));
        }
        finally { await broker.DisposeAsync(); }
    }
}

public sealed class BrokerOutageTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    [Fact]
    public async Task StoppedBroker_BothPublishersReportAnOutageAndSpendNoRetries()
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
        await broker.StartAsync();
        var uri = new Uri(broker.GetConnectionString());
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            cfg.Host(uri);
            cfg.ReceiveEndpoint("outage-arrival", e => e.Handler<ProductAddedEvent>(_ => { arrived.TrySetResult(); return Task.CompletedTask; }));
        });
        await bus.StartAsync();
        await using var connection = await new ConnectionFactory { Uri = uri }.CreateConnectionAsync();
        var reader = await connection.CreateChannelAsync();
        var queue = await reader.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true);
        await using var direct = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { RoutingKey = queue.QueueName });
        try
        {
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current, Completion = OutboxCompletion.MarkProcessed };
            var serializer = new SystemTextJsonOutboxSerializer(TestDataFactory.OutboxJsonSerializerOptions);
            var publishers = new IOutboxPublisher[] { direct, new MassTransitOutboxPublisher(bus, serializer) };
            OutboxDispatcher Dispatcher(IOutboxPublisher publisher) => new(store, publisher, Options.Create(new OutboxOptions
            {
                PublishBatchTimeout = TimeSpan.FromSeconds(2), RetryIntervals = [TimeSpan.Zero]
            }), NullLogger<OutboxDispatcher>.Instance);

            // While the broker runs, both publishers deliver over the real transport.
            foreach (var publisher in publishers)
            {
                await SeedAsync();
                Assert.Equal(1, (await Dispatcher(publisher).DispatchAsync()).Acknowledged);
            }
            Assert.NotNull(await reader.BasicGetAsync(queue.QueueName, autoAck: true));
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await reader.DisposeAsync();

            await broker.StopAsync();
            foreach (var publisher in publishers)
            {
                await SeedAsync();
                var result = await Dispatcher(publisher).DispatchAsync();
                Assert.True(result.PublisherUnavailable, publisher.GetType().Name);
                Assert.Equal(0, result.Retried);
                await using var db = TestDbContextFactory.CreateDbContext();
                var row = await db.OutboxMessages.SingleAsync();
                Assert.Equal(0, row.RetryCount);
                Assert.Null(row.FailedPermanentlyOnUtc);
            }
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await bus.StopAsync(stop.Token); } catch (OperationCanceledException) { }
            await broker.DisposeAsync();
        }
    }

    private async Task SeedAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate);
        db.OutboxMessages.Add(new OutboxMessageEntity
        {
            Id = OutboxMessageIds.New(), TypeId = 1, ContentFormat = OutboxContentFormat.Json, ContentEncoding = OutboxContentEncoding.None,
            Content = JsonSerializer.SerializeToUtf8Bytes(new ProductAddedEvent
            {
                Id = 1, Name = "outage", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New()
            }, TestDataFactory.OutboxJsonSerializerOptions)
        });
        await db.SaveChangesAsync();
    }
}
