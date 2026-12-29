using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.MassTransitPublisherContracts;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.MassTransit;
using Testcontainers.RabbitMq;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.MassTransitPublisherContracts
{
    /// <summary>Reads from <c>{}</c>, and MassTransit's serializer throws on the getter: a publish failure that is no outage.</summary>
    public sealed class UnserializableEvent
    {
        public string Value => throw new NotSupportedException("This value cannot be read.");
    }
}

namespace Princz.Outbox.Test.TestCases
{
    /// <summary>
    /// <see cref="MassTransitOutboxPublisher"/> over a real RabbitMQ bus (interop design, section 7): the consumer continues
    /// the stored trace, a broker outage is not charged, and any other failure still is.
    /// </summary>
    public sealed class MassTransitOutboxPublisherTests(RabbitMqPublisherFixture fixture, ITestOutputHelper output) : IClassFixture<RabbitMqPublisherFixture>
    {
        private const int UnserializableId = 9811;
        private const string TraceId = "0af7651916cd43dd8448eb211c80319c";
        private const string TraceParent = $"00-{TraceId}-b7ad6b7169203331-01";
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
        // How long a publish is watched during an outage before the test ends it. An outage exception would come sooner.
        private static readonly TimeSpan Outage = TimeSpan.FromSeconds(5);
        // The default options: the test project's source-generated context does not know the contract of this file.
        private static readonly SystemTextJsonOutboxSerializer Serializer = new(JsonSerializerOptions.Default);

        static MassTransitOutboxPublisherTests()
        {
            // This class has no database fixture, which is where the other classes register the type.
            MessageTypeHelper.Add(TestDataFactory.ProductAddedEventTypeId, typeof(ProductAddedEvent));
            MessageTypeHelper.Add(UnserializableId, typeof(UnserializableEvent));
        }

        private static OutboxStoredMessage Row(string? traceParent = null)
        {
            var id = OutboxMessageIds.New();
            var content = JsonSerializer.SerializeToUtf8Bytes(new ProductAddedEvent
            {
                Id = 1, Name = "masstransit", CreationDate = DateTime.UtcNow, OutboxMessageId = id
            });
            return new OutboxStoredMessage(id, TestDataFactory.ProductAddedEventTypeId, content, 0, OutboxContentFormat.Json,
                OutboxContentEncoding.None, traceParent is null ? default : Encoding.UTF8.GetBytes(traceParent));
        }

        /// <summary>
        /// MassTransit declares the topology of a type at its first publish, and that step ignores the token when the broker stops
        /// in the middle of it. The dispatcher's timeout must still end the wait, or its lane would stand still.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASendThatIgnoresItsToken_DoesNotHoldThePublish(bool failsLater)
        {
            var endpoint = DispatchProxy.Create<IPublishEndpoint, DeafEndpoint>();
            var send = ((DeafEndpoint)(object)endpoint).Send;
            var publisher = new MassTransitOutboxPublisher(endpoint, Serializer);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

            var publish = publisher.PublishAsync(Row(), timeout.Token).AsTask();

            Assert.Same(publish, await Task.WhenAny(publish, Task.Delay(Patience)));
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);
            Assert.Equal(timeout.Token, ex.CancellationToken);
            if (failsLater) send.SetException(new InvalidOperationException("late")); else send.SetResult();
        }

        [Fact]
        public async Task SendsThatNeverEnd_AreBounded_AndTheirEndMakesRoomAgain()
        {
            var endpoint = DispatchProxy.Create<IPublishEndpoint, DeafEndpoint>();
            var send = ((DeafEndpoint)(object)endpoint).Send;
            var publisher = new MassTransitOutboxPublisher(endpoint, Serializer);
            using var timeout = new CancellationTokenSource();
            var sends = Enumerable.Range(0, MassTransitOutboxPublisher.MaxAbandonedSends)
                .Select(_ => publisher.PublishAsync(Row(), timeout.Token).AsTask()).ToArray();
            await timeout.CancelAsync();
            foreach (var publish in sends) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);

            Assert.Equal(OutboxPublishStatus.Unavailable, (await publisher.PublishAsync(Row())).Status);

            send.SetResult();
            await Polling.WaitUntil(() => publisher.PublishAsync(Row()).AsTask() is { IsCompletedSuccessfully: true, Result.Status: OutboxPublishStatus.Published },
                "the ended sends made room");
        }

        public class DeafEndpoint : DispatchProxy
        {
            public TaskCompletionSource Send { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override object? Invoke(MethodInfo? method, object?[]? args) => Send.Task;
        }

        private static async Task StopAsync(IBusControl bus)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await bus.StopAsync(stop.Token); } catch (OperationCanceledException) { }
        }

        [Fact]
        public async Task TheConsumer_GetsTheOutsideIdOfTheRow_AsItsMessageId()
        {
            var received = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bus = Bus.Factory.CreateUsingInMemory(cfg => cfg.ReceiveEndpoint("outside-id", e =>
                e.Handler<ProductAddedEvent>(context => { received.TrySetResult(context.MessageId); return Task.CompletedTask; })));
            await bus.StartAsync();
            try
            {
                var outside = Guid.NewGuid();
                var result = await new MassTransitOutboxPublisher(bus, Serializer).PublishAsync(Row().WithOutsideId(outside));

                Assert.Equal(OutboxPublishStatus.Published, result.Status);
                Assert.Equal(outside, await received.Task.WaitAsync(Patience));
            }
            finally { await StopAsync(bus); }
        }

        [Fact]
        public async Task TheConsumer_GetsTheConversationTheInitiatorAndTheHeadersOfTheRow()
        {
            var received = System.Threading.Channels.Channel.CreateUnbounded<ConsumeContext>();
            var bus = Bus.Factory.CreateUsingInMemory(cfg => cfg.ReceiveEndpoint("headers", e =>
                e.Handler<ProductAddedEvent>(context => received.Writer.WriteAsync(context).AsTask())));
            await bus.StartAsync();
            try
            {
                Guid conversation = Guid.NewGuid(), initiator = Guid.NewGuid();
                var publisher = new MassTransitOutboxPublisher(bus, Serializer);
                var metadata = $$$"""{"v":2,"conversationId":"{{{conversation}}}","initiatorId":"{{{initiator}}}","headers":{"flag":true,"ratio":2.5,"size":7,"tenant":"north"}}""";
                Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row().WithMetadata(metadata))).Status);
                var with = await received.Reader.ReadAsync(new CancellationTokenSource(Patience).Token);
                Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row())).Status);
                var without = await received.Reader.ReadAsync(new CancellationTokenSource(Patience).Token);

                Assert.Equal((conversation, initiator), (with.ConversationId, with.InitiatorId));
                Assert.Equal((true, 2.5, 7L, "north"), (with.Headers.Get<bool>("flag"), with.Headers.Get<double>("ratio"), with.Headers.Get<long>("size"), with.Headers.Get<string>("tenant")));
                Assert.Null(without.InitiatorId);
                Assert.False(without.Headers.TryGetHeader("tenant", out _));
            }
            finally { await StopAsync(bus); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheConsumer_SeesTheStoredTraceAsItsParent(bool producerIsListenedTo)
        {
            var producerActivities = 0;
            // MassTransit starts an activity only when a listener samples it. Not sampling its producer activities is a
            // producer host without a listener, while the consumer in this process still gets its consume activity.
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "MassTransit",
                Sample = (ref ActivityCreationOptions<ActivityContext> options) => options.Kind == ActivityKind.Producer && !producerIsListenedTo
                    ? ActivitySamplingResult.None
                    : ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => { if (activity.Kind == ActivityKind.Producer) Interlocked.Increment(ref producerActivities); },
            };
            ActivitySource.AddActivityListener(listener);
            var received = new TaskCompletionSource<ActivityTraceId?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
            {
                cfg.Host(new Uri(fixture.ConnectionString));
                cfg.ReceiveEndpoint($"mt-publisher-trace-{Guid.NewGuid():N}", e =>
                {
                    e.AutoDelete = true;
                    e.Handler<ProductAddedEvent>(_ => { received.TrySetResult(Activity.Current?.TraceId); return Task.CompletedTask; });
                });
            });
            await bus.StartAsync();
            try
            {
                var publisher = new MassTransitOutboxPublisher(bus, Serializer);
                OutboxPublishResult result;
                // The dispatcher publishes inside its batch span, which is in a trace of its own.
                using (new Activity("outbox.dispatch").Start())
                    result = await publisher.PublishAsync(Row(TraceParent));

                Assert.Equal(OutboxPublishStatus.Published, result.Status);
                Assert.Equal(TraceId, (await received.Task.WaitAsync(Patience))?.ToHexString());
                // Otherwise the listened variant would be the other one again.
                if (producerIsListenedTo) Assert.NotEqual(0, Volatile.Read(ref producerActivities));
            }
            finally { await StopAsync(bus); }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not-a-traceparent")]
        public async Task ARowWithoutAUsableTrace_IsPublishedWithItsId(string? traceParent)
        {
            var received = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
            {
                cfg.Host(new Uri(fixture.ConnectionString));
                cfg.ReceiveEndpoint($"mt-publisher-plain-{Guid.NewGuid():N}", e =>
                {
                    e.AutoDelete = true;
                    e.Handler<ProductAddedEvent>(context => { received.TrySetResult(context.MessageId); return Task.CompletedTask; });
                });
            });
            await bus.StartAsync();
            try
            {
                var row = Row(traceParent);

                Assert.Equal(OutboxPublishStatus.Published, (await new MassTransitOutboxPublisher(bus, Serializer).PublishAsync(row)).Status);

                Assert.Equal(row.Id, await received.Task.WaitAsync(Patience));
            }
            finally { await StopAsync(bus); }
        }

        [Fact]
        public async Task AnExceptionThatIsNoOutage_StillThrows_AndTheDispatcherChargesIt()
        {
            var bus = Bus.Factory.CreateUsingRabbitMq(cfg => cfg.Host(new Uri(fixture.ConnectionString)));
            await bus.StartAsync();
            try
            {
                var publisher = new MassTransitOutboxPublisher(bus, Serializer);
                var row = new OutboxStoredMessage(OutboxMessageIds.New(), UnserializableId, "{}"u8.ToArray(), 0, OutboxContentFormat.Json,
                    OutboxContentEncoding.None);
                using var limit = new CancellationTokenSource(Patience);

                var thrown = await Record.ExceptionAsync(async () => await publisher.PublishAsync(row, limit.Token));

                Assert.NotNull(thrown);
                Assert.IsNotAssignableFrom<OperationCanceledException>(thrown);
                output.WriteLine($"No outage: {thrown.GetType().FullName}: {thrown.Message}");

                var store = new MemoryOutboxStore(1);
                store.Messages[0] = row;
                var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions
                {
                    PublishBatchTimeout = Patience, RetryIntervals = [TimeSpan.Zero]
                }), NullLogger<OutboxDispatcher>.Instance);

                var dispatched = await dispatcher.DispatchAsync();

                Assert.False(dispatched.PublisherUnavailable);
                Assert.Equal(row.Id, Assert.Single(store.Batches[0].Failures!).Id);
            }
            finally { await StopAsync(bus); }
        }

        // MassTransit 8.5.12 throws nothing for an outage: the bus retries the send until the caller's token ends the wait
        // (seen on 2026-11-19 with a 30-second token, in both cases below). So the publisher catches nothing, and the
        // dispatcher's deadline is what turns an outage into a batch that spends no retry.
        [Fact]
        public async Task ABrokerStoppedWhileAPublishAwaitsItsConfirm_WaitsForTheCallersDeadline()
        {
            var broker = new RabbitMqBuilder("rabbitmq:4.4-alpine").Build();
            await broker.StartAsync();
            var uri = new Uri(broker.GetConnectionString());
            // The proxy holds back what the bus sends, so the publish is certain to be waiting when the broker stops.
            await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
            var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
            {
                cfg.Host(new UriBuilder(uri) { Host = "127.0.0.1", Port = proxy.Port }.Uri);
                // A queue for the type: the publisher sets Mandatory, so a message that no queue takes would be Failed.
                cfg.ReceiveEndpoint($"mt-publisher-stopped-{Guid.NewGuid():N}", e => e.Handler<ProductAddedEvent>(_ => Task.CompletedTask));
            });
            await bus.StartAsync();
            try
            {
                var publisher = new MassTransitOutboxPublisher(bus, Serializer);
                Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(Row())).Status);
                using var limit = new CancellationTokenSource();

                proxy.Pause();
                Task<OutboxPublishResult> pending;
                // The proxy still forwards the read it was in, so a publish right after the pause can get through.
                do pending = publisher.PublishAsync(Row(), limit.Token).AsTask();
                while (await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(1))) == pending);
                await broker.StopAsync();

                Assert.NotEqual(pending, await Task.WhenAny(pending, Task.Delay(Outage)));
                await limit.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
            finally
            {
                await StopAsync(bus);
                await broker.DisposeAsync();
            }
        }

        [Fact]
        public async Task ABusThatNeverConnected_WaitsForTheCallersDeadline_AndTheDispatcherSpendsNoRetry()
        {
            // Nothing listens on port 1.
            var bus = Bus.Factory.CreateUsingRabbitMq(cfg => cfg.Host(new Uri("amqp://guest:guest@127.0.0.1:1/")));
            using (var start = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                var startFailure = await Record.ExceptionAsync(() => bus.StartAsync(start.Token));
                output.WriteLine($"Start: {startFailure?.GetType().FullName ?? "returned"}");
            }
            try
            {
                var publisher = new MassTransitOutboxPublisher(bus, Serializer);
                using var limit = new CancellationTokenSource();

                var pending = publisher.PublishAsync(Row(), limit.Token).AsTask();

                Assert.NotEqual(pending, await Task.WhenAny(pending, Task.Delay(Outage)));
                await limit.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

                var store = new MemoryOutboxStore(1);
                store.Messages[0] = Row();
                var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions
                {
                    PublishBatchTimeout = TimeSpan.FromSeconds(2), RetryIntervals = [TimeSpan.Zero]
                }), NullLogger<OutboxDispatcher>.Instance);

                var dispatched = await dispatcher.DispatchAsync();

                Assert.True(dispatched.PublisherUnavailable);
                Assert.Equal(0, dispatched.Retried);
            }
            finally { await StopAsync(bus); }
        }
    }
}
