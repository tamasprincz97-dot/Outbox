using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// Classes with a key, as an application writes them.
public sealed partial class MessagingHostTests
{
    /// <summary>What the keyed handlers have begun, and what lets them go on.</summary>
    public sealed class KeyGate
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public System.Collections.Concurrent.ConcurrentQueue<string> Begun { get; } = new();

        public void Open() => _open.TrySetResult();

        public Task PassAsync(string what, CancellationToken ct)
        {
            Begun.Enqueue(what);
            return _open.Task.WaitAsync(ct);
        }
    }

    public sealed class OnePlaceOfAnOrder(KeyGate gate) : IHandle<Placed>, IHandle<Shipped>, IHandleByKey<Placed, Guid>, IHandleByKey<Shipped, Guid?>
    {
        public static Guid KeyOf(Placed message) => message.Order;

        public static Guid? KeyOf(Shipped message) => message.Order;

        public async ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            await gate.PassAsync($"placed {message.Order}", ct);
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'placed')");
        }

        public async ValueTask HandleAsync(Shipped message, MessageContext context, CancellationToken ct)
        {
            await gate.PassAsync($"shipped {message.Order}", ct);
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'shipped')");
        }
    }

    public sealed class AnotherPlaceOfAnOrder(KeyGate gate) : IHandle<Placed>, IHandleByKey<Placed, Guid>
    {
        public static Guid KeyOf(Placed message) => message.Order;

        public async ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            await gate.PassAsync($"another {message.Order}", ct);
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'another')");
        }
    }

    public sealed class KeyedInTransaction : IHandleInTransaction<Placed>, IHandleByKey<Placed, Guid>
    {
        public static Guid KeyOf(Placed message) => message.Order;

        public ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct) => default;
    }

    [Handler(Concurrency = 2)]
    public sealed class TwoKeyedInTransaction : IHandleInTransaction<Placed>, IHandleByKey<Placed, Guid>
    {
        public static Guid KeyOf(Placed message) => message.Order;

        public ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct) => default;
    }

    [Handler(Prefetch = 20)]
    public sealed class FewKeyedInTransaction : IHandleInTransaction<Placed>, IHandleByKey<Placed, Guid>
    {
        public static Guid KeyOf(Placed message) => message.Order;

        public ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct) => default;
    }

    private static async Task PublishAsync(IHost host, params object[] messages)
    {
        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var outbox = host.Services.GetRequiredService<IOutbox>();
        foreach (var message in messages)
        {
            if (message is Placed placed) await outbox.For(connection, transaction).InsertAsync(placed, OutboxMessageIds.New());
            else await outbox.For(connection, transaction).InsertAsync((Shipped)message, OutboxMessageIds.New());
        }
        await outbox.CommitAsync(connection, transaction);
    }

    [Fact]
    public async Task TwoMessageTypes_ShareAKey()
    {
        var gate = new KeyGate();
        var (order, other) = (Guid.NewGuid(), Guid.NewGuid());
        using var host = Host(m => m.AddHandler<OnePlaceOfAnOrder>(), before: services => services.AddSingleton(gate));
        await host.StartAsync();
        await PublishAsync(host, new Placed(order, 1));
        await Polling.WaitUntil(() => gate.Begun.Contains($"placed {order}"));
        await PublishAsync(host, new Shipped(order), new Shipped(other));
        await Polling.WaitUntil(() => gate.Begun.Contains($"shipped {other}"));
        // The one that waits was sent before the other.
        await Task.Delay(300);
        Assert.Equal([$"placed {order}", $"shipped {other}"], gate.Begun);
        gate.Open();
        await EffectsAsync("shipped", 2);
        await host.StopAsync();
        Assert.Equal(3, gate.Begun.Count);
        Assert.Equal(3L, await ScalarAsync("SELECT count(*) FROM host_effects"));
    }

    [Fact]
    public async Task TwoClasses_DoNotShareAKey()
    {
        var gate = new KeyGate();
        var order = Guid.NewGuid();
        using var host = Host(m => m.AddHandler<OnePlaceOfAnOrder>().AddHandler<AnotherPlaceOfAnOrder>(), before: services => services.AddSingleton(gate));
        await host.StartAsync();
        await PublishAsync(host, new Placed(order, 1));
        await Polling.WaitUntil(() => gate.Begun.Count == 2);
        gate.Open();
        await EffectsAsync("another", 1);
        await EffectsAsync("placed", 1);
        await host.StopAsync();
    }

    // Messages that wait for a key need room beside those that can run.
    [Fact]
    public async Task Prefetch_OfAKeyedTransactionHandler_Is128()
    {
        using var host = Host(m => m.AddHandler<KeyedInTransaction>().AddHandler<TwoKeyedInTransaction>().AddHandler<FewKeyedInTransaction>().AddHandler<KeepPlaced>());
        await host.StartAsync();
        var receivers = host.Services.GetServices<IHostedService>().OfType<RabbitMqReceivers>().Single().All;
        Assert.Equal([128, 32, 20, 16], receivers.Select(receiver => (int)receiver.Prefetch));
        await host.StopAsync();
    }
}
