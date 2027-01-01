using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// Messages for one queue.
public sealed partial class MessagingHostTests
{
    [Message("host.charge.v1")]
    public sealed record Charge(Guid Order, string How);

    public sealed class TakeCharge : IHandle<Charge>
    {
        public ValueTask HandleAsync(Charge message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, {"taken " + message.How})");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>It subscribes to the same type, so it must get what is published and nothing that is sent.</summary>
    public sealed class WatchCharges : IHandle<Charge>
    {
        public ValueTask HandleAsync(Charge message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, {"watched " + message.How})");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The name holds the service, which is another one in each test.</summary>
    public sealed record ChargeQueue(string Name);

    public sealed class SendCharge(ChargeQueue queue) : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            // Refused before anything is recorded, so the handler can go on.
            Assert.Throws<ArgumentException>(() => context.Send(new Charge(message.Order, "refused"), "host.unlisted"));
            context.Send(new Charge(message.Order, "recorded"), queue.Name);
            context.Schedule(new Charge(message.Order, "scheduled"), DateTimeOffset.UtcNow.AddSeconds(1), new() { Queue = queue.Name });
            return ValueTask.CompletedTask;
        }
    }

    public sealed class SendChargeInTransaction(ChargeQueue queue) : IHandleInTransaction<Placed>
    {
        public async ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct)
        {
            Assert.Throws<ArgumentException>(() => context.Send(new Charge(message.Order, "refused"), "host.unlisted"));
            context.Send(new Charge(message.Order, "in transaction"), queue.Name);
            await context.ScheduleAsync(new Charge(message.Order, "scheduled in transaction"), DateTimeOffset.UtcNow.AddSeconds(1), new() { Queue = queue.Name }, ct);
        }
    }

    private static async Task<List<Guid>> ChargeAsync(Microsoft.Extensions.Hosting.IHost host, IEnumerable<Guid> orders, string how, string? queue)
    {
        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var outbox = host.Services.GetRequiredService<IOutbox>();
        var ids = new List<Guid>();
        foreach (var order in orders) ids.Add(await outbox.For(connection, transaction).InsertAsync(new Charge(order, how), options: new() { Queue = queue }));
        await outbox.CommitAsync(connection, transaction);
        return ids;
    }

    [Fact]
    public async Task MessageForAQueue_ReachesOnlyItsHandler_FromEveryWayToSend()
    {
        var queue = $"{_service}.take-charge";
        using var host = Host(m => m.SendsTo(queue).AddHandler<TakeCharge>().AddHandler<WatchCharges>().AddHandler<SendCharge>().AddHandler<SendChargeInTransaction>(),
            before: services => services.AddSingleton(new ChargeQueue(queue)), after: services => services.AddOutboxScheduleService());
        await host.StartAsync();
        var orders = await PublishAsync(host, 20);
        await ChargeAsync(host, orders, "sent", queue);
        // Last and to both: the other handler is there and listens.
        await ChargeAsync(host, orders, "published", null);

        string[] sent = ["sent", "recorded", "in transaction", "scheduled", "scheduled in transaction"];
        foreach (var how in (string[])[.. sent, "published"]) await EffectsAsync("taken " + how, 20);
        await EffectsAsync("watched published", 20);
        await host.StopAsync();

        foreach (var how in (string[])[.. sent, "published"]) Assert.Equal(orders.Order(), (await OrdersAsync("taken " + how)).Order());
        Assert.Equal(20L, await ScalarAsync("SELECT count(*) FROM host_effects WHERE what LIKE 'watched%'"));
        Assert.Equal(7 * 20L, await ScalarAsync("SELECT count(*) FROM host_effects"));
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        foreach (var each in new[] { "take-charge", "watch-charges" })
        {
            Assert.Equal(0u, await channel.MessageCountAsync($"{_service}.{each}"));
            Assert.Equal(0u, await channel.MessageCountAsync($"{_service}.{each}.dead-letters"));
        }
    }

    /// <summary>The service that has the queue is deployed later. Until then the rows wait, with and without a neighbour that goes out.</summary>
    [Fact]
    public async Task MessageForAQueueThatDoesNotExistYet_Waits_AndArrivesOnceTheQueueIsThere()
    {
        var queue = $"{_service}.take-charge";
        var orders = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        using (var sender = Host(m => m.SendsTo(queue).AddMessage<Charge>().AddHandler<SharedHandler>()))
        {
            await sender.StartAsync();
            var ids = await ChargeAsync(sender, orders[..3], "late", queue);
            await Task.Delay(1_000);
            // Nothing went out beside them, so they cost no attempt.
            Assert.Equal((3L, 0), await WaitingAsync(ids));
            await PublishAsync(sender, 3);
            ids.AddRange(await ChargeAsync(sender, orders[3..], "late", queue));
            await EffectsAsync("shared", 3);
            await Task.Delay(500);
            Assert.Equal(5L, (await WaitingAsync(ids)).Rows);
            await sender.StopAsync();
        }
        Assert.Empty(await OrdersAsync("taken late"));

        using var receiver = Host(m => m.SendsTo(queue).AddHandler<TakeCharge>());
        await receiver.StartAsync();
        await EffectsAsync("taken late", 5);
        await receiver.StopAsync();
        Assert.Equal(orders.Order(), (await OrdersAsync("taken late")).Order());

        // Only its own: under Split the state of a message of another test can still be there.
        async Task<(long Rows, int Retries)> WaitingAsync(List<Guid> ids)
        {
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            await using var command = source.CreateCommand($"SELECT count(*), coalesce(max(retry_count), 0)::int FROM {TestLayout.Tables.State} WHERE id = ANY($1) AND processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL");
            command.Parameters.AddWithValue(ids);
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            return (reader.GetInt64(0), reader.GetInt32(1));
        }
    }
}
