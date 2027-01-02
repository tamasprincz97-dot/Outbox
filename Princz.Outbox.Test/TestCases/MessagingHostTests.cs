using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary><c>AddMessaging</c> in a host on PostgreSQL and RabbitMQ: only what an application writes.</summary>
public sealed partial class MessagingHostTests(TestDbInDockerFixture fixture, RabbitMqPublisherFixture broker)
    : TestDbTestBase(fixture), IClassFixture<RabbitMqPublisherFixture>, IAsyncLifetime
{
    [Message("host.placed.v1")]
    public sealed record Placed(Guid Order, int Number);

    [Message("host.shipped.v1")]
    public sealed record Shipped(Guid Order);

    public sealed class ShipPlaced : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'shipped')");
            context.Publish(new Shipped(message.Order));
            return ValueTask.CompletedTask;
        }
    }

    public sealed class TellCustomer : IHandle<Shipped>
    {
        public ValueTask HandleAsync(Shipped message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'told')");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>What the test sees of the instances.</summary>
    public sealed class Seen
    {
        public ConcurrentQueue<(object Handler, Unit? Unit)> Calls { get; } = new();

        public ConcurrentQueue<object> Disposed { get; } = new();
    }

    /// <summary>Scoped, as a DbContext is.</summary>
    public sealed class Unit(Seen seen) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            seen.Disposed.Enqueue(this);
            return ValueTask.CompletedTask;
        }
    }

    [Handler(Concurrency = 1)]
    public sealed class ScopedHandler(Seen seen, Unit unit) : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            seen.Calls.Enqueue((this, unit));
            // Its first read is out of date, so it runs again.
            var row = message.Number == 0 && seen.Calls.Count == 1 ? Guid.NewGuid() : message.Order;
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'open')");
            context.ExecuteOne($"UPDATE host_effects SET what = 'scoped' WHERE order_id = {row}");
            return ValueTask.CompletedTask;
        }
    }

    public sealed class SharedHandler(Seen seen, ILogger<SharedHandler> logger) : IHandle<Placed>, IDisposable
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            logger.LogDebug("Handled.");
            seen.Calls.Enqueue((this, null));
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'shared')");
            return ValueTask.CompletedTask;
        }

        public void Dispose() => seen.Disposed.Enqueue(this);
    }

    private readonly string _service = "host-" + Guid.NewGuid().ToString("N");
    private readonly Seen _seen = new();

    public async Task InitializeAsync()
    {
        await ScalarAsync("CREATE TABLE IF NOT EXISTS host_effects (order_id uuid NOT NULL, what text NOT NULL)");
        await ScalarAsync($"TRUNCATE host_effects, {TestLayout.Tables.FirstInsert} CASCADE");
        await ScalarAsync($"TRUNCATE {TestSchema.In("outbox.scheduled_messages")}");
        // A binding outlives its test, and an event for a queue without a consumer would stay there.
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeleteAsync("host.placed.v1");
        await channel.ExchangeDeleteAsync("host.shipped.v1");
        await channel.ExchangeDeleteAsync("host.reminder.v1");
        await channel.ExchangeDeleteAsync("host.charge.v1");
        await channel.ExchangeDeleteAsync("host.charge.v1.faulted");
        await channel.ExchangeDeleteAsync("host.placed.v1.faulted");
        // Its name is the same in every test, and its delivery limit is not.
        await channel.QueueDeleteAsync("host-cancel-order");
        await channel.QueueDeleteAsync("host-cancel-order.dead-letters");
    }

    public Task DisposeAsync()
    {
        // PublishFaults adds to a static registry, which a later test with a publisher to a queue would meet.
        MessageTypeHelper.ForgetNoSubscribers();
        return Task.CompletedTask;
    }

    private IHost Host(Action<MessagingBuilder> configure, Uri? uri = null, string? environment = null,
        Action<IServiceCollection>? before = null, Action<IServiceCollection>? after = null, NpgsqlDataSource? source = null, int deliveryLimit = 5)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new() { EnvironmentName = environment ?? Environments.Development });
        builder.Services.AddLogging();
        builder.Services.AddSingleton(_seen);
        builder.Services.AddScoped<Unit>();
        builder.Services.AddScoped<Breakable>();
        builder.Services.AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        builder.Services.Configure<OutboxOptions>(options => options.RetryIntervals = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(200), 20)]);
        before?.Invoke(builder.Services);
        builder.Services.AddMessaging(m =>
        {
            configure(m);
            // Last, to show that the order does not matter.
            m.UseRabbitMq(uri ?? new Uri(broker.ConnectionString), options => (options.ReconnectMinimum, options.DeliveryLimit) = (TimeSpan.FromMilliseconds(50), deliveryLimit)).ForService(_service);
            if (source is null) m.UseNpgsql(TestDbContextFactory.ConnectionString);
            else m.UseNpgsql(source);
        });
        after?.Invoke(builder.Services);
        return builder.Build();
    }

    private static async Task<Guid[]> PublishAsync(IHost host, int count)
    {
        var orders = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var outbox = host.Services.GetRequiredService<IOutbox>();
        for (var i = 0; i < count; i++) await outbox.For(connection, transaction).InsertAsync(new Placed(orders[i], i), OutboxMessageIds.New());
        await outbox.CommitAsync(connection, transaction);
        return orders;
    }

    [Fact]
    public async Task EventFromATransaction_ReachesItsHandler_WhoseEventReachesTheNext()
    {
        using var host = Host(m => m.AddHandler<ShipPlaced>().AddHandler<TellCustomer>());
        await host.StartAsync();
        var orders = await PublishAsync(host, 40);

        await EffectsAsync("told", 40);
        await host.StopAsync();

        Assert.Equal(40L, await ScalarAsync("SELECT count(DISTINCT order_id) FROM host_effects WHERE what = 'shipped'"));
        Assert.Equal(80L, await ScalarAsync("SELECT count(*) FROM host_effects"));
        Assert.Equal(orders.Order(), (await OrdersAsync("told")).Order());
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        foreach (var queue in new[] { "ship-placed", "tell-customer" })
        {
            Assert.Equal(0u, await channel.MessageCountAsync($"{_service}.{queue}"));
            Assert.Equal(0u, await channel.MessageCountAsync($"{_service}.{queue}.dead-letters"));
        }
    }

    [Message("host.reminder.v1")]
    public sealed record Reminder(Guid Order, DateTimeOffset DueAt);

    /// <summary>Of each four orders it reminds of one from now, of one from the past, and of two that it cancels: at once, or with the next message.</summary>
    public sealed class RemindLater : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            var due = DateTimeOffset.UtcNow.AddSeconds(message.Number % 4 == 1 ? -60 : 5);
            var id = context.Schedule(new Reminder(message.Order, due), due);
            if (message.Number % 4 == 2) context.CancelScheduled(id);
            if (message.Number % 4 == 3) context.Publish(new Shipped(id));
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'placed')");
            return ValueTask.CompletedTask;
        }
    }

    public sealed class CancelReminder : IHandleInTransaction<Shipped>
    {
        public async ValueTask HandleAsync(Shipped message, TransactionContext context, CancellationToken ct)
        {
            await using var write = new NpgsqlCommand("INSERT INTO host_effects VALUES ($1, $2)", context.Connection, context.Transaction)
            {
                Parameters =
                {
                    new NpgsqlParameter<Guid> { TypedValue = message.Order },
                    new NpgsqlParameter<string> { TypedValue = await context.CancelScheduledAsync(message.Order, ct) ? "cancelled" : "too late" },
                },
            };
            await write.ExecuteNonQueryAsync(ct);
        }
    }

    public sealed class Remind : IHandle<Reminder>
    {
        public ValueTask HandleAsync(Reminder message, MessageContext context, CancellationToken ct)
        {
            context.Execute($"INSERT INTO host_effects SELECT {message.Order}, CASE WHEN clock_timestamp() >= {message.DueAt} THEN 'reminded' ELSE 'early' END");
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ScheduledMessage_ReachesItsHandlerWhenItIsDue_UnlessItIsCancelled()
    {
        using var host = Host(m => m.AddHandler<RemindLater>().AddHandler<CancelReminder>().AddHandler<Remind>(),
            after: services => services.AddOutboxScheduleService());
        await host.StartAsync();
        var orders = await PublishAsync(host, 40);

        await EffectsAsync("cancelled", 10);
        await EffectsAsync("reminded", 20);
        // Until what was cancelled would have been due.
        await Task.Delay(1_500);
        await host.StopAsync();

        Assert.Equal(orders.Where((_, i) => i % 4 < 2).Order(), (await OrdersAsync("reminded")).Order());
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM host_effects WHERE what IN ('early', 'too late')"));
        Assert.Equal(0L, await ScalarAsync(TestSchema.In("SELECT count(*) FROM outbox.scheduled_messages")));
    }

    /// <summary>Reads a row under a lock and writes what it found, which recorded statements cannot.</summary>
    public sealed class CountInTransaction(Seen seen, Unit unit) : IHandleInTransaction<Placed>
    {
        public async ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct)
        {
            seen.Calls.Enqueue((this, unit));
            await using var read = new NpgsqlCommand("SELECT what FROM host_effects WHERE order_id = $1 FOR UPDATE", context.Connection, context.Transaction)
            {
                Parameters = { new NpgsqlParameter<Guid> { TypedValue = Guid.Empty } },
            };
            var next = int.Parse((string)(await read.ExecuteScalarAsync(ct))!, System.Globalization.CultureInfo.InvariantCulture) + 1;
            await using var write = new NpgsqlCommand("UPDATE host_effects SET what = $1 WHERE order_id = $2", context.Connection, context.Transaction)
            {
                Parameters = { new NpgsqlParameter<string> { TypedValue = $"{next}" }, new NpgsqlParameter<Guid> { TypedValue = Guid.Empty } },
            };
            await write.ExecuteNonQueryAsync(ct);
            context.Publish(new Shipped(message.Order));
        }
    }

    [Fact]
    public async Task HandlerInATransaction_LosesNoUpdateBesideOthers_AndItsEventReachesTheNext()
    {
        await ScalarAsync($"INSERT INTO host_effects VALUES ('{Guid.Empty}', '0')");
        using var host = Host(m => m.AddHandler<CountInTransaction>().AddHandler<TellCustomer>());
        await host.StartAsync();
        var orders = await PublishAsync(host, 40);

        await EffectsAsync("told", 40);
        await host.StopAsync();

        Assert.Equal("40", await ScalarAsync($"SELECT what FROM host_effects WHERE order_id = '{Guid.Empty}'"));
        Assert.Equal(orders.Order(), (await OrdersAsync("told")).Order());
        // A scope for each message.
        Assert.Equal(_seen.Calls.Count, _seen.Calls.Select(call => call.Unit).Distinct().Count());
        Assert.Empty(_seen.Calls.Select(call => (object)call.Unit!).Except(_seen.Disposed));
    }

    public sealed class Effect
    {
        public Guid OrderId { get; init; }

        public string What { get; set; } = "";
    }

    public sealed class EffectsDb(DbContextOptions<EffectsDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Effect>(effect =>
        {
            effect.ToTable("host_effects").HasKey(row => row.OrderId);
            effect.Property(row => row.OrderId).HasColumnName("order_id");
            effect.Property(row => row.What).HasColumnName("what");
        });
    }

    public sealed class CountWithEntities(EffectsDb injected, Seen seen) : IHandleInTransaction<Placed>
    {
        public async ValueTask HandleAsync(Placed message, TransactionContext context, CancellationToken ct)
        {
            var db = context.Db<EffectsDb>();
            seen.Calls.Enqueue((ReferenceEquals(db, injected), null));
            var row = await db.Set<Effect>().FromSql($"SELECT * FROM host_effects WHERE order_id = {Guid.Empty} FOR UPDATE").SingleAsync(ct);
            row.What = $"{int.Parse(row.What, System.Globalization.CultureInfo.InvariantCulture) + 1}";
            context.Publish(new Shipped(message.Order));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandlerWithAContextOfEfCore_LosesNoUpdateBesideOthers_AndItsEventReachesTheNext(bool pooled)
    {
        await ScalarAsync($"INSERT INTO host_effects VALUES ('{Guid.Empty}', '0')");
        void Configure(DbContextOptionsBuilder options) => NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(options, TestDbContextFactory.ConnectionString);
        using var host = Host(m => m.UseEntityFramework<EffectsDb>().AddHandler<CountWithEntities>().AddHandler<TellCustomer>(),
            after: services => _ = pooled ? services.AddDbContextPool<EffectsDb>(Configure) : services.AddDbContext<EffectsDb>(Configure));
        await host.StartAsync();
        var orders = await PublishAsync(host, 40);

        await EffectsAsync("told", 40);
        await host.StopAsync();

        Assert.Equal("40", await ScalarAsync($"SELECT what FROM host_effects WHERE order_id = '{Guid.Empty}'"));
        Assert.Equal(orders.Order(), (await OrdersAsync("told")).Order());
        Assert.All(_seen.Calls, call => Assert.Equal(true, call.Handler));
    }

    // A context that has cached the row would answer the second read from its cache.
    [Fact]
    public async Task HandlerWithAScopedService_GetsOneScopeForEachGroup_AndANewOneToReadAgain()
    {
        using var host = Host(m => m.AddHandler<ScopedHandler>());
        await host.StartAsync();
        await PublishAsync(host, 1);
        await EffectsAsync("scoped", 1);
        await PublishAsync(host, 60);
        await EffectsAsync("scoped", 61);
        await host.StopAsync();

        var calls = _seen.Calls.ToArray();
        Assert.NotSame(calls[0].Unit, calls[1].Unit);
        Assert.NotSame(calls[0].Handler, calls[1].Handler);
        var units = calls.Select(call => call.Unit!).Distinct().ToArray();
        // Groups of up to 16, each with one unit for all its messages.
        Assert.InRange(units.Length, 5, 61);
        Assert.Contains(calls.GroupBy(call => call.Unit), group => group.Count() > 1);
        Assert.All(calls.GroupBy(call => call.Unit), group => Assert.Single(group.Select(call => call.Handler).Distinct()));
        // And the one of the check at the start.
        Assert.Equal(units.Length + 1, _seen.Disposed.Count);
        Assert.Empty(units.Except(_seen.Disposed));
    }

    // As a DbContext does that keeps what it could not save.
    [Fact]
    public async Task HandlerThatThrows_LeavesNothingInTheScopeOfItsNeighbours()
    {
        using var host = Host(m => m.AddHandler<BreakingHandler>());
        // All before the start, so that they come in groups.
        var orders = await PublishAsync(host, 16);
        await host.StartAsync();
        await EffectsAsync("unbroken", 15);
        await host.StopAsync();

        // A second delivery of a healthy message is a counted attempt that it did not earn.
        var calls = _seen.Calls.Select(call => (Guid)call.Handler).CountBy(order => order).ToDictionary();
        Assert.All(orders.Where((_, i) => i != 0), order => Assert.Equal(1, calls[order]));
    }

    public sealed class Breakable
    {
        public bool Broken { get; set; }
    }

    [Handler(Concurrency = 1)]
    public sealed class BreakingHandler(Seen seen, Breakable state) : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct)
        {
            seen.Calls.Enqueue((message.Order, null));
            if (state.Broken) throw new InvalidOperationException("An earlier message broke this scope.");
            if (message.Number == 0)
            {
                state.Broken = true;
                throw new InvalidOperationException("This message is bad.");
            }
            context.Execute($"INSERT INTO host_effects VALUES ({message.Order}, 'unbroken')");
            return ValueTask.CompletedTask;
        }
    }

    // The provider is not validated in production.
    [Fact]
    public async Task HandlerWithoutOneOfItsServices_FailsTheStart()
    {
        using var host = Host(m => m.AddHandler<IncompleteHandler>(), environment: Environments.Production);
        Assert.Contains(nameof(IDisposable), (await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync())).Message, StringComparison.Ordinal);
    }

    public sealed class IncompleteHandler(IDisposable missing) : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct) => throw new InvalidOperationException(missing.ToString());
    }

    public class HandlerWithAMissingService(IDisposable missing) : IHandle<Placed>
    {
        public ValueTask HandleAsync(Placed message, MessageContext context, CancellationToken ct) => throw new InvalidOperationException(missing.ToString());
    }

    /// <summary>One instance, which is also a <see cref="HandlerWithAMissingService"/>.</summary>
    public sealed class DerivedHandler() : HandlerWithAMissingService(new MemoryStream()), IHandle<Shipped>
    {
        public ValueTask HandleAsync(Shipped message, MessageContext context, CancellationToken ct) => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandlerWithoutOneOfItsServices_FailsTheStart_AlsoBesideOneThatDerivesFromIt(bool derivedFirst)
    {
        using var host = Host(m => _ = derivedFirst ? m.AddHandler<DerivedHandler>().AddHandler<HandlerWithAMissingService>()
            : m.AddHandler<HandlerWithAMissingService>().AddHandler<DerivedHandler>(), environment: Environments.Production);
        Assert.Contains(nameof(IDisposable), (await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync())).Message, StringComparison.Ordinal);
    }

    // A registration with a key is for whoever asks with that key. The receivers ask without one.
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public async Task HandlerThatIsAlsoRegisteredWithAKey_IsTheOneWithoutAKey(bool unkeyed, bool keyBefore, bool keyLast)
    {
        using (var host = Host(m => m.AddHandler<SharedHandler>(), before: keyBefore ? Register : null, after: keyBefore ? null : Register))
        {
            await host.StartAsync();
            await PublishAsync(host, 3);
            await EffectsAsync("shared", 3);
            await host.StopAsync();
            if (unkeyed) Assert.Same(host.Services.GetRequiredService<SharedHandler>(), _seen.Calls.First().Handler);
        }
        Assert.Same(Assert.Single(_seen.Calls.Select(call => call.Handler).Distinct()), Assert.Single(_seen.Disposed));

        void Register(IServiceCollection services)
        {
            if (!keyLast) services.AddKeyedScoped<SharedHandler>("other");
            if (unkeyed) services.AddSingleton<SharedHandler>();
            if (keyLast) services.AddKeyedScoped<SharedHandler>("other");
        }
    }

    // Open connections of a pool that nobody disposes stay with the server until the process ends.
    [Theory]
    [InlineData("none", false, false)]
    [InlineData("none", false, true)]
    [InlineData("none", true, false)]
    [InlineData("none", true, true)]
    [InlineData("before", false, false)]
    [InlineData("before", false, true)]
    [InlineData("before", true, false)]
    [InlineData("before", true, true)]
    [InlineData("after", false, false)]
    [InlineData("after", false, true)]
    [InlineData("after", true, false)]
    [InlineData("after", true, true)]
    public async Task PoolOfTheConnectionString_EndsWithTheHost_AndNoOtherDoes(string other, bool resolved, bool asynchronously)
    {
        await using var theirs = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        void Register(IServiceCollection services) => services.AddSingleton(theirs);
        var host = Host(m => m.AddHandler<SharedHandler>(), before: other == "before" ? Register : null, after: other == "after" ? Register : null);
        var source = host.Services.GetRequiredService<MessagingDataSource>().Source;
        await host.StartAsync();
        await OpensAsync(source);
        await OpensAsync(theirs);
        if (resolved) Assert.Same(other == "none" ? source : theirs, host.Services.GetRequiredService<NpgsqlDataSource>());
        await host.StopAsync();

        if (asynchronously) await ((IAsyncDisposable)host).DisposeAsync();
        else host.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => OpensAsync(source));
        await OpensAsync(theirs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PoolOfTheCaller_OutlivesTheHost(bool asynchronously)
    {
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { IncludeFailedBatchedCommand = true });
        var host = Host(m => m.AddHandler<SharedHandler>(), source: source);
        Assert.Same(source, host.Services.GetRequiredService<MessagingDataSource>().Source);
        await host.StartAsync();
        await host.StopAsync();

        if (asynchronously) await ((IAsyncDisposable)host).DisposeAsync();
        else host.Dispose();

        await OpensAsync(source);
    }

    private static async Task OpensAsync(NpgsqlDataSource source)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        Assert.Equal(1, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task HandlerWithSingletonsOnly_IsOneInstance_DisposedWithTheHost()
    {
        using (var host = Host(m => m.AddHandler<SharedHandler>()))
        {
            await host.StartAsync();
            await PublishAsync(host, 60);
            await EffectsAsync("shared", 60);
            await host.StopAsync();
            Assert.Empty(_seen.Disposed);
        }
        Assert.Same(Assert.Single(_seen.Calls.Select(call => call.Handler).Distinct()), Assert.Single(_seen.Disposed));
    }

    // An API must be able to start while the broker is away. Wrong settings do not get better by waiting.
    [Fact]
    public async Task BrokerThatIsAwayAtTheStart_IsConnectedLater_ButAWrongPasswordFailsTheStart()
    {
        var uri = new UriBuilder(broker.ConnectionString);
        await using (var proxy = PausableTcpProxy.Start(uri.Host, uri.Port))
        {
            proxy.Cut(refuseFor: TimeSpan.FromSeconds(3));
            using var host = Host(m => m.AddHandler<SharedHandler>(), new UriBuilder(uri.Uri) { Host = "127.0.0.1", Port = proxy.Port }.Uri);
            await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await PublishAsync(host, 3);
            await EffectsAsync("shared", 3);
            await host.StopAsync();
        }
        uri.Password = "wrong";
        using var refused = Host(m => m.AddHandler<SharedHandler>(), uri.Uri);
        await Assert.ThrowsAsync<BrokerUnreachableException>(() => refused.StartAsync());
    }

    [Fact]
    public async Task HostThatNeverReachedItsBroker_StopsAtOnce()
    {
        using var host = Host(m => m.AddHandler<SharedHandler>(), new Uri("amqp://127.0.0.1:1"));
        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Message("host.unread.v1")]
    public sealed record Unread(int Number);

    // Without the exchange the broker would refuse the event and close the channel.
    [Fact]
    public async Task HostThatOnlySends_CreatesTheExchangeOfItsMessage()
    {
        await using var connection = await broker.ConnectAmqp091Async();
        await using (var channel = await connection.CreateChannelAsync()) await channel.ExchangeDeleteAsync("host.unread.v1");
        using var host = Host(m => m.AddMessage<Unread>());
        await host.StartAsync();
        await using (var open = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        await using (var transaction = await open.BeginTransactionAsync())
        {
            var outbox = host.Services.GetRequiredService<IOutbox>();
            await outbox.For(open, transaction).InsertAsync(new Unread(1), OutboxMessageIds.New());
            await outbox.CommitAsync(open, transaction);
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!await ExistsAsync())
        {
            Assert.True(DateTime.UtcNow < deadline, "No exchange in time.");
            await Task.Delay(50);
        }
        await host.StopAsync();

        async Task<bool> ExistsAsync()
        {
            // A refused passive declaration closes its channel.
            await using var channel = await connection.CreateChannelAsync();
            try { await channel.ExchangeDeclarePassiveAsync("host.unread.v1"); }
            catch (OperationInterruptedException) { return false; }
            return true;
        }
    }

    private async Task EffectsAsync(string what, long count)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while ((await OrdersAsync(what)).Count < count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not {count} times '{what}' in time.");
            await Task.Delay(20);
        }
    }

    private async Task<List<Guid>> OrdersAsync(string what)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand("SELECT order_id FROM host_effects WHERE what = $1");
        command.Parameters.AddWithValue(what);
        var orders = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) orders.Add(reader.GetGuid(0));
        return orders;
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }
}
