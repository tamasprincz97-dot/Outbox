using Microsoft.Extensions.Hosting;
using Princz.Messaging;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed partial class MessagingHostTests
{
    public sealed class NeverShips : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct) => throw new FormatException("It always fails.");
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
