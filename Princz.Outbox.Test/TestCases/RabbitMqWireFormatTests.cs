using System.Text;
using Princz.Outbox.Test.RabbitWireContracts;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMq;
using Xunit;
using static Princz.Outbox.Test.TestUtils.TestBatches;

namespace Princz.Outbox.Test.RabbitWireContracts
{
    // Types of their own, with ids of their own: MessageTypeHelper is process-wide, and a registry freezes on first use.
    public sealed record WireQueued(Guid OrderId, decimal Amount);
    public sealed record WireRawJson(Guid OrderId);
    public sealed record WireEnveloped(Guid OrderId);
    public sealed record WireLate(Guid OrderId);
    public sealed record WireKafkaOnly(Guid OrderId);
    public sealed record WireAllocation(Guid OrderId);
    public sealed record WireAllocationEnveloped(Guid OrderId);
    public sealed record WireProbed(Guid OrderId);
    [Message("tests.named.v1")] public sealed record WireNamed(Guid OrderId);
    [Message("tests.named.v1")] public sealed record WireSameName(Guid OrderId);
    [Message("tests.registered.v1")] public sealed record WireNamedWithId(Guid OrderId);
    [Message("tests.registered.v1")] public sealed record WireNamedTwice(Guid OrderId);
}

namespace Princz.Outbox.Test.TestCases
{
    /// <summary>The AMQP 0.9.1 publisher with wire formats (interop design, sections 5 and 6), checked at wire level.</summary>
    public sealed class RabbitMqWireFormatTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
    {
        private const int QueuedId = 9721, RawJsonId = 9722, EnvelopedId = 9723, LateId = 9724, KafkaOnlyId = 9725, PlainId = 9726;
        private const int ProbedId = 9727, NamedWithIdId = 9728, NamedId = 2110914852;
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        static RabbitMqWireFormatTests()
        {
            MessageTypeHelper.Add(QueuedId, typeof(WireQueued));
            MessageTypeHelper.Add(RawJsonId, typeof(WireRawJson));
            MessageTypeHelper.Add(EnvelopedId, typeof(WireEnveloped));
            MessageTypeHelper.Add(KafkaOnlyId, typeof(WireKafkaOnly));
            MessageTypeHelper.Add(ProbedId, typeof(WireProbed));
            MessageTypeHelper.Add(PlainId, typeof(RabbitMqWireFormatTests));
            // LateId is registered by the test that needs it unknown first.
        }

        private static OutboxStoredMessage Json(int typeId, string json = """{"orderId":"8d2b5f8e-0000-0000-0000-000000000001","amount":12.5}""",
            Guid? correlationId = null, string? traceParent = null) =>
            new(OutboxMessageIds.New(),typeId, Encoding.UTF8.GetBytes(json), 0, OutboxContentFormat.Json, OutboxContentEncoding.None,
                traceParent is null ? default : Encoding.UTF8.GetBytes(traceParent), correlationId);

        private static async Task<string> QueueAsync(RabbitMQ.Client.IChannel channel) =>
            (await channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;

        // The name decides, so the class can be renamed. The id is stored in every row: this number must never change.
        [Fact]
        public async Task MessageAttribute_NamesTheExchangeAndTheType()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            await reader.ExchangeDeclareAsync("tests.named.v1", "fanout", durable: false, autoDelete: true);
            await reader.QueueBindAsync(queue, "tests.named.v1", "");
            var formats = new OutboxWireFormats().Named(typeof(WireNamed));
            Assert.Equal(NamedId, MessageTypeHelper.GetIdFromType<WireNamed>());
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { WireFormats = formats });
            var message = Json(NamedId, traceParent: "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");

            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(message)).Status);

            var got = await RabbitMqPublisherFixture.GetAsync(reader, queue, Patience);
            Assert.Equal("tests.named.v1", got.BasicProperties.Type);
            Assert.Equal("tests.named.v1", got.Exchange);
            Assert.Equal(message.Id.ToString(), got.BasicProperties.MessageId);
            Assert.Equal("application/json", got.BasicProperties.ContentType);
            Assert.True(got.BasicProperties.Headers!.ContainsKey("traceparent"));
            Assert.Equal(message.Content.ToArray(), got.Body.ToArray());
        }

        [Fact]
        public void MessageAttribute_IsRequired_IsUsedOnce_AndLeavesARegisteredId()
        {
            Assert.Contains("[Message(", Assert.Throws<InvalidOperationException>(() => new OutboxWireFormats().Named(typeof(WireQueued))).Message);
            new OutboxWireFormats().Named(typeof(WireNamed));
            Assert.Contains(nameof(WireSameName), Assert.Throws<InvalidOperationException>(() => new OutboxWireFormats().Named(typeof(WireSameName))).Message);
            MessageTypeHelper.Add(NamedWithIdId, typeof(WireNamedWithId));
            new OutboxWireFormats().Named(typeof(WireNamedWithId));
            Assert.Equal(NamedWithIdId, MessageTypeHelper.GetIdFromType<WireNamedWithId>());
            foreach (var name in new[] { "", " a", "a ", new string('a', 128), "a\0b", "amq.orders", "a\ud800" })
                Assert.ThrowsAny<ArgumentException>(() => new MessageAttribute(name));
        }

        [Fact]
        public void MessageAttribute_NamesOneType_AlsoWithIds_AndMixesWithNoOtherFormat()
        {
            MessageTypeHelper.Add(9729, typeof(WireNamedTwice));
            MessageTypeHelper.Add(NamedWithIdId, typeof(WireNamedWithId));
            Assert.Contains("tests.registered.v1", Assert.Throws<InvalidOperationException>(() =>
                new OutboxWireFormats().Named(typeof(WireNamedWithId)).Named(typeof(WireNamedTwice))).Message);

            foreach (var twice in new Action[]
            {
                () => new OutboxWireFormats().Named(typeof(WireNamedWithId)).Named(typeof(WireNamedWithId)),
                () => new OutboxWireFormats().Named(typeof(WireNamedWithId)).Wolverine<WireNamedWithId>(w => w.SendToQueue("q")),
                () => new OutboxWireFormats().Wolverine<WireNamedWithId>(w => w.SendToQueue("q")).Named(typeof(WireNamedWithId)),
            })
                Assert.Contains("[Message] name", Assert.Throws<ArgumentException>(twice).Message);
        }

        [Fact]
        public async Task CreateAsync_RefusesARegistryWithATypeItCannotSend()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            var formats = new OutboxWireFormats().MassTransit<WireKafkaOnly>(m => m.ToTopic("stock"));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions { WireFormats = formats }));

            Assert.Contains(nameof(WireKafkaOnly), error.Message);
        }

        [Fact]
        public async Task CreateAsync_RefusesANonPositiveMissingExchangeRetryDelay()
        {
            await using var connection = await fixture.ConnectAmqp091Async();

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await RabbitMqOutboxPublisher.CreateAsync(connection,
                new RabbitMqOutboxPublisherOptions { MissingExchangeRetryDelay = TimeSpan.Zero }));
        }

        [Fact]
        public async Task AnUnregisteredTypeId_IsUnknownType_UntilItIsRegistered_OnEveryPath()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                WireFormats = new OutboxWireFormats().Wolverine<WireLate>(w => w.SendToQueue(queue)),
            });
            var results = Unset(2);

            Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(Json(LateId))).Status);
            Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAloneAsync(Json(LateId))).Status);
            await publisher.PublishBatchAsync([Json(LateId), Json(LateId)], results, maxInFlight: 2);
            Assert.All(results, r => Assert.Equal(OutboxPublishStatus.UnknownType, r.Status));
            Assert.Equal(0u, (await reader.QueueDeclarePassiveAsync(queue)).MessageCount);

            MessageTypeHelper.Add(LateId, typeof(WireLate));

            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Json(LateId))).Status);
            Assert.Equal(typeof(WireLate).FullName, (await RabbitMqPublisherFixture.GetAsync(reader, queue, Patience)).BasicProperties.Type);
        }

        [Fact]
        public async Task ARowNotStoredAsJson_IsRejected_AndARowThatIsNoObject_IsRejectedForTheEnvelope_OnEveryPath()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                WireFormats = new OutboxWireFormats()
                    .Wolverine<WireQueued>(w => w.SendToQueue(queue))
                    .MassTransit<WireEnveloped>(m => m.SendToQueue(queue)),
            });
            var binary = Json(QueuedId) with { Format = OutboxContentFormat.MessagePack };
            var array = Json(EnvelopedId, "[1,2]");
            var results = Unset(3);

            Assert.Equal(OutboxPublishStatus.Rejected, (await publisher.PublishAsync(binary)).Status);
            Assert.Equal(OutboxPublishStatus.Rejected, (await publisher.PublishAloneAsync(array)).Status);
            await publisher.PublishBatchAsync([binary, Json(QueuedId), array], results, maxInFlight: 3);

            Assert.Equal([OutboxPublishStatus.Rejected, OutboxPublishStatus.Published, OutboxPublishStatus.Rejected], results.Select(r => r.Status));
            Assert.Contains("Json", results[0].Error);
            Assert.Contains("object", results[2].Error);
            Assert.Equal(1u, (await reader.QueueDeclarePassiveAsync(queue)).MessageCount);
        }

        private const string TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

        private static string? Header(RabbitMQ.Client.BasicGetResult got, string name) =>
            got.BasicProperties.Headers?.TryGetValue(name, out var value) == true && value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : null;

        /// <summary>Sends <paramref name="make"/>'s message once on each path, single, batch and alone, and returns what arrived.</summary>
        private static async Task<List<(OutboxStoredMessage Sent, RabbitMQ.Client.BasicGetResult Got)>> OnEveryPathAsync(
            RabbitMqOutboxPublisher publisher, RabbitMQ.Client.IChannel reader, string queue, Func<OutboxStoredMessage> make)
        {
            var sent = new[] { make(), make(), make() };
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(sent[0])).Status);
            var results = Unset(1);
            await publisher.PublishBatchAsync([sent[1]], results, maxInFlight: 1);
            Assert.Equal(OutboxPublishStatus.Published, results[0].Status);
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(sent[2])).Status);
            var arrived = new List<(OutboxStoredMessage, RabbitMQ.Client.BasicGetResult)>();
            foreach (var message in sent) arrived.Add((message, await RabbitMqPublisherFixture.GetAsync(reader, queue, Patience)));
            return arrived;
        }

        [Fact]
        public async Task WolverineNative_ToAQueue_SendsTheTypeName_JsonAndParentId_AndKeepsTheIds()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            // The publisher's own routing and content type lose to the format's.
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                RoutingKey = "nowhere", ContentType = "text/plain",
                WireFormats = new OutboxWireFormats().Wolverine<WireQueued>(w => w.SendToQueue(queue)),
            });
            var correlation = Guid.NewGuid();

            foreach (var (sent, got) in await OnEveryPathAsync(publisher, reader, queue, () => Json(QueuedId, correlationId: correlation, traceParent: TraceParent)))
            {
                Assert.Equal(typeof(WireQueued).FullName, got.BasicProperties.Type);
                Assert.Equal(OutboxContentTypes.Json, got.BasicProperties.ContentType);
                Assert.Equal(sent.Id.ToString("D"), got.BasicProperties.MessageId);
                Assert.Equal(correlation.ToString("D"), got.BasicProperties.CorrelationId);
                Assert.Equal(TraceParent, Header(got, "parent-id"));
                Assert.Equal(TraceParent, Header(got, "traceparent"));
                Assert.Equal(sent.Content.ToArray(), got.Body.ToArray());
                Assert.True(got.BasicProperties.Persistent);
            }
        }

        [Fact]
        public async Task MassTransitRawJson_ToAnExchange_SendsMtMessageTypeAndActivityId_AndNoActivityHeaderWithoutATrace()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            var exchange = $"wire-raw-{Guid.NewGuid():N}";
            await reader.ExchangeDeclareAsync(exchange, "direct", durable: false, autoDelete: true);
            await reader.QueueBindAsync(queue, exchange, "rk");
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                RoutingKey = "nowhere",
                WireFormats = new OutboxWireFormats().MassTransit<WireRawJson>(m => m.ToExchange(exchange, "rk").RawJson()),
            });

            foreach (var (_, got) in await OnEveryPathAsync(publisher, reader, queue, () => Json(RawJsonId, traceParent: TraceParent)))
            {
                Assert.Equal(OutboxContentTypes.Json, got.BasicProperties.ContentType);
                Assert.Equal("urn:message:Princz.Outbox.Test.RabbitWireContracts:WireRawJson", Header(got, "MT-MessageType"));
                Assert.Equal(TraceParent, Header(got, "MT-Activity-Id"));
                Assert.Equal(RawJsonId.ToString(System.Globalization.CultureInfo.InvariantCulture), got.BasicProperties.Type);
            }
            // A row with no trace and no correlation carries neither: the reused properties keep nothing from the last send.
            foreach (var (_, got) in await OnEveryPathAsync(publisher, reader, queue, () => Json(RawJsonId)))
            {
                Assert.Null(Header(got, "MT-Activity-Id"));
                Assert.Null(got.BasicProperties.CorrelationId);
                Assert.NotNull(Header(got, "MT-MessageType"));
            }
        }

        private static byte[] EnvelopeOf(in OutboxStoredMessage message)
        {
            var envelope = new MassTransitEnvelope(OutboxWireNames.MassTransitUrns(typeof(WireEnveloped)));
            var bytes = new byte[envelope.GetLength(message)];
            envelope.Write(message, bytes);
            return bytes;
        }

        [Fact]
        public async Task MassTransitEnvelope_ToAQueue_SendsTheEnvelopeBytes_ItsContentType_AndActivityId_OnEveryPath()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                WireFormats = new OutboxWireFormats().MassTransit<WireEnveloped>(m => m.SendToQueue(queue)),
            });
            var correlation = Guid.NewGuid();

            foreach (var (sent, got) in await OnEveryPathAsync(publisher, reader, queue, () => Json(EnvelopedId, correlationId: correlation, traceParent: TraceParent)))
            {
                Assert.Equal("application/vnd.masstransit+json", got.BasicProperties.ContentType);
                Assert.Equal(EnvelopeOf(sent), got.Body.ToArray());
                Assert.Equal(sent.Id.ToString("D"), got.BasicProperties.MessageId);
                Assert.Equal(TraceParent, Header(got, "MT-Activity-Id"));
            }
        }

        /// <summary>An envelope lives in its waiter's own buffer until the broker confirms it: a waiter reused early would
        /// overwrite it with another message's bytes. The envelope never takes the row's lease, with zero copy on or off.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MassTransitEnvelopes_UnderConcurrentBatches_ArriveIntact_WithZeroCopyOnOrOff(bool zeroCopy)
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
#pragma warning disable CS0618 // Cover both configurations of the legacy option.
                ZeroCopyBody = zeroCopy, ChannelCount = 2,
#pragma warning restore CS0618
                WireFormats = new OutboxWireFormats().MassTransit<WireEnveloped>(m => m.SendToQueue(queue)),
            });
            var lease = new RetainCounter();
            var batches = Enumerable.Range(0, 6).Select(b => Enumerable.Range(0, 40).Select(i =>
                Json(EnvelopedId, $$"""{"orderId":"{{Guid.NewGuid()}}","n":{{b * 1000 + i}},"pad":"{{new string('x', i * 37)}}"}""",
                    correlationId: i % 2 == 0 ? Guid.NewGuid() : null) with { ContentLease = lease }).ToArray()).ToArray();

            await Task.WhenAll(batches.Select(batch => Task.Run(async () =>
            {
                var results = Unset(batch.Length);
                await publisher.PublishBatchAsync(batch, results, maxInFlight: 8);
                Assert.All(results, r => Assert.Equal(OutboxPublishStatus.Published, r.Status));
            })));

            var expected = batches.SelectMany(b => b).ToDictionary(m => m.Id.ToString("D"), m => EnvelopeOf(m));
            for (var i = 0; i < expected.Count; i++)
            {
                var got = await RabbitMqPublisherFixture.GetAsync(reader, queue, Patience);
                Assert.Equal(expected[got.BasicProperties.MessageId!], got.Body.ToArray());
            }
            Assert.Equal(0, lease.Retained);
        }

        private sealed class RetainCounter : IOutboxContentLease, IDisposable
        {
            private int _retained;
            public int Retained => Volatile.Read(ref _retained);

            public IDisposable Retain()
            {
                Interlocked.Increment(ref _retained);
                return this;
            }

            public void Dispose() { }
        }

        [Fact]
        public async Task AMissingFormatQueue_AndAnUnboundFormatExchange_AreFailed_WithTheFormatsDelay_OnEveryPath()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var setup = await connection.CreateChannelAsync();
            var unbound = $"wire-unbound-{Guid.NewGuid():N}";
            await setup.ExchangeDeclareAsync(unbound, "fanout", durable: false, autoDelete: false);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                WireFormats = new OutboxWireFormats()
                    .Wolverine<WireQueued>(w => w.SendToQueue($"missing-{Guid.NewGuid():N}").RetryMissingDestinationAfter(TimeSpan.FromSeconds(7)))
                    .MassTransit<WireRawJson>(m => m.ToExchange(unbound).RawJson()),
            });
            try
            {
                foreach (var (typeId, retryAfter) in new[] { (QueuedId, (TimeSpan?)TimeSpan.FromSeconds(7)), (RawJsonId, null) })
                {
                    var results = Unset(2);
                    await publisher.PublishBatchAsync([Json(typeId), Json(typeId)], results, maxInFlight: 2);
                    foreach (var result in new[] { await publisher.PublishAsync(Json(typeId)), await publisher.PublishAloneAsync(Json(typeId)), results[0], results[1] })
                    {
                        Assert.Equal(OutboxPublishStatus.Failed, result.Status);
                        Assert.Equal(retryAfter, result.RetryAfter);
                    }
                }
            }
            finally { await setup.ExchangeDeleteAsync(unbound); }
        }

        /// <summary>
        /// With <paramref name="leakAfterClose"/>, a publish the client wrote after its close-ok reaches the broker, which closes
        /// the connection (504). The client can do that by itself: it checks that the channel is open before it writes, and the
        /// broker's close can be handled in between. The batch then cannot replace its channel, so what it has not sent is an
        /// outage, which the dispatcher reads again later: here once the connection has recovered.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AMissingFormatExchange_InterruptsItsBatch_FailsAlone_IsMarked_AndIsFoundOnceDeclaredAndTheMarkExpired(bool leakAfterClose)
        {
            await using var proxy = leakAfterClose ? CloseOkLeakProxy.Start(new Uri(fixture.ConnectionString)) : null;
            await using var inner = await new RabbitMQ.Client.ConnectionFactory
            {
                Uri = proxy?.Uri ?? new Uri(fixture.ConnectionString), NetworkRecoveryInterval = TimeSpan.FromMilliseconds(100),
            }.CreateConnectionAsync();
            RabbitMQ.Client.Events.ShutdownEventArgs? lost = null;
            inner.ConnectionShutdownAsync += (_, reason) =>
            {
                lost ??= reason;
                return Task.CompletedTask;
            };
            var connection = CountingConnection.Wrap(inner);
            // On a connection of its own, so its queue outlives the publisher's connection.
            await using var readerConnection = await fixture.ConnectAmqp091Async();
            await using var reader = await readerConnection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            var exchange = $"wire-late-{Guid.NewGuid():N}";
            ValueTask<RabbitMqOutboxPublisher> PublisherAsync(TimeSpan mark) => RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                ChannelCount = 1, MissingExchangeRetryDelay = mark,
                WireFormats = new OutboxWireFormats()
                    .Wolverine<WireQueued>(w => w.ToExchange(exchange))
                    .Wolverine<WireRawJson>(w => w.SendToQueue(queue)),
            });
            // A mark no slow machine outlives, so the steps inside it have no time limit. Its expiry has a publisher of its own below.
            await using var publisher = await PublisherAsync(TimeSpan.FromMinutes(5));
            var batch = new[] { Json(QueuedId), Json(RawJsonId), Json(RawJsonId), Json(RawJsonId) };
            var results = Unset(batch.Length);

            // With the leak, two in flight: the batch replaces its channel after the close, when the connection is lost.
            await publisher.PublishBatchAsync(batch, results, maxInFlight: leakAfterClose ? 2 : 4);

            // The close names no message. With others in flight on the channel, every one of them is interrupted and republished
            // alone, as the dispatcher does; a message armed after the close went out on a new channel. Which messages were in
            // flight when the broker's close arrived is a race, so the missing type's own message may have been alone already.
            // Only a lost connection makes any of them an outage.
            var outage = OutboxPublishStatus.Outage;
            if (leakAfterClose) Assert.Equal([outage, outage], results[2..].Select(r => r.Status));
            Assert.Contains(results[0].Status, new[] { OutboxPublishStatus.Interrupted, OutboxPublishStatus.Failed, outage });
            Assert.All(results[1..], r => Assert.Contains(r.Status, new[] { OutboxPublishStatus.Interrupted, OutboxPublishStatus.Published, outage }));
            var final = results.ToArray();
            var outages = 0;
            var deadline = DateTime.UtcNow + Patience;
            for (var i = 0; i < batch.Length; i++)
            {
                while (final[i].Status is OutboxPublishStatus.Interrupted or OutboxPublishStatus.Outage)
                {
                    Assert.True(DateTime.UtcNow < deadline, $"Message {i} is still {final[i].Status}: {final[i].Error}");
                    if (final[i].Status == outage)
                    {
                        outages++;
                        await Task.Delay(50);
                    }
                    final[i] = await publisher.PublishAloneAsync(batch[i]);
                }
            }
            if (outages > 0) Assert.Equal(RabbitMQ.Client.Constants.ChannelError, (int?)lost?.ReplyCode);
            Assert.Equal([OutboxPublishStatus.Failed, OutboxPublishStatus.Published, OutboxPublishStatus.Published, OutboxPublishStatus.Published],
                final.Select(r => r.Status));
            Assert.Contains("404", final[0].Error);
            Assert.Null(final[0].RetryAfter);

            // Inside the mark: failed at once, and no channel closes (none has to be replaced for the next send).
            var channels = CountingConnection.Created(connection);
            var marked = await publisher.PublishAsync(Json(QueuedId));
            Assert.Equal(OutboxPublishStatus.Failed, marked.Status);
            Assert.Contains(exchange, marked.Error);
            // The time left is never shown as a negative duration.
            Assert.DoesNotContain("-", marked.Error![marked.Error.IndexOf("tried again", StringComparison.Ordinal)..]);
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Json(RawJsonId))).Status);
            Assert.Equal(channels, CountingConnection.Created(connection));

            await using var late = await PublisherAsync(TimeSpan.FromMilliseconds(100));
            Assert.Equal(OutboxPublishStatus.Failed, (await late.PublishAsync(Json(QueuedId))).Status);
            await reader.ExchangeDeclareAsync(exchange, "fanout", durable: false, autoDelete: true);
            await reader.QueueBindAsync(queue, exchange, "");
            await Task.Delay(200);
            Assert.Equal(OutboxPublishStatus.Published, (await late.PublishAsync(Json(QueuedId))).Status);
            var types = new List<string?>();
            for (var i = 0; i < 5; i++) types.Add((await RabbitMqPublisherFixture.GetAsync(reader, queue, Patience)).BasicProperties.Type);
            Assert.Equal(4, types.Count(t => t == typeof(WireRawJson).FullName));
            Assert.Equal(1, types.Count(t => t == typeof(WireQueued).FullName));
        }

        [Fact]
        public async Task AFormatExchangeDeletedAfterUse_FailsTheNextMessage()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            var exchange = $"wire-deleted-{Guid.NewGuid():N}";
            await reader.ExchangeDeclareAsync(exchange, "fanout", durable: false, autoDelete: false);
            await reader.QueueBindAsync(queue, exchange, "");
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                WireFormats = new OutboxWireFormats().Wolverine<WireQueued>(w => w.ToExchange(exchange)),
            });
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Json(QueuedId))).Status);

            await reader.ExchangeDeleteAsync(exchange);

            Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAsync(Json(QueuedId))).Status);
        }

        [Fact]
        public async Task A404WithNoFormatMessageInFlight_IsStillAnOutage()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                Exchange = $"wire-own-missing-{Guid.NewGuid():N}",
                WireFormats = new OutboxWireFormats().Wolverine<WireQueued>(w => w.SendToQueue("elsewhere")),
            });
            var results = Unset(2);

            Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAsync(Json(PlainId))).Status);
            Assert.Equal(OutboxPublishStatus.Outage, (await publisher.PublishAloneAsync(Json(PlainId))).Status);
            await publisher.PublishBatchAsync([Json(PlainId), Json(PlainId)], results, maxInFlight: 2);
            Assert.Equal(OutboxPublishStatus.Outage, results[0].Status);
        }

        /// <summary>
        /// Alone, the message just sent is the one a 404 is about, whatever else the channel still counts in flight (a waiter
        /// whose sender was cancelled stays until its confirm): a format's exchange is then the message's failure, and the
        /// publisher's own exchange an outage.
        /// </summary>
        [Fact]
        public async Task Alone_A404IsTheMessages_FailedAndMarkedForAFormatExchange_AnOutageForTheOwnExchange()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                WireFormats = new OutboxWireFormats().Wolverine<WireProbed>(w => w.ToExchange("probed").RetryMissingDestinationAfter(TimeSpan.FromSeconds(9))),
            });
            var formatted = new RabbitMqWireFormat(new OutboxAmqpWireFormat { Exchange = "probed", RetryMissingDestinationAfter = TimeSpan.FromSeconds(9) });
            var close = new RabbitMQ.Client.Events.ShutdownEventArgs(RabbitMQ.Client.ShutdownInitiator.Peer, 404, "NOT_FOUND");
            var shared = new RabbitMqFormatDestinationException(close, ownMessage: false);

            Assert.True(publisher.TryClassify(shared, formatted, alone: true, out var own));
            Assert.True(publisher.TryClassify(shared, wire: null, alone: true, out var plain));
            Assert.True(publisher.TryClassify(shared, formatted, alone: false, out var inBatch));

            Assert.Equal(OutboxPublishStatus.Failed, own.Status);
            Assert.Equal(TimeSpan.FromSeconds(9), own.RetryAfter);
            Assert.Equal(OutboxPublishStatus.Outage, plain.Status);
            Assert.Equal(OutboxPublishStatus.Interrupted, inBatch.Status);
            // Marked: the type's next message fails without a send.
            var marked = await publisher.PublishAsync(Json(ProbedId));
            Assert.Equal(OutboxPublishStatus.Failed, marked.Status);
            Assert.Contains("did not exist when", marked.Error);
        }

        /// <summary>A publisher whose one format exchange is missing and marked, and the queue to bind once it is declared.</summary>
        private async Task<(RabbitMqOutboxPublisher Publisher, string Exchange)> MarkedAsync(RabbitMQ.Client.IConnection connection, int delayMs)
        {
            var exchange = $"wire-probe-{Guid.NewGuid():N}";
            var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                MissingExchangeRetryDelay = TimeSpan.FromMilliseconds(delayMs),
                WireFormats = new OutboxWireFormats().Wolverine<WireProbed>(w => w.ToExchange(exchange)),
            });
            // Alone in flight, so the 404 is its own: failed and marked.
            Assert.Equal(OutboxPublishStatus.Failed, (await publisher.PublishAsync(Json(ProbedId))).Status);
            return (publisher, exchange);
        }

        /// <summary>
        /// A mark only delays. Once it has expired every message of the exchange is sent again, so when the consumer has
        /// declared it in the meantime all of them arrive, and none is charged a retry for a send that never happened.
        /// </summary>
        [Fact]
        public async Task AfterTheMarkExpires_EveryMessageIsSentAgain_AndPublishedOnceTheExchangeExists()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            var (publisher, exchange) = await MarkedAsync(connection, delayMs: 300);
            await using var _ = publisher;
            await reader.ExchangeDeclareAsync(exchange, "fanout", durable: false, autoDelete: true);
            await reader.QueueBindAsync(queue, exchange, "");
            await Task.Delay(400);

            var singles = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => publisher.PublishAsync(Json(ProbedId)).AsTask()));
            var batch = Unset(4);
            await publisher.PublishBatchAsync([Json(ProbedId), Json(ProbedId), Json(ProbedId), Json(ProbedId)], batch, maxInFlight: 4);

            Assert.All(singles, r => Assert.Equal(OutboxPublishStatus.Published, r.Status));
            Assert.All(batch, r => Assert.Equal(OutboxPublishStatus.Published, r.Status));
            Assert.Equal(12u, (await reader.QueueDeclarePassiveAsync(queue)).MessageCount);
        }

        /// <summary>The dispatcher republishes an interrupted message alone, and that path checks the mark twice: before and
        /// after it has waited for the other sends. Neither check may hold back the message once the mark has expired.</summary>
        [Fact]
        public async Task AfterTheMarkExpires_AMessageRepublishedAlone_IsSent()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            var (publisher, exchange) = await MarkedAsync(connection, delayMs: 300);
            await using var _ = publisher;
            await reader.ExchangeDeclareAsync(exchange, "fanout", durable: false, autoDelete: true);
            await reader.QueueBindAsync(queue, exchange, "");
            await Task.Delay(400);

            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAloneAsync(Json(ProbedId))).Status);
            Assert.Equal(1u, (await reader.QueueDeclarePassiveAsync(queue)).MessageCount);
        }

        [Fact]
        public async Task AfterTheMarkExpires_WhileTheExchangeIsStillMissing_NoMessageIsPublished()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            var (publisher, _) = await MarkedAsync(connection, delayMs: 300);
            await using var __ = publisher;
            await Task.Delay(400);
            var messages = Enumerable.Range(0, 8).Select(_ => Json(ProbedId)).ToArray();

            var results = await Task.WhenAll(messages.Select(m => publisher.PublishAsync(m).AsTask()));

            // Those in flight together are interrupted by the close and republished alone, as the dispatcher does.
            Assert.All(results, r => Assert.Contains(r.Status, new[] { OutboxPublishStatus.Failed, OutboxPublishStatus.Interrupted }));
            for (var i = 0; i < messages.Length; i++)
                if (results[i].Status == OutboxPublishStatus.Interrupted) results[i] = await publisher.PublishAloneAsync(messages[i]);
            Assert.All(results, r => Assert.Equal(OutboxPublishStatus.Failed, r.Status));
        }

        /// <summary>A waiter keeps its envelope buffer for its next message, which may have no envelope.</summary>
        [Fact]
        public async Task AStoredJsonMessage_SentAfterAnEnvelopeOnTheSameChannel_KeepsItsOwnBody()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                ChannelCount = 1,
                WireFormats = new OutboxWireFormats()
                    .MassTransit<WireEnveloped>(m => m.SendToQueue(queue))
                    .Wolverine<WireQueued>(w => w.SendToQueue(queue)),
            });
            var plain = Json(QueuedId);

            // One after the other on one channel: the second send takes the waiter the first gave back. The channel gives up
            // its share of a waiter just after the sender sees the result, hence the pause.
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Json(EnvelopedId))).Status);
            await Task.Delay(200);
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(plain)).Status);

            await RabbitMqPublisherFixture.GetAsync(reader, queue, Patience);
            var second = await RabbitMqPublisherFixture.GetAsync(reader, queue, Patience);
            Assert.Equal(plain.Content.ToArray(), second.Body.ToArray());
            Assert.Equal("application/json", second.BasicProperties.ContentType);
        }

        [Fact]
        public async Task AQueueFormatMessageInFlight_LeavesA404OnTheOwnExchangeAnOutage()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                Exchange = $"wire-own-missing-{Guid.NewGuid():N}",
                WireFormats = new OutboxWireFormats().Wolverine<WireQueued>(w => w.SendToQueue(queue)),
            });
            var results = Unset(3);

            // The queue goes through the default exchange, which cannot be missing, so the close is about the own exchange.
            await publisher.PublishBatchAsync([Json(PlainId), Json(QueuedId), Json(QueuedId)], results, maxInFlight: 3);

            Assert.Equal(OutboxPublishStatus.Outage, results[0].Status);
        }

        [Fact]
        public async Task ATypeWithoutAFormat_IsSentAsWithoutWireFormats()
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            await using var reader = await connection.CreateChannelAsync();
            var queue = await QueueAsync(reader);
            await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
            {
                RoutingKey = queue,
                WireFormats = new OutboxWireFormats().Wolverine<WireQueued>(w => w.SendToQueue("elsewhere")),
            });

            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Json(PlainId))).Status);

            var got = await RabbitMqPublisherFixture.GetAsync(reader, queue, Patience);
            Assert.Equal("9726", got.BasicProperties.Type);
            Assert.Equal(OutboxContentTypes.Json, got.BasicProperties.ContentType);
        }
    }
}
