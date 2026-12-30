using Princz.Outbox.Test.TestUtils;
using System.Data.Common;
using System.Reflection;
using System.Text;
using System.Text.Json;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Transport.MassTransit;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// The samples of docs/guide.md for the publishing calls, copied here word for word (EverySampleOfTheGuide_IsInTheTests compares
// them), and what they promise on a real server when a save, a commit or its answer is lost, or when the work runs twice.
public sealed class PublishingGuideSampleTests(PublishingGuideSampleTests.ShopDatabases databases)
    : IClassFixture<PublishingGuideSampleTests.ShopDatabases>
{
    private const int ConsumerId = 7_811;

    private static readonly SystemTextJsonOutboxSerializer Serializer = new(new(JsonSerializerDefaults.Web));

    static PublishingGuideSampleTests()
    {
        MessageTypeHelper.Add(9961, typeof(StockTaken));
        MessageTypeHelper.Add(9962, typeof(InvoiceIssued));
        MessageTypeHelper.Add(9971, typeof(OrderPlaced));
        MessageTypeHelper.Add(9972, typeof(GenerateDailyReport));
        MessageTypeHelper.Add(9973, typeof(Reservation.StockReserved));
        MessageTypeHelper.Add(9974, typeof(Reservation.StockRejected));
        MessageTypeHelper.Add(9975, typeof(OrderCreated));
        MessageTypeHelper.Add(9976, typeof(Reservation.OrderPlaced));
    }

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    // ------------------------------------------------------------------ the application of the samples

    public sealed record OrderPlaced(Guid OrderId, decimal Total);

    public sealed record GenerateDailyReport(DateOnly Day);

    /// <summary>Raised by the order itself; stored only where the interceptor of the samples stages domain events.</summary>
    public sealed record OrderCreated(Guid OrderId);

    public sealed record NotRegistered;

    public sealed class Order : IHasDomainEvents
    {
        public Order() { }

        public Order(Guid id, decimal total)
        {
            (Id, Total) = (id, total);
            DomainEvents.Add(new OrderCreated(id));
        }

        public Guid Id { get; init; } = Guid.CreateVersion7();
        public decimal Total { get; set; }
        public List<object> DomainEvents { get; } = [];
    }

    public sealed class Invoice
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();
        public required string Number { get; init; }
    }

    public sealed class StockItem
    {
        public Guid ProductId { get; init; }
        public int Quantity { get; set; }
    }

    public sealed class JobRun
    {
        public required string Job { get; init; }
        public DateOnly Day { get; init; }   // the day that the run is planned for
    }

    /// <summary>A context of the application itself, not an OutboxDbContext. The database name selects the layout.</summary>
    public abstract class SampleDbContext(DbContextOptions options) : DbContext(options), IOutboxDbContext
    {
        public OutboxStorageLayout Layout { get; } =
            options.FindExtension<Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal.NpgsqlOptionsExtension>()!.ConnectionString!
                .Contains("shop_split", StringComparison.Ordinal) ? OutboxStorageLayout.Split : OutboxStorageLayout.SingleTable;

        public DbSet<OutboxMessageEntity> OutboxMessages { get; set; }
        public DbSet<OutboxMessageEntityType> OutboxMessageTypes { get; set; }
        public DbSet<InboxMessageEntity> InboxMessages { get; set; }
        public DbSet<Order> Orders { get; set; }
        public DbSet<Invoice> Invoices { get; set; }
        public DbSet<JobRun> JobRuns { get; set; }
        public DbSet<StockItem> Stock { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => optionsBuilder
            .ReplaceService<IModelCacheKeyFactory, KeyWithLayout>()
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) => configurationBuilder.AddOutboxConventions();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddOutboxEntities(Layout, TestSchema.Current);
            modelBuilder.Entity<Order>().Ignore(o => o.DomainEvents);
            modelBuilder.Entity<StockItem>().HasKey(s => s.ProductId);
            modelBuilder.Entity<JobRun>().HasKey(r => new { r.Job, r.Day }).HasName("pk_job_runs");
        }

        private sealed class KeyWithLayout : IModelCacheKeyFactory
        {
            public object Create(DbContext context, bool designTime) => (context.GetType(), ((SampleDbContext)context).Layout, designTime);
        }
    }

    public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : SampleDbContext(options);

    public sealed class StockDbContext(DbContextOptions<StockDbContext> options) : SampleDbContext(options);

    /// <summary>One database for each layout, with the outbox, the inbox and the tables of the samples.</summary>
    public class ShopDatabases : IAsyncLifetime
    {
        private readonly LayoutDatabases _server = new();
        private readonly Dictionary<OutboxStorageLayout, string> _connectionStrings = [];

        public string this[OutboxStorageLayout layout] => _connectionStrings[layout];

        /// <summary>The context whose model makes the tables.</summary>
        protected virtual SampleDbContext Context(string connectionString) =>
            new ShopDbContext(new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(connectionString).Options);

        public async Task InitializeAsync()
        {
            await _server.InitializeAsync();
            var server = _server.Factory(OutboxStorageLayout.SingleTable).ConnectionString;
            foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
            {
                var name = "shop_" + layout.ToString().ToLowerInvariant();
                await using (var source = NpgsqlDataSource.Create(server))
                await using (var create = source.CreateCommand($"CREATE DATABASE {name}"))
                    await create.ExecuteNonQueryAsync();
                _connectionStrings[layout] = new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
                await using var db = Context(_connectionStrings[layout]);
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync(OutboxSchema.PostCreateSql(layout, schema: TestSchema.Current));
            }
        }

        public Task DisposeAsync() => _server.DisposeAsync();
    }

    // ------------------------------------------------------------------ the samples

    public sealed class PlaceOrder(ShopDbContext db, IOutbox outbox)
    {
        public async Task HandleAsync(Order order, CancellationToken ct)
        {
            db.Orders.Add(order);
            outbox.For(db).Stage(new OrderPlaced(order.Id, order.Total));
            await db.SaveChangesAsync(ct);   // the order and the event, or neither
        }
    }

    private static async Task PlaceInOwnTransactionAsync(ShopDbContext db, IOutbox outbox, Guid orderId, decimal total, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();   // otherwise the event of a failed attempt is stored too, beside the new one
            // Create, load, change and stage everything after this line.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var order = new Order(orderId, total);
            db.Orders.Add(order);
            outbox.For(db).Stage(new OrderPlaced(order.Id, order.Total));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }, ct);   // with the token here, a cancellation also ends the wait between two attempts
    }

    private static async Task InsertAsync(NpgsqlDataSource dataSource, IOutbox outbox, Guid id, decimal total, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // ... your own statements on this transaction ...
        await outbox.For(connection, transaction).InsertAsync(new OrderPlaced(id, total), ct);
        await outbox.CommitAsync(connection, transaction, ct);   // commits, then wakes the dispatcher
    }

    private static async Task<bool> TakeStockAsync(NpgsqlConnection connection, IOutbox outbox, Guid product, int pieces, CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var batch = new NpgsqlBatch(connection, transaction);
        var takeStock = new NpgsqlBatchCommand("UPDATE stock SET quantity = quantity - $1 WHERE product = $2 AND quantity >= $1")
        {
            Parameters = { new() { Value = pieces }, new() { Value = product } },
        };
        batch.BatchCommands.Add(takeStock);
        await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(product, pieces), ct);
        if (takeStock.RecordsAffected == 0)
            return false;   // no commit: the event is rolled back with the transaction
        await outbox.CommitAsync(connection, transaction, ct);
        return true;
    }

    private static async ValueTask TakeStockInAHandlerAsync(IInboxProcessingSession session, IOutbox outbox, Guid product, int pieces,
        CancellationToken ct)
    {
        await using var batch = new NpgsqlBatch();
        var takeStock = new NpgsqlBatchCommand("UPDATE stock SET quantity = quantity - $1 WHERE product = $2 AND quantity >= $1")
        {
            Parameters = { new() { Value = pieces }, new() { Value = product } },
        };
        batch.BatchCommands.Add(takeStock);
        await outbox.For(session, batch).ExecuteAndInsertAsync(new StockTaken(product, pieces), ct);
        if (takeStock.RecordsAffected == 0)
            throw new InvalidOperationException("The stock changed.");   // returning would commit the event; throwing rolls it back
    }

    private static async Task RunDailyReportAsync(ShopDbContext db, IOutbox outbox, DateOnly day, CancellationToken ct)
    {
        db.JobRuns.Add(new JobRun { Job = "daily-report", Day = day });
        outbox.For(db).Stage(new GenerateDailyReport(day));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "pk_job_runs" })
        {
            // Already done. Without this line every later save on this context fails in the same way and looks "already done" too.
            db.ChangeTracker.Clear();
        }
    }

    public interface IIntegrationEvents { void Add<T>(T message) where T : notnull; }         // application layer

    public sealed class IntegrationEvents(ShopDbContext db, IOutbox outbox) : IIntegrationEvents   // infrastructure
    {
        public void Add<T>(T message) where T : notnull => outbox.For(db).Stage(message);
    }

    public interface IHasDomainEvents { List<object> DomainEvents { get; } }   // not mapped: Ignore(o => o.DomainEvents)

    public sealed class DomainEventsInterceptor(IOutbox outbox) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            StageEvents(eventData.Context!);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            StageEvents(eventData.Context!);
            return ValueTask.FromResult(result);
        }

        private void StageEvents(DbContext db)
        {
            foreach (var entity in db.ChangeTracker.Entries<IHasDomainEvents>().Select(e => e.Entity).ToList())
            {
                while (entity.DomainEvents.Count > 0)
                {
                    outbox.For(db).Stage(entity.DomainEvents[0]);
                    entity.DomainEvents.RemoveAt(0);   // a tracked row now: a repeated save must not stage it again
                }
            }
        }
    }

    public sealed class IssueInvoice(ShopDbContext db, IIntegrationEvents events)
    {
        public void Handle(string number)
        {
            db.Invoices.Add(new Invoice { Number = number });
            events.Add(new InvoiceIssued(number));
        } // no commit here: the inbox saves and commits
    }

    private static async Task DeliverOnTheSharedContextAsync(ServiceProvider provider, Guid messageId, string number, ILogger logger,
        CancellationToken ct)
    {
        await using var scope = provider.CreateAsyncScope();   // one for each delivery
        var inbox = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
        var handler = scope.ServiceProvider.GetRequiredService<IssueInvoice>();
        await InboxProcessor.ProcessAsync(inbox, messageId, InboxConsumerId.Of(typeof(IssueInvoice)),
            static (state, _, _) =>
            {
                state.handler.Handle(state.number);
                return ValueTask.CompletedTask;
            }, (handler, number), logger, ct);
        // Acknowledge the delivery here.
    }

    /// <summary>"Change data and publish an event in an EF Core handler", with messages of its own.</summary>
    public static class Reservation
    {
        public sealed record OrderPlaced(Guid OrderId, Guid ProductId, int Quantity) : IOutboxEvent
        {
            public Guid OutboxMessageId { get; init; } = OutboxMessageIds.New();
        }

        public sealed record StockReserved(Guid OrderId);

        public sealed record StockRejected(Guid OrderId);

        public static void Register(IServiceCollection services, string connectionString)
        {
            services.AddOutboxWriter(o => o.Serializer = new SystemTextJsonOutboxSerializer(new(JsonSerializerDefaults.Web)));
            services.AddDbContextFactory<StockDbContext>((sp, options) => options.UseNpgsql(connectionString).UseOutbox(sp));
            services.AddInboxServices<StockDbContext>();
        }

        public sealed class OrderPlacedConsumer(IInboxRepository inbox, IOutbox outbox, ILogger<InboxConsumer<OrderPlaced>> logger)
            : InboxConsumer<OrderPlaced>(inbox, logger)
        {
            protected override async Task ConsumeMessage(OrderPlaced message, IInboxProcessingSession session, CancellationToken ct)
            {
                var db = session.GetDbContext<StockDbContext>();
                // The statement decides. Two orders for the last piece wait for each other, and the second one changes no row.
                var changed = await db.Stock
                    .Where(s => s.ProductId == message.ProductId && s.Quantity >= message.Quantity)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.Quantity, s => s.Quantity - message.Quantity), ct);

                if (changed == 1)
                    outbox.For(db).Stage(new StockReserved(message.OrderId));
                else
                    outbox.For(db).Stage(new StockRejected(message.OrderId));
            } // the consumer saves and commits; do not commit here
        }

        /// <summary>The two members of a delivery that the consumer reads.</summary>
        public class Delivery : DispatchProxy
        {
            private OrderPlaced _message = null!;

            public static ConsumeContext<OrderPlaced> Of(OrderPlaced message)
            {
                var context = Create<ConsumeContext<OrderPlaced>, Delivery>();
                ((Delivery)(object)context)._message = message;
                return context;
            }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
            {
                "get_Message" => _message,
                "get_CancellationToken" => CancellationToken.None,
                _ => throw new NotSupportedException(targetMethod?.Name),
            };
        }
    }

    private static void RegisterStandalone(IServiceCollection services, NpgsqlDataSource? dataSource)
    {
        if (dataSource is null)
        {
            services.AddStandaloneOutbox<ShopDbContext>();    // EF Core; the table layout comes from the model
            return;
        }
        services.AddTestSchema();
        services.AddStandaloneOutbox(dataSource);         // Npgsql; with Split tables call AddOutboxStorageLayout too
    }

    // ------------------------------------------------------------------ hosts, faults and counts

    private enum Fault { BeforeTheCommit, LostAnswer }

    /// <summary>Fails one commit with a transient error, before it is sent or after the server has committed.</summary>
    private sealed class FailOneCommit(Fault fault) : DbTransactionInterceptor
    {
        private int _left = 1;

        private void Reach(Fault at)
        {
            if (at == fault && Interlocked.Exchange(ref _left, 0) == 1) throw new NpgsqlException("The connection is lost.", new IOException());
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Reach(Fault.BeforeTheCommit);
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Reach(Fault.LostAnswer);
            return Task.CompletedTask;
        }
    }

    /// <summary>The registration of the samples. A fault or a retrying strategy adds to the options of the same context.</summary>
    private ServiceProvider Host(OutboxStorageLayout layout, bool retry = false, Fault? fault = null, bool domainEvents = false,
        Action<IServiceCollection>? more = null)
    {
        var connectionString = databases[layout];
        var services = new ServiceCollection();
        services.AddOutboxWriter(o => o.Serializer = Serializer);
        services.AddTestSchema();
        services.AddOutboxStorageLayout(layout);
        if (domainEvents)
        {
            services.AddDbContext<ShopDbContext>((sp, o) => o.UseNpgsql(connectionString)
                .AddInterceptors(new DomainEventsInterceptor(sp.GetRequiredService<IOutbox>()))
                .UseOutbox(sp));   // after the interceptor that stages
        }
        else
        {
            services.AddDbContext<ShopDbContext>((sp, o) => o.UseNpgsql(connectionString).UseOutbox(sp));
            services.AddInboxServicesOnSharedContext<ShopDbContext>();
            services.AddScoped<IIntegrationEvents, IntegrationEvents>();
            services.AddScoped<IssueInvoice>();
        }
        services.AddScoped<PlaceOrder>();
        FailOneCommit? fail = fault is { } f ? new(f) : null;
        services.ConfigureDbContext<ShopDbContext>(o =>
        {
            if (fail is not null) o.AddInterceptors(fail);
            if (retry) o.UseNpgsql(n => n.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(20), null));
        });
        more?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private ShopDbContext Observer(OutboxStorageLayout layout) =>
        new(new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(databases[layout]).Options);

    /// <summary>The stored events of type <typeparamref name="T"/> that <paramref name="match"/> picks.</summary>
    private async Task<int> EventsAsync<T>(OutboxStorageLayout layout, Func<T, bool> match)
    {
        await using var db = Observer(layout);
        var typeId = MessageTypeHelper.GetIdFromType<T>();
        var rows = await db.OutboxMessages.AsNoTracking().Where(m => m.TypeId == typeId).ToListAsync();
        return rows.Count(row => match((T)Serializer.Deserialize(row.Content, typeof(T), row.ContentFormat, row.ContentEncoding)!));
    }

    private async Task<(int Orders, int Events)> OrderAsync(OutboxStorageLayout layout, Order order)
    {
        await using var db = Observer(layout);
        return (await db.Orders.CountAsync(o => o.Id == order.Id), await EventsAsync<OrderPlaced>(layout, e => e.OrderId == order.Id));
    }

    private async Task<(int Invoices, int Events, int Markers)> InvoiceAsync(OutboxStorageLayout layout, string number, Guid messageId)
    {
        await using var db = Observer(layout);
        return (await db.Invoices.CountAsync(i => i.Number == number), await EventsAsync<InvoiceIssued>(layout, e => e.Number == number),
            await db.InboxMessages.CountAsync(m => m.MessageId == messageId));
    }

    private static string NewNumber() => Guid.CreateVersion7().ToString("N");

    // ------------------------------------------------------------------ publishing

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PlaceOrder_StoresTheOrderAndItsEvent(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout);
        await using var scope = provider.CreateAsyncScope();
        var order = new Order { Total = 10m };

        await scope.ServiceProvider.GetRequiredService<PlaceOrder>().HandleAsync(order, default);

        Assert.Equal((1, 1), await OrderAsync(layout, order));
    }

    // The strategy repeats the save by itself. After a lost answer the repeat fails on a key: the order is stored, once, although
    // the caller gets a duplicate key error.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task ARetriedCommit_StoresTheOrderAndItsEventOnce(OutboxStorageLayout layout, bool ownTransaction)
    {
        foreach (var fault in Enum.GetValues<Fault>())
        {
            await using var provider = Host(layout, retry: true, fault);
            await using var scope = provider.CreateAsyncScope();
            var order = new Order { Total = 10m };
            var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
            var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
            if (ownTransaction) outbox.For(db).Stage(new OrderPlaced(order.Id, 1m));   // a used context: Clear() drops this event

            var error = await Record.ExceptionAsync(() => ownTransaction
                ? PlaceInOwnTransactionAsync(db, outbox, order.Id, order.Total, default)
                : scope.ServiceProvider.GetRequiredService<PlaceOrder>().HandleAsync(order, default));

            Assert.Equal((1, 1), await OrderAsync(layout, order));
            if (fault == Fault.BeforeTheCommit)
            {
                Assert.Null(error);
                continue;
            }
            var duplicate = Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(error).InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            if (ownTransaction) Assert.Equal("PK_Orders", duplicate.ConstraintName);
        }
    }

    // An order object gives its events away in the first attempt, so the sample must create the order in each attempt.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ARetriedOwnTransaction_WithTheDomainEventsInterceptor_KeepsTheEventsOfTheOrder(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout, retry: true, Fault.BeforeTheCommit, domainEvents: true);
        await using var scope = provider.CreateAsyncScope();
        var order = new Order();

        await PlaceInOwnTransactionAsync(scope.ServiceProvider.GetRequiredService<ShopDbContext>(),
            scope.ServiceProvider.GetRequiredService<IOutbox>(), order.Id, 10m, default);

        Assert.Equal((1, 1), await OrderAsync(layout, order));
        Assert.Equal(1, await EventsAsync<OrderCreated>(layout, e => e.OrderId == order.Id));
    }

    // Why the guide says AnyAsync: after a save that stored nothing, the context still holds the order.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AfterAFailedSave_FindAsyncReturnsAnOrderThatIsNotStored_AnyAsyncDoesNot(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout, fault: Fault.BeforeTheCommit);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var order = new Order();
        Assert.NotNull(await Record.ExceptionAsync(() => scope.ServiceProvider.GetRequiredService<PlaceOrder>().HandleAsync(order, default)));

        Assert.NotNull(await db.Orders.FindAsync(order.Id));
        Assert.False(await db.Orders.AnyAsync(o => o.Id == order.Id));
    }

    // Pins the limit that the guide names: Clear() runs in the first attempt too.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task AnEntityLoadedBeforeTheStrategy_IsNotSaved_ButItsEventIs(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout, retry: true);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
        var order = new Order { Total = 1m };
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync();
            order.Total = 2m;
            outbox.For(db).Stage(new OrderPlaced(order.Id, order.Total));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });

        await using var observer = Observer(layout);
        Assert.Equal(1m, (await observer.Orders.SingleAsync(o => o.Id == order.Id)).Total);
        Assert.Equal((1, 1), await OrderAsync(layout, order));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheNpgsqlSamples_CommitTheEventWithTheStatements_OrNothing(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout);
        var outbox = provider.GetRequiredService<IOutbox>();
        await using var source = NpgsqlDataSource.Create(databases[layout]);
        var order = new Order();
        await InsertAsync(source, outbox, order.Id, 10m, default);
        Assert.Equal((0, 1), await OrderAsync(layout, order));

        var product = await NewStockAsync(source, 3);
        await using (var connection = await source.OpenConnectionAsync())
        {
            Assert.True(await TakeStockAsync(connection, outbox, product, 2, default));
            Assert.False(await TakeStockAsync(connection, outbox, product, 2, default));
        }
        Assert.Equal(1, await EventsAsync<StockTaken>(layout, e => e.Product == product));

        // The same statement in a handler: a refusal throws, so neither the marker nor the event is stored.
        var inbox = new NpgsqlInboxRepository(source, schema: TestSchema.Current);
        Task DeliverAsync(int pieces) => InboxProcessor.ProcessAsync(inbox, Guid.CreateVersion7(), ConsumerId,
            static (state, session, ct) => TakeStockInAHandlerAsync(session, state.outbox, state.product, state.pieces, ct),
            (outbox, product, pieces), NullLogger.Instance).AsTask();
        await DeliverAsync(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DeliverAsync(1));
        Assert.Equal(2, await EventsAsync<StockTaken>(layout, e => e.Product == product));
    }

    private static async Task<Guid> NewStockAsync(NpgsqlDataSource source, int quantity)
    {
        var product = Guid.CreateVersion7();
        await using var create = source.CreateCommand("CREATE TABLE IF NOT EXISTS stock (product uuid PRIMARY KEY, quantity int NOT NULL)");
        await create.ExecuteNonQueryAsync();
        await using var insert = source.CreateCommand("INSERT INTO stock VALUES ($1, $2)");
        insert.Parameters.AddWithValue(product);
        insert.Parameters.AddWithValue(quantity);
        await insert.ExecuteNonQueryAsync();
        return product;
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    public async Task TheStandaloneRegistrations_StoreAMessage(OutboxStorageLayout layout, bool efCore)
    {
        await using var source = NpgsqlDataSource.Create(databases[layout]);
        var connectionString = databases[layout];
        var services = new ServiceCollection();
        services.AddOutboxWriter(o => o.Serializer = Serializer);
        services.AddTestSchema();
        services.AddOutboxStorageLayout(layout);
        services.AddDbContext<ShopDbContext>((sp, o) => o.UseNpgsql(connectionString).UseOutbox(sp));
        RegisterStandalone(services, efCore ? null : source);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var number = NewNumber();

        await provider.GetRequiredService<IStandaloneOutbox>().PublishInNewTransactionAsync(new InvoiceIssued(number));

        Assert.Equal(1, await EventsAsync<InvoiceIssued>(layout, e => e.Number == number));
    }

    // ------------------------------------------------------------------ the scheduled job

    private static int _day;

    /// <summary>A day that no other test uses.</summary>
    private static DateOnly NewDay() => new DateOnly(2030, 1, 1).AddDays(Interlocked.Increment(ref _day));

    private async Task<(int Runs, int Events)> RunsAsync(OutboxStorageLayout layout, DateOnly day)
    {
        await using var db = Observer(layout);
        return (await db.JobRuns.CountAsync(r => r.Day == day), await EventsAsync<GenerateDailyReport>(layout, e => e.Day == day));
    }

    // Without Clear() the second run would fail on the first one's row, look done, and its report would be missing.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TwoRunsOnOneContext_TheFirstOneAlreadyDone_TheSecondIsStored(OutboxStorageLayout layout)
    {
        DateOnly first = NewDay(), second = NewDay();
        await using var provider = Host(layout);
        var outbox = provider.GetRequiredService<IOutbox>();
        await using (var earlier = provider.CreateAsyncScope())
            await RunDailyReportAsync(earlier.ServiceProvider.GetRequiredService<ShopDbContext>(), outbox, first, default);

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        await RunDailyReportAsync(db, outbox, first, default);
        await RunDailyReportAsync(db, outbox, second, default);

        Assert.Equal((1, 1), await RunsAsync(layout, first));
        Assert.Equal((1, 1), await RunsAsync(layout, second));

        // A run that this context itself has stored is refused before anything is staged.
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunDailyReportAsync(db, outbox, second, default));
        await db.SaveChangesAsync();
        Assert.Equal((1, 1), await RunsAsync(layout, second));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheSameRunOnEightServersAtOnce_IsStoredOnce(OutboxStorageLayout layout)
    {
        var day = NewDay();
        await using var provider = Host(layout);
        var outbox = provider.GetRequiredService<IOutbox>();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var scope = provider.CreateAsyncScope();
            await RunDailyReportAsync(scope.ServiceProvider.GetRequiredService<ShopDbContext>(), outbox, day, default);
        }));

        Assert.Equal((1, 1), await RunsAsync(layout, day));
    }

    // The commit fails or its answer is lost, with and without a strategy that repeats the save. Whatever the job reports, the
    // next run on a new context leaves one run row and one report.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task AnUnknownCommitOfTheJob_IsNotHidden_AndTheNextRunLeavesOneReport(OutboxStorageLayout layout, bool retry)
    {
        foreach (var fault in Enum.GetValues<Fault>())
        {
            var day = NewDay();
            await using var provider = Host(layout, retry, fault);
            var outbox = provider.GetRequiredService<IOutbox>();

            Exception? error;
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
                error = await Record.ExceptionAsync(() => RunDailyReportAsync(db, outbox, day, default));
            }
            // Without a strategy the error leaves the job. The job may say "done" only for a run that is stored.
            if (!retry) Assert.NotNull(error);
            var stored = await RunsAsync(layout, day);
            Assert.Equal(retry || fault == Fault.LostAnswer ? (1, 1) : (0, 0), stored);

            await using (var scope = provider.CreateAsyncScope())
                await RunDailyReportAsync(scope.ServiceProvider.GetRequiredService<ShopDbContext>(), outbox, day, default);
            Assert.Equal((1, 1), await RunsAsync(layout, day));
        }
    }

    // ------------------------------------------------------------------ layers

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheLayeredAdapter_StagesOnTheContextOfTheScope(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var order = new Order();
        db.Orders.Add(order);
        scope.ServiceProvider.GetRequiredService<IIntegrationEvents>().Add(new OrderPlaced(order.Id, order.Total));
        Assert.Equal((0, 0), await OrderAsync(layout, order));

        await db.SaveChangesAsync();

        Assert.Equal((1, 1), await OrderAsync(layout, order));
    }

    // A failed save keeps the staged row, and the entity has given its event away: the repeated save stores one event.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task TheDomainEvents_AreStoredOnceWithTheirEntity_AlsoWhenTheSaveIsRepeated(OutboxStorageLayout layout, bool byTheStrategy)
    {
        await using var provider = Host(layout, retry: byTheStrategy, Fault.BeforeTheCommit, domainEvents: true);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var order = new Order();
        order.DomainEvents.Add(new OrderPlaced(order.Id, order.Total));
        db.Orders.Add(order);

        if (!byTheStrategy)
        {
            Assert.NotNull(await Record.ExceptionAsync(() => db.SaveChangesAsync()));
            Assert.Equal((0, 0), await OrderAsync(layout, order));
        }
        await db.SaveChangesAsync();

        Assert.Equal((1, 1), await OrderAsync(layout, order));
    }

    // The first event is staged when the second one throws. It is a tracked row then, and no longer on the list.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ADomainEventThatCannotBeStaged_FailsTheSave_AndTheNextSaveStoresTheOthersOnce(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout, domainEvents: true);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var order = new Order { DomainEvents = { new NotRegistered() } };
        order.DomainEvents.Insert(0, new OrderPlaced(order.Id, 0m));
        db.Orders.Add(order);

        Assert.NotNull(await Record.ExceptionAsync(() => db.SaveChangesAsync()));
        Assert.NotNull(await Record.ExceptionAsync(() => db.SaveChangesAsync()));
        Assert.Equal((0, 0), await OrderAsync(layout, order));
        Assert.Contains(order.DomainEvents, e => e is NotRegistered);   // not lost: the event that failed is still there
        order.DomainEvents.RemoveAll(e => e is NotRegistered);
        await db.SaveChangesAsync();

        Assert.Equal((1, 1), await OrderAsync(layout, order));
    }

    // Pins the limit that the guide names: an object that is added again after Clear() has no events any more.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task TheDomainEvents_NeedANewObjectForEachAttempt(OutboxStorageLayout layout, bool newObject)
    {
        await using var provider = Host(layout, retry: true, Fault.BeforeTheCommit, domainEvents: true);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var id = Guid.CreateVersion7();
        Order NewOrder() => new() { Id = id, DomainEvents = { new OrderPlaced(id, 0m) } };
        var order = NewOrder();

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Orders.Add(newObject ? NewOrder() : order);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });

        Assert.Equal((1, newObject ? 1 : 0), await OrderAsync(layout, order));
    }

    // ------------------------------------------------------------------ the advice for tests

    [Fact]
    public async Task ATestOfStagedEvents_NeedsNoDatabase()
    {
        var services = new ServiceCollection();
        services.AddOutboxWriter(o => o.Serializer = Serializer);
        services.AddTestSchema();
        services.AddDbContext<ShopDbContext>((sp, o) => o.UseNpgsql("Host=no-server.invalid").UseOutbox(sp));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var outbox = provider.GetRequiredService<IOutbox>();
        var serializer = provider.GetRequiredService<IOutboxSerializer>();
        var orderId = Guid.CreateVersion7();

        new IntegrationEvents(db, outbox).Add(new OrderPlaced(orderId, 10m));

        var row = Assert.Single(db.ChangeTracker.Entries<OutboxMessageEntity>()).Entity;
        Assert.Equal(MessageTypeHelper.GetIdFromType<OrderPlaced>(), row.TypeId);
        Assert.Equal(new OrderPlaced(orderId, 10m), serializer.Deserialize(row.Content, typeof(OrderPlaced), row.ContentFormat, row.ContentEncoding));
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, "outbox.outbox_messages")]
    [InlineData(OutboxStorageLayout.Split, "outbox.outbox_message_records")]
    public async Task ATestOfInsertedEvents_ReadsThemInItsTransaction_AndLeavesNothing(OutboxStorageLayout layout, string table)
    {
        table = TestSchema.In(table);
        await using var provider = Host(layout);
        var outbox = provider.GetRequiredService<IOutbox>();
        await using var source = NpgsqlDataSource.Create(databases[layout]);
        await using var connection = await source.OpenConnectionAsync();
        var product = Guid.CreateVersion7();
        var ct = CancellationToken.None;

        await using var transaction = await connection.BeginTransactionAsync(ct);
        var eventId = await outbox.For(connection, transaction).InsertAsync(new StockTaken(product, 2), ct);   // the code under test

        await using var stored = new NpgsqlCommand($"SELECT type_id FROM {table} WHERE id = $1", connection, transaction);
        stored.Parameters.AddWithValue(eventId);
        Assert.Equal(MessageTypeHelper.GetIdFromType<StockTaken>(), await stored.ExecuteScalarAsync(ct));
        await transaction.RollbackAsync(ct);

        Assert.Equal(0, await EventsAsync<StockTaken>(layout, e => e.Product == product));
    }

    // ------------------------------------------------------------------ inbox handlers

    /// <summary>The three kinds of inbox: on the scope's context, on a context of its own, and on Npgsql.</summary>
    public enum Inbox { Shared, Own, Npgsql }

    public static TheoryData<OutboxStorageLayout, Inbox> LayoutsAndInboxes()
    {
        var data = new TheoryData<OutboxStorageLayout, Inbox>();
        foreach (var inbox in Enum.GetValues<Inbox>())
        {
            data.Add(OutboxStorageLayout.SingleTable, inbox);
            data.Add(OutboxStorageLayout.Split, inbox);
        }
        return data;
    }

    /// <summary>One delivery in a scope of its own. Its handler issues the invoice, then calls <paramref name="then"/>.</summary>
    private async Task DeliverAsync(ServiceProvider provider, OutboxStorageLayout layout, Inbox kind, Guid messageId, string number,
        Func<Task>? then = null)
    {
        await using var scope = provider.CreateAsyncScope();
        var outbox = provider.GetRequiredService<IOutbox>();
        await using var source = NpgsqlDataSource.Create(databases[layout]);
        var own = kind == Inbox.Own ? new EFCoreInboxRepository<ShopDbContext>(
            ActivatorUtilities.CreateInstance<ShopDbContext>(scope.ServiceProvider)) : null;
        await using var ownContext = own;
        var inbox = kind switch
        {
            Inbox.Shared => scope.ServiceProvider.GetRequiredService<IInboxRepository>(),
            Inbox.Own => own!,
            _ => new NpgsqlInboxRepository(source, schema: TestSchema.Current),
        };
        await InboxProcessor.ProcessAsync(inbox, messageId, ConsumerId, async (_, session, ct) =>
        {
            if (kind == Inbox.Npgsql)
            {
                await using var insert = new NpgsqlCommand("""INSERT INTO "Invoices" ("Id", "Number") VALUES ($1, $2)""",
                    (NpgsqlConnection)session.Transaction.Connection!, (NpgsqlTransaction)session.Transaction);
                insert.Parameters.AddWithValue(Guid.CreateVersion7());
                insert.Parameters.AddWithValue(number);
                await insert.ExecuteNonQueryAsync(ct);
                await outbox.For(session).InsertAsync(new InvoiceIssued(number), ct);
            }
            else if (kind == Inbox.Shared)
            {
                scope.ServiceProvider.GetRequiredService<IssueInvoice>().Handle(number);
                Assert.Same(scope.ServiceProvider.GetRequiredService<ShopDbContext>(), session.GetDbContext<ShopDbContext>());
            }
            else
            {
                var db = session.GetDbContext<ShopDbContext>();
                db.Invoices.Add(new Invoice { Number = number });
                outbox.For(db).Stage(new InvoiceIssued(number));
            }
            if (then is not null) await then();
        }, 0, NullLogger.Instance);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheSampleOfTheSharedContext_CommitsAllTogether_AndARepeatedDeliveryPublishesNothing(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout);
        var (messageId, number) = (Guid.CreateVersion7(), NewNumber());
        for (var delivery = 0; delivery < 2; delivery++)
        {
            await DeliverOnTheSharedContextAsync(provider, messageId, number, NullLogger.Instance, default);
            Assert.Equal((1, 1, 1), await InvoiceAsync(layout, number, messageId));
        }
    }

    // The handler fails after its work, or between two saves of its own. Nothing of the attempt is stored, and the redelivery
    // stores everything once; a further one publishes nothing.
    [Theory]
    [MemberData(nameof(LayoutsAndInboxes))]
    public async Task AFailedHandler_StoresNothing_AndTheRedeliveryStoresOnce(OutboxStorageLayout layout, Inbox kind)
    {
        foreach (var savesItself in kind == Inbox.Shared ? new[] { false, true } : [false])
        {
            await using var provider = Host(layout);
            var (messageId, number, calls) = (Guid.CreateVersion7(), NewNumber(), 0);
            await using (var scope = provider.CreateAsyncScope())
            {
                await Assert.ThrowsAsync<TimeoutException>(() => InboxFailsAsync(scope.ServiceProvider));
                // The context is empty after the failed attempt, so a later save of the scope stores nothing of it.
                await scope.ServiceProvider.GetRequiredService<ShopDbContext>().SaveChangesAsync();
            }
            Assert.Equal((0, 0, 0), await InvoiceAsync(layout, number, messageId));

            for (var delivery = 0; delivery < 2; delivery++)
            {
                await DeliverAsync(provider, layout, kind, messageId, number, () => { calls++; return Task.CompletedTask; });
                Assert.Equal((1, 1, 1), await InvoiceAsync(layout, number, messageId));
            }
            Assert.Equal(1, calls);

            async Task InboxFailsAsync(IServiceProvider services)
            {
                if (!savesItself)
                {
                    await DeliverAsync(provider, layout, kind, messageId, number, () => throw new TimeoutException("The handler fails."));
                    return;
                }
                await InboxProcessor.ProcessAsync(services.GetRequiredService<IInboxRepository>(), messageId, ConsumerId,
                    async (_, session, ct) =>
                    {
                        var handler = services.GetRequiredService<IssueInvoice>();
                        handler.Handle(number);
                        await services.GetRequiredService<ShopDbContext>().SaveChangesAsync(ct);
                        handler.Handle(number);
                        throw new TimeoutException("The handler fails between two saves.");
                    }, 0, NullLogger.Instance);
            }
        }
    }

    // B5: an inbox session keeps the original error. Unacknowledged, the message comes again and finds the marker, or does the
    // work when nothing was stored.
    [Theory]
    [MemberData(nameof(LayoutsAndInboxes))]
    public async Task AnUnknownCommitOfTheInbox_KeepsItsError_AndTheRedeliveryLeavesOneOfEach(OutboxStorageLayout layout, Inbox kind)
    {
        foreach (var fault in Enum.GetValues<Fault>())
        {
            var (messageId, number) = (Guid.CreateVersion7(), NewNumber());
            await using var provider = Host(layout, fault: kind == Inbox.Npgsql ? null : fault);

            var error = await Record.ExceptionAsync(() => kind == Inbox.Npgsql
                ? NpgsqlDeliveryThroughAProxyAsync(provider, layout, messageId, number, fault)
                : DeliverAsync(provider, layout, kind, messageId, number));

            Assert.IsAssignableFrom<NpgsqlException>(error);
            var expected = fault == Fault.LostAnswer ? (1, 1, 1) : (0, 0, 0);
            Assert.Equal(expected, await InvoiceAsync(layout, number, messageId));
            await DeliverAsync(provider, layout, kind, messageId, number);
            Assert.Equal((1, 1, 1), await InvoiceAsync(layout, number, messageId));
        }
    }

    /// <summary>A real lost connection at the COMMIT of the Npgsql session: before it is sent, or before its answer arrives.</summary>
    private async Task NpgsqlDeliveryThroughAProxyAsync(ServiceProvider provider, OutboxStorageLayout layout, Guid messageId, string number,
        Fault fault)
    {
        var cs = new NpgsqlConnectionStringBuilder(databases[layout]);
        await using var proxy = TestUtils.PausableTcpProxy.Start(cs.Host!, cs.Port);
        (cs.Host, cs.Port, cs.MaxPoolSize) = ("127.0.0.1", proxy.Port, 1);
        await using var source = NpgsqlDataSource.Create(cs.ConnectionString);
        var inbox = new NpgsqlInboxRepository(source, schema: TestSchema.Current);
        var outbox = provider.GetRequiredService<IOutbox>();
        // The first delivery prepares the statements of the commit on the one connection.
        await InboxProcessor.ProcessAsync(inbox, Guid.CreateVersion7(), ConsumerId,
            static (_, _, _) => ValueTask.CompletedTask, 0, NullLogger.Instance);
        await InboxProcessor.ProcessAsync(inbox, messageId, ConsumerId, async (_, session, ct) =>
        {
            await using var insert = new NpgsqlCommand("""INSERT INTO "Invoices" ("Id", "Number") VALUES ($1, $2)""",
                (NpgsqlConnection)session.Transaction.Connection!, (NpgsqlTransaction)session.Transaction);
            insert.Parameters.AddWithValue(Guid.CreateVersion7());
            insert.Parameters.AddWithValue(number);
            await insert.ExecuteNonQueryAsync(ct);
            await outbox.For(session).InsertAsync(new InvoiceIssued(number), ct);
            if (fault == Fault.LostAnswer) proxy.CutServerAfter(0);
            else proxy.Cut();
        }, 0, NullLogger.Instance);
    }

    // The strategy runs the claim and the handler again on the same context, in one delivery that ends without an error.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheSharedContext_UnderARetryingStrategy_StoresOneOfEach(OutboxStorageLayout layout)
    {
        foreach (var fault in Enum.GetValues<Fault>())
        {
            await using var provider = Host(layout, retry: true, fault);
            var (messageId, number, calls) = (Guid.CreateVersion7(), NewNumber(), 0);

            await DeliverAsync(provider, layout, Inbox.Shared, messageId, number, () => { calls++; return Task.CompletedTask; });

            Assert.Equal(fault == Fault.LostAnswer ? 1 : 2, calls);
            Assert.Equal((1, 1, 1), await InvoiceAsync(layout, number, messageId));
        }
    }

    public enum Before { ALoadedEntity, AStagedEvent, APendingEvent, AnEarlierMessage }

    public static TheoryData<OutboxStorageLayout, Before, bool> LayoutsAndWorkBeforeTheClaim()
    {
        var data = new TheoryData<OutboxStorageLayout, Before, bool>();
        foreach (var before in Enum.GetValues<Before>())
        {
            foreach (var retry in new[] { false, true })
            {
                data.Add(OutboxStorageLayout.SingleTable, before, retry);
                data.Add(OutboxStorageLayout.Split, before, retry);
            }
        }
        return data;
    }

    // It can be out of date, and a second attempt would work on a context that has lost all this, without an error.
    [Theory]
    [MemberData(nameof(LayoutsAndWorkBeforeTheClaim))]
    public async Task TheSharedContext_RefusesAContextThatIsInUse(OutboxStorageLayout layout, Before before, bool retry)
    {
        await using var provider = Host(layout, retry: retry);
        var stored = await StoredOrderAsync(layout);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDbContext>();
        var inbox = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
        var (messageId, number) = (Guid.CreateVersion7(), NewNumber());
        Task DeliverAsync(Guid id) => InboxProcessor.ProcessAsync(inbox, id, ConsumerId, (_, _, _) =>
        {
            scope.ServiceProvider.GetRequiredService<IssueInvoice>().Handle(number);
            return ValueTask.CompletedTask;
        }, 0, NullLogger.Instance).AsTask();
        switch (before)
        {
            case Before.ALoadedEntity: await db.Orders.SingleAsync(o => o.Id == stored.Id); break;
            case Before.AStagedEvent: provider.GetRequiredService<IOutbox>().For(db).Stage(new OrderPlaced(stored.Id, 0m)); break;
            case Before.APendingEvent:
                OutboxSaveChangesInterceptor.AddPendingMessage(db, new Reservation.OrderPlaced(stored.Id, stored.Id, 1));
                break;
            default: await DeliverAsync(Guid.CreateVersion7()); break;
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DeliverAsync(messageId));

        Assert.Contains("before the claim", error.Message, StringComparison.Ordinal);
        var earlier = before == Before.AnEarlierMessage ? 1 : 0;
        Assert.Equal((earlier, earlier, 0), await InvoiceAsync(layout, number, messageId));
    }

    private async Task<Order> StoredOrderAsync(OutboxStorageLayout layout)
    {
        var order = new Order { Total = 1m };
        await using var seed = Observer(layout);
        seed.Orders.Add(order);
        await seed.SaveChangesAsync();
        return order;
    }

    private async Task<decimal> TotalAsync(OutboxStorageLayout layout, Order order)
    {
        await using var db = Observer(layout);
        return (await db.Orders.SingleAsync(o => o.Id == order.Id)).Total;
    }

    /// <summary>A scoped repository that keeps what it has loaded.</summary>
    public sealed class KeepingRepository(ShopDbContext db)
    {
        private Order? _order;

        public async Task<Order> GetAsync(Guid id, CancellationToken ct) => _order ??= await db.Orders.SingleAsync(o => o.Id == id, ct);
    }

    // Pins the limit that the guide names. The strategy repeats the handler in the same scope, and the repository hands out the
    // detached order of the first attempt. A redelivery in a scope of its own, which the guide recommends, loses nothing.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    public async Task ARepositoryThatKeepsAnEntity_LosesItsChangeUnderTheStrategy_NotWithARedelivery(OutboxStorageLayout layout, bool retry)
    {
        await using var provider = Host(layout, retry, Fault.BeforeTheCommit, more: s => s.AddScoped<KeepingRepository>());
        var order = await StoredOrderAsync(layout);
        var messageId = Guid.CreateVersion7();
        async Task DeliverAsync()
        {
            await using var scope = provider.CreateAsyncScope();
            await InboxProcessor.ProcessAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), messageId, ConsumerId,
                async (_, _, ct) =>
                {
                    var loaded = await scope.ServiceProvider.GetRequiredService<KeepingRepository>().GetAsync(order.Id, ct);
                    loaded.Total = 2m;
                    scope.ServiceProvider.GetRequiredService<IIntegrationEvents>().Add(new OrderPlaced(loaded.Id, loaded.Total));
                }, 0, NullLogger.Instance);
        }

        if (!retry) Assert.NotNull(await Record.ExceptionAsync(DeliverAsync));
        await DeliverAsync();

        Assert.Equal(retry ? 1m : 2m, await TotalAsync(layout, order));
        Assert.Equal((1, 1), await OrderAsync(layout, order));
    }

    // Pins the limit that the guide names: a service that clears the shared context drops the work of the others, and the marker
    // commits. The job sample does so when its run is already done.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheJobSampleInAHandlerOnTheSharedContext_DropsTheWorkOfTheHandler(OutboxStorageLayout layout)
    {
        var day = NewDay();
        await using var provider = Host(layout);
        var outbox = provider.GetRequiredService<IOutbox>();
        await using (var earlier = provider.CreateAsyncScope())
            await RunDailyReportAsync(earlier.ServiceProvider.GetRequiredService<ShopDbContext>(), outbox, day, default);
        var (messageId, number) = (Guid.CreateVersion7(), NewNumber());
        await using var scope = provider.CreateAsyncScope();

        await InboxProcessor.ProcessAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), messageId, ConsumerId,
            async (_, _, ct) =>
            {
                scope.ServiceProvider.GetRequiredService<IssueInvoice>().Handle(number);
                await RunDailyReportAsync(scope.ServiceProvider.GetRequiredService<ShopDbContext>(), outbox, day, ct);
            }, 0, NullLogger.Instance);

        Assert.Equal((0, 0, 1), await InvoiceAsync(layout, number, messageId));
    }

    private static void AddInvoice(ShopDbContext db, IIntegrationEvents events, string number)
    {
        db.Invoices.Add(new Invoice { Number = number });
        events.Add(new InvoiceIssued(number));
    }

    public sealed class SingleConsumer(IInboxRepository inbox, ShopDbContext db, IIntegrationEvents events,
        ILogger<InboxConsumer<Reservation.OrderPlaced>> logger) : InboxConsumer<Reservation.OrderPlaced>(inbox, logger)
    {
        protected override Task ConsumeMessage(Reservation.OrderPlaced message, IInboxProcessingSession session, CancellationToken ct)
        {
            AddInvoice(db, events, $"single-{message.OrderId}");
            return Task.CompletedTask;
        }
    }

    public sealed class GroupConsumer(IInboxRepository inbox, ShopDbContext db, IIntegrationEvents events)
        : InboxBatchConsumer<Reservation.OrderPlaced>(inbox)
    {
        protected override Task ConsumeMessages(IReadOnlyList<Reservation.OrderPlaced> messages, IInboxBatchProcessingSession session,
            CancellationToken ct)
        {
            foreach (var message in messages) AddInvoice(db, events, $"group-{message.OrderId}");
            return Task.CompletedTask;
        }
    }

    public sealed class FilteredConsumer(ShopDbContext db, IIntegrationEvents events) : IConsumer<Reservation.OrderPlaced>
    {
        public Task Consume(ConsumeContext<Reservation.OrderPlaced> context)
        {
            AddInvoice(db, events, $"filter-{context.Message.OrderId}");
            return Task.CompletedTask;
        }
    }

    // MassTransit gives each delivery, group and endpoint retry a scope of its own, so none meets a context that is in use.
    // One commit fails, and the strategy of its consumer repeats it.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheMassTransitConsumers_OnTheSharedContext_UnderARetryingStrategy_HandleEveryMessageOnce(OutboxStorageLayout layout)
    {
        await using var provider = Host(layout, retry: true, Fault.BeforeTheCommit, more: services => services.AddLogging()
            .AddMassTransitTestHarness(cfg =>
            {
                cfg.AddConsumer<SingleConsumer>();
                cfg.AddConsumer<GroupConsumer>(c => c.Options<BatchOptions>(o => o.SetMessageLimit(2).SetTimeLimit(TimeSpan.FromMilliseconds(100))));
                cfg.AddConsumer<FilteredConsumer>((context, c) => c.Message<Reservation.OrderPlaced>(m => m.UseFilter(
                    new InboxFilter<Reservation.OrderPlaced>(context, InboxConsumerId.Of(typeof(FilteredConsumer))))));
                cfg.AddConfigureEndpointsCallback((_, _, e) => e.UseMessageRetry(r => r.Immediate(1)));
            }));
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        var orders = Enumerable.Range(0, 6).Select(_ => new Reservation.OrderPlaced(Guid.CreateVersion7(), Guid.Empty, 1)).ToList();
        foreach (var order in orders) await harness.Bus.Publish(order);
        var expected = orders.SelectMany(o => new[] { $"filter-{o.OrderId}", $"group-{o.OrderId}", $"single-{o.OrderId}" }).Order().ToList();

        async Task<List<string>> InvoicesAsync()
        {
            await using var db = Observer(layout);
            return await db.Invoices.Where(i => expected.Contains(i.Number)).Select(i => i.Number).ToListAsync();
        }
        for (var i = 0; i < 200 && (await InvoicesAsync()).Count < expected.Count; i++) await Task.Delay(50);
        await harness.Stop();

        Assert.Equal(expected, (await InvoicesAsync()).Order());
        Assert.Equal(expected.Count, await EventsAsync<InvoiceIssued>(layout, e => expected.Contains(e.Number)));
        Assert.Empty(harness.Published.Select<ReceiveFault>());
    }

    // Two orders want the last piece at the same time, and each message is delivered twice: one answer for each order.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheReservationConsumer_AnswersEachOrderOnce(OutboxStorageLayout layout)
    {
        var services = new ServiceCollection();
        Reservation.Register(services, databases[layout]);
        services.AddTestSchema();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var product = Guid.CreateVersion7();
        await using (var seed = Observer(layout))
        {
            seed.Stock.Add(new StockItem { ProductId = product, Quantity = 1 });
            await seed.SaveChangesAsync();
        }
        Reservation.OrderPlaced first = new(Guid.CreateVersion7(), product, 1), second = new(Guid.CreateVersion7(), product, 1);

        async Task ConsumeAsync(Reservation.OrderPlaced message)
        {
            await using var scope = provider.CreateAsyncScope();
            var consumer = new Reservation.OrderPlacedConsumer(scope.ServiceProvider.GetRequiredService<IInboxRepository>(),
                provider.GetRequiredService<IOutbox>(), NullLogger<InboxConsumer<Reservation.OrderPlaced>>.Instance);
            await consumer.Consume(Reservation.Delivery.Of(message));
        }
        await Task.WhenAll(ConsumeAsync(first), ConsumeAsync(second));
        await Task.WhenAll(ConsumeAsync(first), ConsumeAsync(second));

        Guid[] orders = [first.OrderId, second.OrderId];
        Assert.Equal((1, 1), (await EventsAsync<Reservation.StockReserved>(layout, e => orders.Contains(e.OrderId)),
            await EventsAsync<Reservation.StockRejected>(layout, e => orders.Contains(e.OrderId))));
    }

    // ------------------------------------------------------------------ the guide itself

    // A part of a sample between two blank lines must stand in one of the test files as it is, apart from the indentation and
    // from lines that hold only a comment.
    [Theory]
    [InlineData("### Staging an event on an EF Core context")]
    [InlineData("#### A transaction of your own under a retrying strategy")]
    [InlineData("### Inserting an event in an Npgsql transaction")]
    [InlineData("### One message without business data")]
    [InlineData("### A scheduled job that can run twice")]
    [InlineData("### Layered applications")]
    [InlineData("### Testing code that publishes")]
    [InlineData("### Change data and publish an event in an EF Core handler")]
    [InlineData("### The inbox on the context of the scope")]
    [InlineData("## Several services in one database")]
    public void EverySampleOfTheGuide_IsInTheTests(string heading) => AssertSamplesAreInTheTests("guide.md", heading);

    /// <summary>Checks the C# samples of one section of a document in docs/, or of the whole document without a heading.</summary>
    internal static void AssertSamplesAreInTheTests(string document, string? heading = null)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "docs", document)))
            root = Path.GetDirectoryName(root) ?? throw new FileNotFoundException($"docs/{document} was not found above the test output.");
        static string Normalize(IEnumerable<string> lines) =>
            string.Join('\n', lines.Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal)));
        var tests = Directory.GetFiles(Path.Combine(root, "Princz.Outbox.Test", "TestCases"), "*Outbox*Tests.cs")
            .Append(Path.Combine(root, "Princz.Outbox.Test", "TestCases", "PublishingGuideSampleTests.cs"))
            .Append(Path.Combine(root, "Princz.Outbox.Test", "TestCases", "SwitchFromMassTransitGuideTests.cs"))
            .Select(f => "\n" + Normalize(File.ReadLines(f)) + "\n").ToList();
        var guide = File.ReadAllLines(Path.Combine(root, "docs", document));
        var start = heading is null ? 0 : Array.IndexOf(guide, heading);
        Assert.True(start >= 0, $"docs/{document} has no section \"{heading}\".");

        var parts = new List<string>();
        var current = new List<string>();
        var (inFence, inSample) = (false, false);
        foreach (var line in guide.Skip(start + 1))
        {
            var text = line.Trim();
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                (inFence, inSample) = (!inFence, !inFence && text == "```csharp");
                Flush();
            }
            else if (inSample && text.Length == 0) Flush();
            else if (inSample) current.Add(line);
            else if (!inFence && heading is not null && line.StartsWith('#')) break;
        }
        void Flush()
        {
            var part = Normalize(current);
            current.Clear();
            if (part.Length > 0) parts.Add(part);
        }

        Assert.NotEmpty(parts);
        Assert.All(parts, part => Assert.True(tests.Exists(t => t.Contains("\n" + part + "\n", StringComparison.Ordinal)),
            $"This sample is in no test file:\n{part}"));
    }
}
