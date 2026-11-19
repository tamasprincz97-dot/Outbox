using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MassTransit;
using Princz.Outbox.Test.RabbitWireContracts;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace Princz.Outbox.Test.RabbitWireContracts
{
    public enum WireTier { Bronze = 1, Silver = 2, Gold = 3 }

    public sealed record WireOrder(Guid OrderId, decimal Amount, WireTier Tier);
    public sealed record WirePublishedOrder(Guid OrderId, decimal Amount, WireTier Tier);
    public sealed record WireRawOrder(Guid OrderId, decimal Amount, WireTier Tier);
}

namespace Princz.Outbox.Test.TestCases
{
    /// <summary>
    /// The AMQP 0.9.1 publisher's wire formats read by a real MassTransit 8.5 bus (interop design, section 10): by queue and by
    /// the type exchange in the envelope, and raw JSON to a raw endpoint. Each checks the values, the ids, the trace and that
    /// nothing went to <c>_skipped</c> or <c>_error</c>.
    /// </summary>
    public sealed class RabbitMqWireFormatEndToEndTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
    {
        private const int OrderId = 9731, PublishedOrderId = 9732, RawOrderId = 9733;
        private const string TraceId = "0af7651916cd43dd8448eb211c80319c";
        private const string TraceParent = $"00-{TraceId}-b7ad6b7169203331-01";
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

        static RabbitMqWireFormatEndToEndTests()
        {
            MessageTypeHelper.Add(OrderId, typeof(WireOrder));
            MessageTypeHelper.Add(PublishedOrderId, typeof(WirePublishedOrder));
            MessageTypeHelper.Add(RawOrderId, typeof(WireRawOrder));
        }

        private sealed record Received<T>(T Message, Guid? MessageId, Guid? CorrelationId, ActivityTraceId? TraceId);

        /// <summary>A row as the outbox stores it: the default System.Text.Json options, so PascalCase, enums as numbers.</summary>
        private static OutboxStoredMessage Row<T>(int typeId, T value, Guid correlationId)
        {
            var (content, encoding) = new SystemTextJsonOutboxSerializer(JsonSerializerOptions.Default).Serialize(value);
            return new OutboxStoredMessage(OutboxMessageIds.New(), typeId, content, 0, OutboxContentFormat.Json, encoding,
                Encoding.UTF8.GetBytes(TraceParent), correlationId);
        }

        private async Task RunAsync<T>(Action<IRabbitMqReceiveEndpointConfigurator> endpoint, string queue, Func<string, OutboxWireFormats> formats,
            int typeId, T value) where T : class
        {
            // MassTransit starts a consume activity only when its source is listened to.
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "MassTransit",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            };
            ActivitySource.AddActivityListener(listener);
            var received = new TaskCompletionSource<Received<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
            {
                cfg.Host(new Uri(fixture.ConnectionString));
                cfg.ReceiveEndpoint(queue, e =>
                {
                    endpoint(e);
                    e.Handler<T>(context =>
                    {
                        received.TrySetResult(new(context.Message, context.MessageId, context.CorrelationId, Activity.Current?.TraceId));
                        return Task.CompletedTask;
                    });
                });
            });
            await bus.StartAsync();
            try
            {
                await using var connection = await fixture.ConnectAmqp091Async();
                await using var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
                {
                    RoutingKey = "nowhere", WireFormats = formats(queue),
                });
                var correlation = Guid.NewGuid();
                var row = Row(typeId, value, correlation);

                Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row)).Status);

                var got = await received.Task.WaitAsync(Patience);
                Assert.Equal(value, got.Message);
                Assert.Equal(row.Id, got.MessageId);
                Assert.Equal(correlation, got.CorrelationId);
                Assert.Equal(TraceId, got.TraceId?.ToHexString());
                Assert.Equal(0u, await MessageCountAsync(connection, queue + "_skipped"));
                Assert.Equal(0u, await MessageCountAsync(connection, queue + "_error"));
            }
            finally { await bus.StopAsync(); }
        }

        /// <summary>The queue's count, or 0 when it was never created (MassTransit creates <c>_skipped</c> and <c>_error</c> on first use).</summary>
        private static async Task<uint> MessageCountAsync(RabbitMQ.Client.IConnection connection, string queue)
        {
            // A 404 closes the channel, so each check gets its own.
            await using var channel = await connection.CreateChannelAsync();
            try { return (await channel.QueueDeclarePassiveAsync(queue)).MessageCount; }
            catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404) { return 0; }
        }

        [Fact]
        public Task Envelope_ToTheConsumersQueue_IsConsumedByADefaultEndpoint() =>
            RunAsync<WireOrder>(_ => { }, $"wire-e2e-queue-{Guid.NewGuid():N}",
                queue => new OutboxWireFormats().MassTransit<WireOrder>(m => m.SendToQueue(queue)),
                OrderId, new WireOrder(Guid.NewGuid(), 1234.5600m, WireTier.Gold));

        [Fact]
        public Task Envelope_PublishedToTheTypeExchange_ReachesASubscribedConsumer() =>
            RunAsync<WirePublishedOrder>(_ => { }, $"wire-e2e-publish-{Guid.NewGuid():N}",
                _ => new OutboxWireFormats().MassTransit<WirePublishedOrder>(m => m.Publish()),
                PublishedOrderId, new WirePublishedOrder(Guid.NewGuid(), 0.0001m, WireTier.Silver));

        [Fact]
        public Task RawJson_ToARawEndpoint_IsConsumed() =>
            RunAsync<WireRawOrder>(e => e.UseRawJsonDeserializer(isDefault: true), $"wire-e2e-raw-{Guid.NewGuid():N}",
                queue => new OutboxWireFormats().MassTransit<WireRawOrder>(m => m.SendToQueue(queue).RawJson()),
                RawOrderId, new WireRawOrder(Guid.NewGuid(), -42.75m, WireTier.Bronze));
    }
}
