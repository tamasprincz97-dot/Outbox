using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Compression.Zstd;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MessagingHostTests.Placed))]
[JsonSerializable(typeof(Faulted<MessagingHostTests.Placed>))]
internal sealed partial class FaultedHostJsonContext : JsonSerializerContext;

public sealed partial class MessagingHostTests
{
    public sealed class NeverShips : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct) => throw new FormatException("It always fails.");
    }

    public sealed class NeverCharges : IHandle<Charge>
    {
        public ValueTask HandleAsync(Charge message, MessageContext context, CancellationToken ct) => throw new InvalidOperationException("Card declined.");
    }

    public sealed class CompensateCharge(ChargeQueue queue) : IHandle<Faulted<Charge>>
    {
        public ValueTask HandleAsync(Faulted<Charge> message, MessageContext context, CancellationToken ct)
        {
            context.Send(new Charge(message.Message!.Order, $"compensated {message.Reason}"), queue.Name);
            return ValueTask.CompletedTask;
        }
    }

    [Handler(ConsumerId = 4242, Queue = "host-shared-consumer-a")]
    public sealed class FailingConsumerA : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct) => throw new FormatException("A failed.");
    }

    [Handler(ConsumerId = 4242, Queue = "host-shared-consumer-b")]
    public sealed class FailingConsumerB : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct) => throw new FormatException("B failed.");
    }

    [Handler(Queue = "host-cancel-order")]
    public sealed class CancelOrder : IHandle<Faulted<Placed>>
    {
        public ValueTask HandleAsync(Faulted<Placed> message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO host_effects VALUES ({message.Message!.Order}, {$"{message.Reason} {message.Queue}"})");
            return ValueTask.CompletedTask;
        }
    }

    // The service that fails knows nothing of its subscriber, which starts later and gets what fails from then on.
    [Fact]
    public async Task ServiceThatGivesUp_IsHeardByAnother_AndPublishesAlsoWhenNobodyListens()
    {
        using var shipping = Host(m => m.AddHandler<NeverShips>().PublishFaults(), deliveryLimit: 1);
        await shipping.StartAsync();
        await PublishAsync(shipping, 1);
        await FaultsSentAsync(1);

        // The two share the outbox of the test, so each dispatcher must know every message in it.
        using var ordering = Host(m => m.AddHandler<CancelOrder>().AddMessage<Placed>());
        await ordering.StartAsync();
        var orders = await PublishAsync(shipping, 3);
        await EffectsAsync($"Failed {_service}.never-ships", 3);
        await shipping.StopAsync();
        await ordering.StopAsync();

        Assert.Equal(orders.Order(), (await OrdersAsync($"Failed {_service}.never-ships")).Order());
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        Assert.Equal(4u, await channel.MessageCountAsync($"{_service}.never-ships.dead-letters"));
        Assert.Equal(0u, await channel.MessageCountAsync("host-cancel-order.dead-letters"));
        await channel.QueueDeleteAsync("host-cancel-order", ifUnused: false, ifEmpty: false);
    }

    // Combined Send + Faulted<T>: a message sent to one queue fails and its Faulted<T> handler sends compensation to another queue.
    [Fact]
    public async Task FaultOfSentMessage_ReachesSubscriber_WhichCallsSend()
    {
        var failingQueue = $"{_service}.never-charges";
        var fallbackQueue = $"{_service}.take-charge";
        using var host = Host(
            m => m.SendsTo(failingQueue, fallbackQueue)
                .AddHandler<NeverCharges>()
                .AddHandler<CompensateCharge>()
                .AddHandler<TakeCharge>()
                .AddHandler<WatchCharges>()
                .PublishFaults(),
            deliveryLimit: 1,
            before: services => services.AddSingleton(new ChargeQueue(fallbackQueue)));
        await host.StartAsync();
        var orders = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        await ChargeAsync(host, orders, "direct", failingQueue);

        await EffectsAsync("taken compensated Failed", 3);
        await host.StopAsync();

        Assert.Equal(orders.Order(), (await OrdersAsync("taken compensated Failed")).Order());
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM host_effects WHERE what LIKE 'watched%'"));
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        Assert.Equal(3u, await channel.MessageCountAsync($"{failingQueue}.dead-letters"));
        Assert.Equal(0u, await channel.MessageCountAsync($"{fallbackQueue}.dead-letters"));
        Assert.Equal(0u, await channel.MessageCountAsync($"{_service}.compensate-charge.dead-letters"));
    }

    // Two separate hosts sharing a ConsumerId on different queues must emit distinct fault ids so a subscriber sees both.
    [Fact]
    public async Task TwoQueuesWithSameConsumerId_PublishTwoDistinctFaults()
    {
        using var hostA = Host(m => m.AddHandler<FailingConsumerA>().AddMessage<Faulted<Placed>>().PublishFaults(), deliveryLimit: 1);
        using var hostB = Host(m => m.AddHandler<FailingConsumerB>().AddMessage<Faulted<Placed>>().PublishFaults(), deliveryLimit: 1);
        using var subscriber = Host(m => m.AddHandler<CancelOrder>().AddMessage<Placed>());
        await hostA.StartAsync();
        await hostB.StartAsync();
        await subscriber.StartAsync();

        var orders = await PublishAsync(hostA, 2);
        await EffectsAsync("Failed host-shared-consumer-a", 2);
        await EffectsAsync("Failed host-shared-consumer-b", 2);
        await hostA.StopAsync();
        await hostB.StopAsync();
        await subscriber.StopAsync();

        Assert.Equal(orders.Order(), (await OrdersAsync("Failed host-shared-consumer-a")).Order());
        Assert.Equal(orders.Order(), (await OrdersAsync("Failed host-shared-consumer-b")).Order());
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        foreach (var queue in new[] { "host-shared-consumer-a", "host-shared-consumer-b", "host-cancel-order" })
        {
            await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false);
            await channel.QueueDeleteAsync(queue + ".dead-letters", ifUnused: false, ifEmpty: false);
        }
    }

    // A Zstd-compressed failing message is decoded into plain JSON inside Faulted<T> and read by a source-generated JSON subscriber.
    [Fact]
    public async Task CompressedBodyAndSourceGeneratedJson_ReachFaultSubscriber()
    {
        var sourceGenOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = FaultedHostJsonContext.Default };
        using var host = Host(
            m => m.AddHandler<NeverShips>().AddHandler<CancelOrder>().PublishFaults(),
            deliveryLimit: 1,
            before: services => services.AddZstdDictionaryOutboxSerializer(new SystemTextJsonOutboxSerializer(sourceGenOptions), JsonZstd.Current));
        await host.StartAsync();
        var orders = await PublishAsync(host, 2);

        await EffectsAsync($"Failed {_service}.never-ships", 2);
        await host.StopAsync();

        Assert.Equal(orders.Order(), (await OrdersAsync($"Failed {_service}.never-ships")).Order());
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        await channel.QueueDeleteAsync("host-cancel-order", ifUnused: false, ifEmpty: false);
        await channel.QueueDeleteAsync("host-cancel-order.dead-letters", ifUnused: false, ifEmpty: false);
    }

    private async Task FaultsSentAsync(long count)
    {
        var sent = $"""
            SELECT count(*) FROM {TestLayout.Tables.State} WHERE processed_on_utc IS NOT NULL
            AND id IN (SELECT id FROM {TestLayout.Tables.FirstInsert} WHERE type_id = {MessageTypeHelper.GetIdFromType<Faulted<Placed>>()})
            """;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!Equals(await ScalarAsync(sent), count))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not {count} faults sent in time.");
            await Task.Delay(50);
        }
    }
}
