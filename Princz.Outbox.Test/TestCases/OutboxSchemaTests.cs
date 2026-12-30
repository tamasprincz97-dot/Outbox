using System.Collections.Concurrent;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Services that share one PostgreSQL database, each with a schema of its own (<c>AddOutboxSchema</c>, <c>UseOutboxSchema</c>).
/// Every test has a new database on a server that allows logical replication.
/// </summary>
public sealed class OutboxSchemaTests(WalDbInDockerFixture fixture) : IClassFixture<WalDbInDockerFixture>, IAsyncLifetime
{
    private const int ConsumerId = 42;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly string Longest = new('s', 59);
    private readonly List<NpgsqlDataSource> _sources = [];

    public static TheoryData<OutboxStorageLayout> Layouts => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var source in _sources) await source.DisposeAsync();
    }

    // ------------------------------------------------------------------ two services in one database

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, "outbox")]
    [InlineData(OutboxStorageLayout.Split, "outbox")]
    [InlineData(OutboxStorageLayout.SingleTable, "billing")]
    [InlineData(OutboxStorageLayout.Split, "billing")]
    public async Task TwoServices_TouchOnlyTheirOwnRows(OutboxStorageLayout layout, string other)
    {
        var source = await DatabaseAsync();
        await CreateAsync(source, layout, other);
        await CreateAsync(source, layout, "orders");
        // The same type number and the same event id in both services: only the content says whose event it is.
        var id = OutboxMessageIds.New();
        Capture a = new(), b = new();
        await using var first = Host(source, layout, other, a);
        await using var second = Host(source, layout, "orders", b);

        // Only the second service runs its worker: nothing may take the event of the first.
        await SaveAsync(first, Event(id, "first"));
        await StartAsync(second);
        await SaveAsync(second, Event(id, "second"));
        await b.WaitAsync(1);
        await Task.Delay(500);
        Assert.Equal(["second"], b.Names);
        Assert.Equal(1L, await PendingAsync(source, layout, other));
        await StartAsync(first);
        await a.WaitAsync(1);
        await StopAsync(first);
        await StopAsync(second);
        Assert.Equal(["first"], a.Names);
        Assert.Equal(["second"], b.Names);

        // The same consumer number and message id: each service handles it once.
        Assert.True(await HandleAsync(first, id));
        Assert.False(await HandleAsync(first, id));
        Assert.True(await HandleAsync(second, id));
        Assert.False(await HandleAsync(second, id));

        // A dead letter of the first is none of the second's, and its replay is refused there.
        var dead = OutboxMessageIds.New();
        await SaveAsync(first, Event(dead, "dead"));
        await ExecuteAsync(source, $"UPDATE {State(layout, other)} SET failed_permanently_on_utc = now() - interval '9 days', error = 'x' WHERE id = '{dead}'");
        var (firstStore, secondStore) = (first.GetRequiredService<IOutboxStore>(), second.GetRequiredService<IOutboxStore>());
        Assert.Empty(await secondStore.GetDeadLettersAsync(10));
        Assert.Equal(0, await secondStore.ReplayAsync(dead));
        Assert.Equal(dead, Assert.Single(await firstStore.GetDeadLettersAsync(10)).Id);

        // The cleanup of the second service deletes all that it has, and nothing of the first.
        var future = DateTime.UtcNow.AddDays(1);
        var purged = await second.GetRequiredService<IOutboxRetention>().PurgeAsync(future, future, future, 100);
        Assert.Equal((1, 0, 1), (purged.Processed, purged.Failed, purged.Inbox));
        Assert.Equal(1, await firstStore.ReplayAsync(dead));
        purged = await first.GetRequiredService<IOutboxRetention>().PurgeAsync(future, future, future, 100);
        Assert.Equal((1, 0, 1), (purged.Processed, purged.Failed, purged.Inbox));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PartitionsAndCleanup_OfOneService_LeaveTheOtherWorking(OutboxStorageLayout layout)
    {
        var source = await DatabaseAsync();
        foreach (var schema in new[] { "orders", "billing" })
        {
            await CreateAsync(source, layout, schema);
            await ExecuteAsync(source, OutboxPartitioning.EnableSql(layout, TimeSpan.FromDays(1), 3, schema));
        }
        Capture a = new(), b = new();
        await using var orders = Host(source, layout, "orders", a, more: static s => s.AddOutboxPartitioning(TimeSpan.FromDays(1), 3));
        await using var billing = Host(source, layout, "billing", b, more: static s => s.AddOutboxPartitioning(TimeSpan.FromDays(1), 5));
        await StartAsync(orders);
        var before = await PartitionsAsync(source, "orders");

        // Another process of orders is in its maintenance: billing's does not wait for that lock and its events go on.
        await using (var connection = await source.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({OutboxSchemaName.PartitionLockKey("orders")})", connection, transaction))
                await hold.ExecuteNonQueryAsync();
            await SaveAsync(orders, Event(OutboxMessageIds.New(), "during"));
            var far = DateTime.UtcNow.AddDays(-30);
            var purged = await billing.GetRequiredService<IOutboxRetention>().PurgeAsync(far, far, far, 100).AsTask().WaitAsync(Patience);
            Assert.True(purged.PartitionsCreated > 0);
            await a.WaitAsync(1);
        }

        // Everything of billing is old enough to go. The partitions and rows of orders stay.
        var future = DateTime.UtcNow.AddDays(2);
        await billing.GetRequiredService<IOutboxRetention>().PurgeAsync(future, future, future, 100);
        Assert.Equal(before, await PartitionsAsync(source, "orders"));
        await SaveAsync(orders, Event(OutboxMessageIds.New(), "after"));
        await a.WaitAsync(2);
        await StopAsync(orders);
        Assert.Equal(["during", "after"], a.Names);
        Assert.Empty(b.Names);
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, false)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task Commit_WakesOnlyItsOwnService(OutboxStorageLayout layout, bool wal)
    {
        var source = await DatabaseAsync();
        foreach (var schema in new[] { "outbox", "orders", "billing" }) await CreateAsync(source, layout, schema);
        await using var plain = Host(source, layout, "outbox", new Capture(), wake: wal ? Wake.Wal : Wake.Notify);
        await using var orders = Host(source, layout, "orders", new Capture(), wake: wal ? Wake.Wal : Wake.Notify);
        await using var billing = Host(source, layout, "billing", new Capture(), wake: wal ? Wake.Wal : Wake.Notify);
        using var patience = new CancellationTokenSource(Patience);
        var notifiers = new[] { plain, orders, billing }.Select(static h => h.GetRequiredService<IOutboxNotifier>()).ToArray();
        // Each first wait returns when its connection listens.
        foreach (var notifier in notifiers) await notifier.WaitAsync(patience.Token);
        await Task.Delay(300);
        var waits = notifiers.Select(n => n.WaitAsync(patience.Token).AsTask()).ToArray();

        // Through a writer without a notifier, for the write-ahead log, or with one of its own, whose NOTIFY is all that crosses.
        await using var writer = Host(source, layout, "orders", new Capture(), wake: wal ? Wake.None : Wake.Notify);
        await SaveAsync(writer, Event(OutboxMessageIds.New(), "x"));

        await waits[1].WaitAsync(Patience);
        await Task.Delay(700);
        Assert.Equal([false, true, false], waits.Select(static w => w.IsCompleted));
        Assert.Equal(wal ? ["outbox_wal", "orders_wal", "billing_wal"] : ["outbox", "orders", "billing"],
            notifiers.Select(static n => n is NpgsqlWalOutboxNotifier w ? w.Publication : ((NpgsqlOutboxNotifier)n).Channel));
        Assert.All(notifiers.OfType<NpgsqlWalOutboxNotifier>(), static n => Assert.StartsWith("outbox_wal_", n.SlotName, StringComparison.Ordinal));
        await patience.CancelAsync();
        foreach (var wait in waits) await Record.ExceptionAsync(() => wait);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task LongestName_WorksFromTheScriptToTheCleanup(OutboxStorageLayout layout)
    {
        var source = await DatabaseAsync();
        await CreateAsync(source, layout, Longest);
        await ExecuteAsync(source, OutboxPartitioning.EnableSql(layout, TimeSpan.FromDays(1), 3, Longest));
        foreach (var wake in new[] { Wake.Notify, Wake.Wal })
        {
            var capture = new Capture();
            await using var host = Host(source, layout, Longest, capture, wake, static s => s.AddOutboxPartitioning(TimeSpan.FromDays(1), 3));
            await StartAsync(host);
            var id = OutboxMessageIds.New();
            await SaveAsync(host, Event(id, "long"));
            await capture.WaitAsync(1);
            Assert.True(await HandleAsync(host, id));
            Assert.False(await HandleAsync(host, id));
            await StopAsync(host);
            var past = DateTime.UtcNow.AddDays(-1);
            Assert.Equal(1, (await host.GetRequiredService<IOutboxRetention>().PurgeAsync(past, past, DateTime.UtcNow.AddDays(1), 100)).Inbox);
        }
        Assert.Equal(Longest + "_wal", await ScalarAsync<string>(source, "SELECT pubname::text FROM pg_publication"));
    }

    /// <summary>A name that quote_ident quotes is refused, because the statements write it without quotes.</summary>
    [Fact]
    public async Task EveryWordThatPostgreSqlQuotes_IsRefused()
    {
        var source = await DatabaseAsync();
        await using var command = source.CreateCommand("SELECT word FROM pg_get_keywords() WHERE quote_ident(word) <> word");
        await using var reader = await command.ExecuteReaderAsync();
        var words = 0;
        while (await reader.ReadAsync())
        {
            var word = reader.GetString(0);
            Assert.Throws<ArgumentException>(() => OutboxSchemaName.Validate(word));
            words++;
        }
        Assert.True(words > 100);
    }

    // ------------------------------------------------------------------ migrations and scripts

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task MigrationsOfASecondSchema_RunAfterTheFirst_AndCreateEverything(OutboxStorageLayout layout)
    {
        var source = await DatabaseAsync();
        foreach (var schema in new[] { "outbox", "orders", "billing" })
        {
            await using var context = Context(source, layout, schema);
            await context.Database.MigrateAsync();
            Assert.Empty(await context.Database.GetPendingMigrationsAsync());
            await context.Database.MigrateAsync(); // nothing left to do
        }
        await CreateAsync(source, layout, "scripted");
        await CreateAsync(source, layout, "scripted"); // the script can run again

        var expected = await CatalogAsync(source, "outbox");
        Assert.Contains(expected, static row => row.Contains("message_time", StringComparison.Ordinal));
        Assert.Contains(expected, static row => row.Contains("inbox_messages", StringComparison.Ordinal));
        foreach (var schema in new[] { "orders", "billing", "scripted" }) Assert.Equal(expected, await CatalogAsync(source, schema));

        // The default keeps its history where it was; every other schema has its own.
        var history = await ScalarAsync<long>(source, "SELECT count(*) FROM public.\"__EFMigrationsHistory\"");
        Assert.True(history >= 4);
        foreach (var schema in new[] { "orders", "billing", "scripted" })
            Assert.Equal(history, await ScalarAsync<long>(source, $"SELECT count(*) FROM {schema}.\"__EFMigrationsHistory\""));
        Assert.Equal(0L, await ScalarAsync<long>(source, "SELECT count(*) FROM pg_class WHERE relnamespace = 'outbox'::regnamespace AND relname = '__EFMigrationsHistory'"));
        // A database migrated by EF takes the script, and one made by the script takes the migrations.
        await CreateAsync(source, layout, "orders");
        await using var scripted = Context(source, layout, "scripted");
        Assert.Empty(await scripted.Database.GetPendingMigrationsAsync());
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task MigrationsDown_RemoveOnlyTheirOwnSchema(OutboxStorageLayout layout)
    {
        var source = await DatabaseAsync();
        foreach (var schema in new[] { "outbox", "orders" })
        {
            await using var context = Context(source, layout, schema);
            await context.Database.MigrateAsync();
        }
        var expected = await CatalogAsync(source, "outbox");

        await using (var context = Context(source, layout, "orders")) await context.Database.MigrateAsync("0");

        Assert.Equal(expected, await CatalogAsync(source, "outbox"));
        Assert.Equal(0L, await ScalarAsync<long>(source, "SELECT count(*) FROM pg_class WHERE relnamespace = 'orders'::regnamespace AND relkind = 'r' AND relname <> '__EFMigrationsHistory'"));
    }

    // ------------------------------------------------------------------ EF Core

    /// <summary>One value in the context's options reaches the store, the interceptor, the wake-up, the inbox and the one-line call.</summary>
    [Theory]
    [InlineData(Wake.None)]
    [InlineData(Wake.Notify)]
    [InlineData(Wake.Wal)]
    public async Task EfHost_TakesTheSchemaFromTheModelOnly(Wake wake)
    {
        var source = await DatabaseAsync();
        foreach (var schema in new[] { "outbox", "orders" })
        {
            await using var context = Context(source, OutboxStorageLayout.Split, schema);
            await context.Database.MigrateAsync();
        }
        var capture = new Capture();
        var services = EfServices(source, "orders", capture);
        services.AddOutboxServices<OutboxSplitDbContext>();
        services.AddInboxServices<OutboxSplitDbContext>();
        services.AddStandaloneOutbox<OutboxSplitDbContext>();
        services.AddOutboxProcessorBackgroundService();
        AddWake(services, source, wake);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await StartAsync(provider);

        var id = OutboxMessageIds.New();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutboxSplitDbContext>();
            OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(id, "bound"));
            await db.SaveChangesAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.True(await db.TryClaimInboxAsync(id, ConsumerId));
            await transaction.CommitAsync();
        }
        await provider.GetRequiredService<IStandaloneOutbox>().PublishInNewTransactionAsync(Event(OutboxMessageIds.New(), "one line"));
        await capture.WaitAsync(2);
        await using (var scope = provider.CreateAsyncScope())
        {
            // The marker of the claim above, seen through the repository.
            Assert.False(await HandleAsync(scope.ServiceProvider, id));
            Assert.True(await HandleAsync(scope.ServiceProvider, Guid.CreateVersion7()));
        }
        await StopAsync(provider);

        Assert.Equal(["bound", "one line"], capture.Names.Order());
        Assert.Equal("orders", ((NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>()).Schema);
        if (wake == Wake.Notify) Assert.Equal("orders", ((NpgsqlOutboxNotifier)provider.GetRequiredService<IOutboxNotifier>()).Channel);
        if (wake == Wake.Wal) Assert.Equal("orders_wal", ((NpgsqlWalOutboxNotifier)provider.GetRequiredService<IOutboxNotifier>()).Publication);
        Assert.Equal(0L, await ScalarAsync<long>(source, "SELECT (SELECT count(*) FROM outbox.inbox_messages) + (SELECT count(*) FROM outbox.outbox_message_records)"));
    }

    [Fact]
    public async Task EfProducerOnlyHost_NeedsTheNameForItsOtherServices()
    {
        var source = await DatabaseAsync();
        await using (var context = Context(source, OutboxStorageLayout.Split, "orders")) await context.Database.MigrateAsync();

        await using (var provider = EfServices(source, "orders", new Capture()).BuildServiceProvider())
        {
            var bound = await Assert.ThrowsAsync<InvalidOperationException>(() => SaveBoundAsync(provider));
            Assert.Contains("AddOutboxSchema(\"orders\")", bound.Message, StringComparison.Ordinal);
            await using var scope = provider.CreateAsyncScope();
            var staged = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOutbox>()
                .For(scope.ServiceProvider.GetRequiredService<OutboxSplitDbContext>()).Stage(Event(OutboxMessageIds.New(), "x")));
            Assert.Contains("AddOutboxSchema(\"orders\")", staged.Message, StringComparison.Ordinal);
        }
        await using (var provider = EfServices(source, "orders", new Capture()).AddOutboxSchema("billing").BuildServiceProvider())
        {
            Assert.Contains("this host uses billing", (await Assert.ThrowsAsync<InvalidOperationException>(() => SaveBoundAsync(provider))).Message, StringComparison.Ordinal);
        }
        Assert.Equal(0L, await ScalarAsync<long>(source, "SELECT count(*) FROM orders.outbox_message_records"));
        await using (var provider = EfServices(source, "orders", new Capture()).AddOutboxSchema("orders").BuildServiceProvider()) await SaveBoundAsync(provider);
        Assert.Equal(1L, await ScalarAsync<long>(source, "SELECT count(*) FROM orders.outbox_message_records"));

        static async Task SaveBoundAsync(IServiceProvider provider)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OutboxSplitDbContext>();
            OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(OutboxMessageIds.New(), "bound"));
            await db.SaveChangesAsync();
        }
    }

    // ------------------------------------------------------------------ one process, two schemas

    public static TheoryData<string> Conflicts => ["marker", "inbox", "second context", "own store", "standalone", "no worker"];

    /// <summary>No database answers here: the start stops for the names alone.</summary>
    [Theory]
    [MemberData(nameof(Conflicts))]
    public async Task TwoSchemasInOneProcess_StopTheStart(string conflict)
    {
        const string NoServer = "Host=127.0.0.1;Port=1;Username=nobody;Database=nothing;Timeout=1";
        await using var source = NpgsqlDataSource.Create(NoServer);
        var services = EfServices(source, "orders", new Capture());
        switch (conflict)
        {
            case "marker":
                services.AddOutboxServices<OutboxSplitDbContext>().AddOutboxSchema("billing");
                break;
            case "inbox": // an inbox context without the setting beside services that have it
                services.AddOutboxStorageLayout(OutboxStorageLayout.Split).AddOutboxSchema("orders").AddNpgsqlOutboxServices(source);
                services.AddDbContextFactory<OutboxDbContext>(o => Npgsql(o, NoServer));
                services.AddInboxServices<OutboxDbContext>();
                break;
            case "second context":
                services.AddDbContextFactory<OutboxDbContext>(o => Npgsql(o, NoServer));
                services.AddOutboxServices<OutboxSplitDbContext>().AddOutboxServices<OutboxDbContext>();
                break;
            case "own store":
                services.AddSingleton<IOutboxStore>(new NpgsqlPooledOutboxStore(source) { Schema = "billing" });
                services.AddOutboxSchema("orders").AddNpgsqlOutboxServices(source);
                break;
            case "standalone":
                services.AddOutboxStorageLayout(OutboxStorageLayout.Split).AddOutboxSchema("billing").AddNpgsqlOutboxServices(source);
                services.AddStandaloneOutbox<OutboxSplitDbContext>();
                break;
            default:
                services.AddOutboxStorageLayout(OutboxStorageLayout.Split).AddOutboxSchema("billing").AddNpgsqlOutboxServices(source);
                services.AddOutboxServices<OutboxSplitDbContext>();
                break;
        }
        if (conflict != "no worker") services.AddOutboxProcessorBackgroundService();
        await using var provider = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(provider));

        Assert.Contains("One service has one schema for all its library tables", error.Message, StringComparison.Ordinal);
        Assert.Contains("orders", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A repository that is resolved without a start refuses the other schema too.</summary>
    [Fact]
    public async Task InboxOnAnotherSchema_IsRefusedWhereItIsBuilt()
    {
        var source = await DatabaseAsync();
        var services = EfServices(source, "orders", new Capture());
        services.AddOutboxSchema("billing").AddInboxServices<OutboxSplitDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IInboxRepository>());
    }

    // ------------------------------------------------------------------ the log at the start

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, "orders.outbox_messages, orders.inbox_messages")]
    [InlineData(OutboxStorageLayout.Split, "orders.outbox_message_records, orders.outbox_message_state, orders.inbox_messages")]
    public async Task Start_NamesTheTablesOnce(OutboxStorageLayout layout, string tables)
    {
        var source = await DatabaseAsync();
        await CreateAsync(source, layout, "orders");
        var log = new LogSink();
        await using var host = Host(source, layout, "orders", new Capture(), more: s => s.AddLogging(l => l.AddProvider(log)));
        await StartAsync(host);
        await StopAsync(host);

        var entry = Assert.Single(log.Entries, static e => e.Contains("inbox_messages", StringComparison.Ordinal));
        Assert.Contains($": {tables}. Two services must never share an inbox table", entry, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostThatOnlyConsumes_NamesItsInboxTable_AndClaimsThere(bool ef)
    {
        var source = await DatabaseAsync();
        await CreateAsync(source, OutboxStorageLayout.Split, "orders");
        var log = new LogSink();
        var services = ef ? EfServices(source, "orders", new Capture()) : new ServiceCollection();
        services.AddLogging(l => l.AddProvider(log));
        if (ef) services.AddInboxServicesOnSharedContext<OutboxSplitDbContext>();
        else services.AddNpgsqlInboxServices(source, null, "orders");
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await StartAsync(provider);

        Assert.Contains("orders.inbox_messages. Two services must never share an inbox table", Assert.Single(log.Entries), StringComparison.Ordinal);
        await using (var scope = provider.CreateAsyncScope()) Assert.True(await HandleAsync(scope.ServiceProvider, Guid.CreateVersion7()));
        Assert.Equal(1L, await ScalarAsync<long>(source, "SELECT count(*) FROM orders.inbox_messages"));
    }

    /// <summary>The calls on a connection of the application take the name, because they see no service collection.</summary>
    [Fact]
    public async Task StaticClaims_TakeTheName()
    {
        var source = await DatabaseAsync();
        foreach (var schema in new[] { "outbox", "orders" }) await CreateAsync(source, OutboxStorageLayout.SingleTable, schema);
        Guid one = Guid.CreateVersion7(), two = Guid.CreateVersion7();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, one, ConsumerId));
        Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, one, ConsumerId, "orders"));
        Assert.False(await NpgsqlInbox.TryClaimAsync(connection, transaction, one, ConsumerId, "orders"));
        Assert.Equal([two], await NpgsqlInbox.TryClaimManyAsync(connection, transaction, [one, two], ConsumerId, "orders"));
        Assert.Equal([two], await NpgsqlInbox.TryClaimManyAsync(connection, transaction, [one, two], ConsumerId));
    }

    // ------------------------------------------------------------------ the samples of docs/guide.md, word for word

    [Fact]
    public async Task GuideSample_NpgsqlOnly()
    {
        var dataSource = await DatabaseAsync();
        await using var create = dataSource.CreateCommand(OutboxSchema.CreateSql(OutboxStorageLayout.Split, "orders"));
        await create.ExecuteNonQueryAsync();

        var services = new ServiceCollection();
        services.AddSingleton(TestDataFactory.JsonOutboxSerializer);
        services.AddNpgsqlOutboxServices(dataSource).AddNpgsqlInboxServices(dataSource);
        services.AddOutboxSchema("orders");
        await using var provider = services.AddOutboxStorageLayout(OutboxStorageLayout.Split).BuildServiceProvider();

        var id = OutboxMessageIds.New();
        await SaveAsync(provider, Event(id, "sample"));
        Assert.True(await HandleAsync(provider, id));
        Assert.Equal(1L, await PendingAsync(dataSource, OutboxStorageLayout.Split, "orders"));
    }

    [Fact]
    public async Task GuideSample_EfCore()
    {
        var connectionString = (await DatabaseAsync()).ConnectionString;
        var services = new ServiceCollection().AddOutboxWriter(static o => o.Serializer = TestDataFactory.JsonOutboxSerializer);
        services.AddDbContextFactory<OutboxSplitDbContext>((sp, o) =>
            o.UseNpgsql(connectionString).UseOutboxSchema("orders").UseOutbox(sp));
        services.AddOutboxServices<OutboxSplitDbContext>();
        await using var provider = services.BuildServiceProvider();

        Assert.Equal("orders", ((NpgsqlOutboxStore)provider.GetRequiredService<IOutboxStore>()).Schema);
    }

    // ------------------------------------------------------------------ helpers

    // The provider's method, without the schema of the run (TestSchemaOptions).
    private static T Npgsql<T>(T builder, string connectionString) where T : DbContextOptionsBuilder =>
        (T)NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(builder, connectionString);

    public enum Wake { None, Notify, Wal }

    private async Task<NpgsqlDataSource> DatabaseAsync()
    {
        var name = "schema_" + Guid.NewGuid().ToString("N");
        await using (var administrator = new NpgsqlConnection(fixture.TestDbInDocker.ConnectionString))
        {
            await administrator.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", administrator);
            await create.ExecuteNonQueryAsync();
        }
        // No search_path of the library: every name must be qualified.
        var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(fixture.TestDbInDocker.ConnectionString)
        {
            Database = name, SearchPath = "pg_catalog", PersistSecurityInfo = true,
        }.ConnectionString);
        _sources.Add(source);
        return source;
    }

    private static async Task CreateAsync(NpgsqlDataSource source, OutboxStorageLayout layout, string schema)
    {
        // The packed script of the default schema has its history table in the first schema of the search path.
        await ExecuteAsync(source, "SET search_path = public;" + OutboxSchema.CreateSql(layout, schema) + ";RESET search_path");
        await ExecuteAsync(source, $"INSERT INTO {schema}.outbox_message_types (id, assembly_qualified_type_name) VALUES "
            + $"({TestDataFactory.ProductAddedEventTypeId}, 'x') ON CONFLICT DO NOTHING");
    }

    private static OutboxDbContext Context(NpgsqlDataSource source, OutboxStorageLayout layout, string schema)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(source.ConnectionString) { SearchPath = null }.ConnectionString;
        return layout == OutboxStorageLayout.Split
            ? new OutboxSplitDbContext(Npgsql(new DbContextOptionsBuilder<OutboxSplitDbContext>(), connectionString).UseOutboxSchema(schema).Options)
            : new OutboxDbContext(Npgsql(new DbContextOptionsBuilder<OutboxDbContext>(), connectionString).UseOutboxSchema(schema).Options);
    }

    private static ServiceProvider Host(NpgsqlDataSource source, OutboxStorageLayout layout, string schema, Capture publisher,
        Wake wake = Wake.None, Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(TestDataFactory.JsonOutboxSerializer);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.Configure<OutboxOptions>(static o => o.PollInterval = TimeSpan.FromMilliseconds(200));
        services.AddOutboxStorageLayout(layout).AddNpgsqlOutboxServices(source).AddNpgsqlInboxServices(source).AddOutboxProcessorBackgroundService();
        // Last, and not at all for the default: the order does not matter.
        if (schema != "outbox") services.AddOutboxSchema(schema);
        AddWake(services, source, wake);
        more?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static ServiceCollection EfServices(NpgsqlDataSource source, string schema, Capture publisher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.Configure<OutboxOptions>(static o => o.PollInterval = TimeSpan.FromMilliseconds(200));
        services.AddOutboxWriter(static o => o.Serializer = TestDataFactory.JsonOutboxSerializer);
        services.AddDbContextFactory<OutboxSplitDbContext>((sp, o) => Npgsql(o, source.ConnectionString).UseOutboxSchema(schema).UseOutbox(sp));
        return services;
    }

    private static void AddWake(IServiceCollection services, NpgsqlDataSource source, Wake wake)
    {
        if (wake == Wake.Notify) services.AddOutboxListenNotify(source);
        if (wake == Wake.Wal) services.AddOutboxWalWatcher(source.ConnectionString);
    }

    private static async Task StartAsync(IServiceProvider provider)
    {
        var hosted = provider.GetServices<IHostedService>().ToArray();
        foreach (var service in hosted) await service.StartAsync(default);
        foreach (var service in hosted.OfType<IHostedLifecycleService>()) await service.StartedAsync(default);
    }

    private static async Task StopAsync(IServiceProvider provider)
    {
        foreach (var service in provider.GetServices<IHostedService>().Reverse()) await service.StopAsync(default);
    }

    private static ProductAddedEvent Event(Guid id, string name) => new() { OutboxMessageId = id, Id = 1, Name = name, CreationDate = DateTime.UtcNow };

    private static async Task SaveAsync(IServiceProvider host, ProductAddedEvent message)
    {
        await using var unit = await host.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync();
        unit.AddOutboxMessage(message);
        await unit.CommitAsync();
    }

    private static async Task<bool> HandleAsync(IServiceProvider services, Guid id)
    {
        var handled = false;
        await InboxProcessor.ProcessAsync(services.GetRequiredService<IInboxRepository>(), id, ConsumerId, (_, _, _) =>
        {
            handled = true;
            return ValueTask.CompletedTask;
        }, 0, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        return handled;
    }

    private static string State(OutboxStorageLayout layout, string schema) => $"{schema}.{OutboxLayoutSql.For(layout).Tables[^1]}";

    private static Task<long> PendingAsync(NpgsqlDataSource source, OutboxStorageLayout layout, string schema) =>
        ScalarAsync<long>(source, $"SELECT count(*) FROM {State(layout, schema)} WHERE processed_on_utc IS NULL");

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return Assert.IsType<T>(await command.ExecuteScalarAsync());
    }

    private static async Task<List<string>> RowsAsync(NpgsqlDataSource source, string sql)
    {
        var rows = new List<string>();
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    private static Task<List<string>> PartitionsAsync(NpgsqlDataSource source, string schema) =>
        RowsAsync(source, $"SELECT relname::text FROM pg_class WHERE relnamespace = '{schema}'::regnamespace AND relispartition AND relkind = 'r' ORDER BY 1");

    /// <summary>Tables, columns, constraints, indexes, storage settings and functions of a schema, without its name.</summary>
    private static async Task<List<string>> CatalogAsync(NpgsqlDataSource source, string schema)
    {
        var rows = await RowsAsync(source, $"""
            SELECT x FROM (
              SELECT 'column ' || c.relname || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod) || ' ' || a.attnotnull || ' ' || a.attnum
                     || ' ' || a.attcompression::text || ' ' || coalesce(pg_get_expr(d.adbin, d.adrelid), '-') AS x
                FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
               WHERE c.relnamespace = '{schema}'::regnamespace AND c.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped
              UNION ALL SELECT 'constraint ' || conrelid::regclass || ' ' || conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint WHERE connamespace = '{schema}'::regnamespace
              UNION ALL SELECT 'index ' || indexname || ' ' || indexdef FROM pg_indexes WHERE schemaname = '{schema}'
              UNION ALL SELECT 'storage ' || relname || ' ' || coalesce(reloptions::text, '-') FROM pg_class WHERE relnamespace = '{schema}'::regnamespace AND relkind IN ('r', 'i')
              UNION ALL SELECT 'function ' || pg_get_functiondef(oid) FROM pg_proc WHERE pronamespace = '{schema}'::regnamespace) s
             ORDER BY x COLLATE "C"
            """);
        return [.. rows.Where(static r => !r.Contains("__EFMigrationsHistory", StringComparison.Ordinal))
            .Select(r => r.Replace(schema + ".", "", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
    }

    private sealed class Capture : IOutboxPublisher
    {
        private readonly ConcurrentQueue<string> _names = new();
        public string[] Names => [.. _names];

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var body = System.Text.Json.JsonDocument.Parse(Encoding.UTF8.GetString(message.Content.Span)).RootElement;
            _names.Enqueue(body.EnumerateObject().First(static p => p.Name.Equals("name", StringComparison.OrdinalIgnoreCase)).Value.GetString()!);
            return new(OutboxPublishResult.Published);
        }

        public async Task WaitAsync(int count)
        {
            var until = DateTime.UtcNow + Patience;
            while (_names.Count < count)
            {
                Assert.True(DateTime.UtcNow < until, $"{_names.Count} of {count} events were published.");
                await Task.Delay(20);
            }
        }
    }

    private sealed class LogSink : ILogger, ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _entries = new();
        /// <summary>The entries of the library.</summary>
        public string[] Entries => [.. _entries];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(formatter(state, exception));
        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("Princz.", StringComparison.Ordinal) ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public void Dispose() { }
    }
}
