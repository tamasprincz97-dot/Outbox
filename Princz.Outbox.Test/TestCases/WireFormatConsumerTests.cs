using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NATS.Client.JetStream.Models;
using Princz.Outbox.Test.RabbitWireContracts;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.Nats;
using Wolverine;
using Wolverine.Kafka;
using Wolverine.Nats;
using Xunit;
using WolverineTests = Princz.Outbox.Test.TestCases.RabbitMqWireFormatWolverineTests;

namespace Princz.Outbox.Test.TestCases;

public sealed record KafkaRiderWireOrder(Guid OrderId, decimal Amount, WireTier Tier);
public sealed record KafkaRiderWireReceipt(KafkaRiderWireOrder Message, Guid? Id, Guid? Correlation, ActivityTraceId? Trace);

public sealed class KafkaRiderWireConsumer(TaskCompletionSource<KafkaRiderWireReceipt> received) : IConsumer<KafkaRiderWireOrder>
{
    public Task Consume(ConsumeContext<KafkaRiderWireOrder> context)
    {
        received.TrySetResult(new(context.Message, context.MessageId, context.CorrelationId, Activity.Current?.TraceId));
        return Task.CompletedTask;
    }
}

[Collection(KafkaPublisherFixture.Collection)]
public sealed class KafkaWireFormatConsumerTests(KafkaPublisherFixture fixture)
{
    private const int RiderType = 9774;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MassTransitRider_ConsumesStoredJsonAndContinuesItsTrace(bool dekaf)
    {
        MessageTypeHelper.Add(RiderType, typeof(KafkaRiderWireOrder));
        var topic = await fixture.CreateTopicAsync();
        var group = $"outbox-rider-{Guid.NewGuid():N}";
        var formats = new OutboxWireFormats().MassTransit<KafkaRiderWireOrder>(m => m.ToTopic(topic));
        var received = new TaskCompletionSource<KafkaRiderWireReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "MassTransit",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var host = Host.CreateDefaultBuilder().ConfigureServices(services =>
        {
            services.AddSingleton(received);
            services.AddMassTransit(bus =>
            {
                bus.UsingInMemory();
                bus.AddRider(rider =>
                {
                    rider.AddConsumer<KafkaRiderWireConsumer>();
                    rider.UsingKafka((context, kafka) =>
                    {
                        kafka.Host(fixture.BootstrapServers);
                        kafka.TopicEndpoint<KafkaRiderWireOrder>(topic, group, endpoint =>
                        {
                            endpoint.AutoOffsetReset = AutoOffsetReset.Earliest;
                            endpoint.ConfigureConsumer<KafkaRiderWireConsumer>(context);
                        });
                    });
                });
            });
        }).Build();

        using var timeout = new CancellationTokenSource(WireConsumerTest.Patience);
        await host.StartAsync(timeout.Token);
        try
        {
            var value = new KafkaRiderWireOrder(Guid.NewGuid(), 42.125m, WireTier.Silver);
            var row = WireConsumerTest.Row(value, RiderType);
            await SendAsync(row, topic, formats, dekaf, timeout.Token);
            var got = await received.Task.WaitAsync(timeout.Token);
            Assert.Equal(value, got.Message);
            Assert.Equal(row.Id, got.Id);
            Assert.Equal(row.CorrelationId, got.Correlation);
            Assert.Equal(WireConsumerTest.TraceId, got.Trace?.ToHexString());
        }
        finally { await host.StopAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WolverineKafkaListener_ConsumesStoredJsonAndMetadata(bool dekaf)
    {
        var topic = await fixture.CreateTopicAsync();
        var group = $"outbox-wolverine-{Guid.NewGuid():N}";
        var formats = new OutboxWireFormats().Wolverine<WolverineWireOrder>(w => w.ToTopic(topic));
        var received = new TaskCompletionSource<WolverineTests.Received>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = WireConsumerTest.WolverineHost(received, options =>
        {
            options.UseKafka(fixture.BootstrapServers).ConfigureConsumers(config => config.GroupId = group);
            options.ListenToKafkaTopic(topic).BeginAtEarliest();
        });

        using var timeout = new CancellationTokenSource(WireConsumerTest.Patience);
        await host.StartAsync(timeout.Token);
        try
        {
            var value = new WolverineWireOrder(Guid.NewGuid(), -4.125m, WireTier.Gold);
            var row = WireConsumerTest.WolverineRow(value);
            await SendAsync(row, topic, formats, dekaf, timeout.Token);
            WireConsumerTest.AssertReceived(value, row, await received.Task.WaitAsync(timeout.Token));
        }
        finally { await host.StopAsync(); }
    }

    private async Task SendAsync(OutboxStoredMessage row, string topic, OutboxWireFormats formats, bool dekaf, CancellationToken ct)
    {
        IOutboxPublisher publisher = dekaf
            ? fixture.Publisher(topic, options => options.WireFormats = formats)
            : new KafkaOutboxPublisher(fixture.Producer(), new() { Topic = topic, WireFormats = formats });
        await using var lifetime = (IAsyncDisposable)publisher;
        Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row, ct)).Status);
    }
}

public sealed class NatsWireFormatConsumerTests(NatsPublisherFixture fixture) : IClassFixture<NatsPublisherFixture>
{
    [Fact]
    public async Task WolverineNatsListener_ConsumesStoredJsonAndMetadata()
    {
        await using var connection = await NatsTestServer.ConnectAsync(fixture.Url);
        var (stream, subject) = await NatsTestServer.CreateStreamAsync(connection);
        var received = new TaskCompletionSource<WolverineTests.Received>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = WireConsumerTest.WolverineHost(received, options =>
        {
            options.UseNats(fixture.Url);
            // A core NATS subscription misses a message published before the server registers it, so the
            // test sometimes waited out its patience. A JetStream consumer reading from the start of the
            // stream receives the stored message whenever it starts.
            options.ListenToNatsSubject(subject)
                .UseJetStream(stream.Info.Config.Name)
                .DeliverFrom(ConsumerConfigDeliverPolicy.All)
                .ProcessInline();
        });
        using var timeout = new CancellationTokenSource(WireConsumerTest.Patience);
        await host.StartAsync(timeout.Token);
        try
        {
            var value = new WolverineWireOrder(Guid.NewGuid(), 4.0125m, WireTier.Bronze);
            var row = WireConsumerTest.WolverineRow(value);
            var formats = new OutboxWireFormats().Wolverine<WolverineWireOrder>(w => w.ToSubject(subject));
            await using var publisher = new NatsOutboxPublisher(connection, new() { Subject = subject, WireFormats = formats });
            Assert.Equal(OutboxPublishStatus.Published, (await publisher.PublishAsync(row, timeout.Token)).Status);
            WireConsumerTest.AssertReceived(value, row, await received.Task.WaitAsync(timeout.Token));
        }
        finally { await host.StopAsync(); }
    }
}

internal static class WireConsumerTest
{
    internal const string TraceId = "0af7651916cd43dd8448eb211c80319c";
    private const string TraceParent = $"00-{TraceId}-b7ad6b7169203331-01";
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(35);

    internal static OutboxStoredMessage Row<T>(T value, int typeId) =>
        new(OutboxMessageIds.New(), typeId, JsonSerializer.SerializeToUtf8Bytes(value), 0, OutboxContentFormat.Json,
            OutboxContentEncoding.None, Encoding.ASCII.GetBytes(TraceParent), Guid.NewGuid());

    internal static OutboxStoredMessage WolverineRow(WolverineWireOrder value)
    {
        MessageTypeHelper.Add(WolverineTests.TypeId, typeof(WolverineWireOrder));
        return Row(value, WolverineTests.TypeId);
    }

    internal static IHost WolverineHost(TaskCompletionSource<WolverineTests.Received> received, Action<WolverineOptions> configure) =>
        Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(services => services.AddSingleton(received))
            .UseWolverine(options =>
            {
                options.ApplicationAssembly = typeof(WireConsumerTest).Assembly;
                options.UseRuntimeCompilation();
                options.Discovery.DisableConventionalDiscovery().IncludeType(typeof(WolverineTests.WolverineWireOrderHandler));
                configure(options);
            })
            .Build();

    internal static void AssertReceived(WolverineWireOrder value, OutboxStoredMessage row, WolverineTests.Received received)
    {
        Assert.Equal(value, received.Message);
        Assert.Equal(row.Id, received.Id);
        Assert.Equal(row.CorrelationId?.ToString("D"), received.CorrelationId);
        Assert.Equal(TraceParent, received.ParentId);
    }
}
