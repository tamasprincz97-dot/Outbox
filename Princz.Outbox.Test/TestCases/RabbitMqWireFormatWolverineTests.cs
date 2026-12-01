using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Test.RabbitWireContracts;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Transport.RabbitMq;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.RabbitMQ;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed record WolverineWireOrder(Guid OrderId, decimal Amount, WireTier Tier);

public sealed class RabbitMqWireFormatWolverineTests(RabbitMqPublisherFixture fixture) : IClassFixture<RabbitMqPublisherFixture>
{
    internal const int TypeId = 9751;
    private const string TraceId = "0af7651916cd43dd8448eb211c80319c";
    private const string TraceParent = $"00-{TraceId}-b7ad6b7169203331-01";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    static RabbitMqWireFormatWolverineTests() => MessageTypeHelper.Add(TypeId, typeof(WolverineWireOrder));

    public sealed record Received(WolverineWireOrder Message, Guid Id, string? CorrelationId, string? ParentId);

    public static class WolverineWireOrderHandler
    {
        public static void Handle(WolverineWireOrder message, Envelope envelope, TaskCompletionSource<Received> received) =>
            received.TrySetResult(new(message, envelope.Id, envelope.CorrelationId, envelope.ParentId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WolverineNative_ToAQueue_IsHandled(bool amqp10) =>
        VerifyAsync((_, queue) => new OutboxWireFormats().Wolverine<WolverineWireOrder>(w => w.SendToQueue(queue)),
            (options, queue) => options.ListenToRabbitQueue(queue), amqp10: amqp10);

    [Fact]
    public Task WolverineNative_PublishedToTheConventionalExchange_IsHandled() =>
        VerifyAsync((_, _) => new OutboxWireFormats().Wolverine<WolverineWireOrder>(w => w.Publish()), listen: null);

    [Fact]
    public Task WolverineRawJson_ToADefaultIncomingMessageListener_IsHandled() =>
        VerifyAsync((_, queue) => new OutboxWireFormats().Wolverine<WolverineWireOrder>(w => w.RawJson().SendToQueue(queue)),
            (options, queue) => options.ListenToRabbitQueue(queue).DefaultIncomingMessage<WolverineWireOrder>(),
            expectedParent: null);

    [Fact]
    public Task MassTransitInterop_ToAUseMassTransitInteropListener_IsHandled() =>
        VerifyAsync((_, queue) => new OutboxWireFormats().Wolverine<WolverineWireOrder>(w => w.MassTransitInterop().SendToQueue(queue)),
            (options, queue) => options.ListenToRabbitQueue(queue).UseMassTransitInterop());

    [Fact]
    public Task MergedRegistration_IsHandledByAMassTransitRawEndpointAndAWolverineListener() =>
        VerifyAsync((exchange, _) => new OutboxWireFormats()
                .MassTransit<WolverineWireOrder>(m => m.ToExchange(exchange).RawJson())
                .Wolverine<WolverineWireOrder>(w => w.ToExchange(exchange)),
            (options, queue) => options.ListenToRabbitQueue(queue), alsoMassTransit: true);

    private async Task VerifyAsync(Func<string, string, OutboxWireFormats> formats,
        Action<WolverineOptions, string>? listen, bool alsoMassTransit = false, string? expectedParent = TraceParent, bool amqp10 = false)
    {
        var queue = $"wire-wolverine-{Guid.NewGuid():N}";
        var exchange = $"wire-merged-{Guid.NewGuid():N}";
        var massTransitQueue = $"{queue}-mt";
        var wolverineReceived = new TaskCompletionSource<Received>(TaskCreationOptions.RunContinuationsAsynchronously);
        var massTransitReceived = new TaskCompletionSource<(WolverineWireOrder Message, Guid? Id, Guid? Correlation, string? Trace)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(services => services.AddSingleton(wolverineReceived))
            .UseWolverine(options =>
            {
                options.ApplicationAssembly = typeof(RabbitMqWireFormatWolverineTests).Assembly;
                options.UseRuntimeCompilation();
                options.Discovery.DisableConventionalDiscovery().IncludeType(typeof(WolverineWireOrderHandler));
                var rabbit = options.UseRabbitMq(new Uri(fixture.ConnectionString)).AutoProvision();
                if (listen is null) rabbit.UseConventionalRouting();
                else listen(options, queue);
            })
            .Build();

        using var timeout = new CancellationTokenSource(Patience);
        await host.StartAsync(timeout.Token);
        IBusControl? bus = null;
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => alsoMassTransit && source.Name == "MassTransit",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(activityListener);

        try
        {
            await using var connection = await fixture.ConnectAmqp091Async();
            if (alsoMassTransit)
            {
                bus = Bus.Factory.CreateUsingRabbitMq(cfg =>
                {
                    cfg.Host(new Uri(fixture.ConnectionString));
                    cfg.ReceiveEndpoint(massTransitQueue, endpoint =>
                    {
                        endpoint.ConfigureConsumeTopology = false;
                        endpoint.UseRawJsonDeserializer(isDefault: true);
                        endpoint.Bind(exchange);
                        endpoint.Handler<WolverineWireOrder>(context =>
                        {
                            massTransitReceived.TrySetResult((context.Message, context.MessageId, context.CorrelationId,
                                Activity.Current?.TraceId.ToHexString()));
                            return Task.CompletedTask;
                        });
                    });
                });
                await bus.StartAsync(timeout.Token);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: timeout.Token);
                await channel.QueueBindAsync(queue, exchange, "", cancellationToken: timeout.Token);
            }

            var value = new WolverineWireOrder(Guid.NewGuid(), 1234.5600m, WireTier.Gold);
            var (content, encoding) = new SystemTextJsonOutboxSerializer(JsonSerializerOptions.Default).Serialize(value);
            var row = new OutboxStoredMessage(OutboxMessageIds.New(), TypeId, content, 0, OutboxContentFormat.Json, encoding,
                Encoding.ASCII.GetBytes(TraceParent), Guid.NewGuid());

            Assert.Equal(OutboxPublishStatus.Published, (await RabbitMqWireFormatEndToEndTests.PublishAsync(
                fixture.ConnectionString, connection, queue, formats(exchange, queue), row, amqp10, timeout.Token)).Status);

            var got = await wolverineReceived.Task.WaitAsync(timeout.Token);
            Assert.Equal(value, got.Message);
            Assert.Equal(row.Id, got.Id);
            Assert.Equal(row.CorrelationId?.ToString("D"), got.CorrelationId);
            Assert.Equal(expectedParent, got.ParentId);
            Assert.Equal(0u, await RabbitMqWireFormatEndToEndTests.MessageCountAsync(connection, "wolverine-dead-letter-queue"));

            if (alsoMassTransit)
            {
                var received = await massTransitReceived.Task.WaitAsync(timeout.Token);
                Assert.Equal(value, received.Message);
                Assert.Equal(row.Id, received.Id);
                Assert.Equal(row.CorrelationId, received.Correlation);
                Assert.Equal(TraceId, received.Trace);
                Assert.Equal(0u, await RabbitMqWireFormatEndToEndTests.MessageCountAsync(connection, massTransitQueue + "_skipped"));
                Assert.Equal(0u, await RabbitMqWireFormatEndToEndTests.MessageCountAsync(connection, massTransitQueue + "_error"));
            }
        }
        finally
        {
            if (bus is not null) await bus.StopAsync();
            await host.StopAsync();
        }
    }
}
