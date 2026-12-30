using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A trigger records, for every written outbox row, the session's application name and synchronous_commit.
/// The application name tells the two data sources apart, so these tests read what PostgreSQL saw rather than library state.
/// </summary>
public abstract class OutboxDispatchDataSourceTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout), IAsyncLifetime
{
    private const string Main = "outbox-main";
    private const string Dispatch = "outbox-dispatch";

    public async Task InitializeAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(TestSchema.In($$"""
            CREATE TABLE IF NOT EXISTS outbox.write_audit (seq bigserial PRIMARY KEY, write text NOT NULL);
            CREATE OR REPLACE FUNCTION outbox.audit_write() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO outbox.write_audit (write)
                VALUES (TG_OP || ' ' || current_setting('application_name') || ' ' || current_setting('synchronous_commit'));
                RETURN NULL;
            END $$;
            DROP TRIGGER IF EXISTS audit_insert ON {{Tables.FirstInsert}};
            DROP TRIGGER IF EXISTS audit_update ON {{Tables.State}};
            CREATE TRIGGER audit_insert AFTER INSERT ON {{Tables.FirstInsert}}
                FOR EACH ROW EXECUTE FUNCTION outbox.audit_write();
            CREATE TRIGGER audit_update AFTER UPDATE OR DELETE ON {{Tables.State}}
                FOR EACH ROW EXECUTE FUNCTION outbox.audit_write();
            {{Tables.Truncate}}, outbox.write_audit;
            """));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(OutboxDispatchConnections.Pooled, 5)]
#pragma warning disable CS0618 // Verify compatibility with existing Lanes configurations.
    [InlineData(OutboxDispatchConnections.Lanes, 0)]
#pragma warning restore CS0618
    public void UseOutboxDispatchSettings_SizesThePoolToTheLanes_AndSkipsResetAndEnlistment(OutboxDispatchConnections connections, int minPoolSize)
    {
        // Npgsql 11 has no Multiplexing setting any more and refuses it in a connection string; on 10 the settings turn it off.
        var multiplexingKnown = new NpgsqlConnectionStringBuilder().ContainsKey("Multiplexing");
        var builder = new NpgsqlDataSourceBuilder("Host=unused;No Reset On Close=false;Enlist=true" + (multiplexingKnown ? ";Multiplexing=true" : ""))
            .UseOutboxDispatchSettings(concurrentBatches: 4, connections);
        Assert.Equal(minPoolSize, builder.ConnectionStringBuilder.MinPoolSize);
        // Four fresh lanes, the retry lane, and two spare.
        Assert.Equal(7, builder.ConnectionStringBuilder.MaxPoolSize);
        Assert.True(builder.ConnectionStringBuilder.NoResetOnClose);
        Assert.False(builder.ConnectionStringBuilder.Enlist);
        if (multiplexingKnown) Assert.Equal(false, builder.ConnectionStringBuilder["Multiplexing"]);
        Assert.Equal(30, builder.ConnectionStringBuilder.KeepAlive);
        Assert.Equal("outbox-dispatcher", builder.ConnectionStringBuilder.ApplicationName);
    }

    [Theory]
    [InlineData(OutboxDispatchConnections.Pooled, 6)]
#pragma warning disable CS0618 // Verify compatibility with existing Lanes configurations.
    [InlineData(OutboxDispatchConnections.Lanes, 0)]
#pragma warning restore CS0618
    public void UseOutboxDispatchSettings_AddsAConnectionForTheEarlyClaim(OutboxDispatchConnections connections, int minPoolSize)
    {
        var builder = new NpgsqlDataSourceBuilder("Host=unused").UseOutboxDispatchSettings(concurrentBatches: 4, connections, isolatesDestinations: true);
        Assert.Equal((minPoolSize, 8), (builder.ConnectionStringBuilder.MinPoolSize, builder.ConnectionStringBuilder.MaxPoolSize));
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(0, 5)]
    [InlineData(1, 6)]
    public void HeldLanes_GrowByOneForTheEarlyClaim(int? seconds, int lanes)
    {
        using var provider = new ServiceCollection().Configure<OutboxOptions>(o =>
        {
            o.ConcurrentBatches = 4;
            o.DestinationTimeout = seconds is { } value ? TimeSpan.FromSeconds(value) : null;
        }).BuildServiceProvider();
        Assert.Equal(lanes, NpgsqlOutboxServiceCollectionExtensions.Lanes(provider));
    }

    // Testcontainers starts PostgreSQL with synchronous_commit=off, so the durable source has to ask for "on" where a real server would default to it.
    private NpgsqlDataSource Source(string name, bool synchronousCommit = true)
    {
        var builder = new NpgsqlDataSourceBuilder($"{TestDbContextFactory.ConnectionString};Application Name={name}").UseOutboxDispatchSettings(concurrentBatches: 1, OutboxDispatchConnections.Pooled);
        builder.ConnectionStringBuilder.Options = $"-c synchronous_commit={(synchronousCommit ? "on" : "off")}";
        return builder.Build();
    }

    private ServiceProvider Provider(NpgsqlDataSource main, NpgsqlDataSource? dispatch, IOutboxPublisher? publisher = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTestSchema().AddNpgsqlOutboxServices(main, dispatchDataSource: dispatch);
        services.AddOutboxStorageLayout(Layout);
        // Pinned: the audit trigger's expected writes are the deletes, which shows the source of each save most plainly.
        services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        if (publisher is not null) services.AddSingleton(publisher);
        return services.BuildServiceProvider();
    }

    private static async Task SaveAsync(IServiceProvider provider, int count)
    {
        await using var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWorkAsync();
        for (var i = 0; i < count; i++)
            unit.AddOutboxMessage(new ProductAddedEvent { Id = i, Name = $"message-{i}", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() });
        await unit.CommitAsync();
    }

    private async Task<List<string>> WritesAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        return await db.Database.SqlQueryRaw<string>(TestSchema.In("""SELECT write AS "Value" FROM outbox.write_audit ORDER BY seq""")).ToListAsync();
    }

    private static IEnumerable<string> Times(int count, string write) => Enumerable.Repeat(write, count);

    [Fact]
    public async Task WithDispatchSource_EveryStoreWriteSkipsTheDiskWaitAndSavesStayDurable()
    {
        await using var main = Source(Main);
        await using var dispatch = Source(Dispatch, synchronousCommit: false);
        await using var provider = Provider(main, dispatch);
        await SaveAsync(provider, 3);

        var store = provider.GetRequiredService<IOutboxStore>();
        await using (var batch = await store.ReadBatchAsync(3))
        {
            Assert.Equal(3, batch.Messages.Count);
            var ids = batch.Messages.Select(m => m.Id).ToArray();
            Assert.Equal(new OutboxSavedOutcomes(1, 1, 1), await batch.SaveAsync(ids[..1],
                new OutboxRetry[] { new(ids[1], 0, "temporary", TimeSpan.FromMinutes(1)) }));
        }

        // Reading writes nothing and a released row is never touched, so only the two outcomes write: the
        // pinned DeleteMessage completion deletes, the retry updates.
        Assert.Equal([.. Times(3, $"INSERT {Main} on"), $"DELETE {Dispatch} off", $"UPDATE {Dispatch} off"], await WritesAsync());
    }

    [Fact]
    public async Task WithoutDispatchSource_StoreWritesOnTheMainSource()
    {
        await using var main = Source(Main);
        await using var provider = Provider(main, dispatch: null);
        await SaveAsync(provider, 2);

        var store = provider.GetRequiredService<IOutboxStore>();
        await using (var batch = await store.ReadBatchAsync(2))
            Assert.Equal(2, (await batch.SaveAsync(batch.Messages.Select(m => m.Id).ToArray(), default)).Completed);

        Assert.Equal([.. Times(2, $"INSERT {Main} on"), .. Times(2, $"DELETE {Main} on")], await WritesAsync());
    }

    [Fact]
    public async Task FullCycle_OverAnUnsynchronizedSource_PublishesAndCompletesEveryMessageOnce()
    {
        await using var main = Source(Main);
        await using var dispatch = Source(Dispatch, synchronousCommit: false);
        var publisher = new RecordingPublisher();
        await using var provider = Provider(main, dispatch, publisher);
        await SaveAsync(provider, 5);

        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        var result = await dispatcher.DispatchAsync();
        Assert.Equal(new OutboxDispatchResult(5, 5, 0, 0), result);
        Assert.Equal(default, await dispatcher.DispatchAsync());

        Assert.Equal([.. Times(5, $"INSERT {Main} on"), .. Times(5, $"DELETE {Dispatch} off")], await WritesAsync());
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Empty(await db.OutboxMessages.ToListAsync());
        Assert.Equal(5, publisher.Ids.Distinct().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_OverAnUnsynchronizedSource_WaitsForTheDisk(bool many)
    {
        await using var main = Source(Main);
        await using var dispatch = Source(Dispatch, synchronousCommit: false);
        await using var provider = Provider(main, dispatch);
        await SaveAsync(provider, 1);

        var store = provider.GetRequiredService<IOutboxStore>();
        Guid id;
        await using (var batch = await store.ReadBatchAsync(1))
        {
            id = batch.Messages.Single().Id;
            Assert.Equal(1, (await batch.SaveAsync(default, new OutboxRetry[] { new(id, 0, "terminal", null) })).Retried);
        }
        Assert.Equal(1, many ? await store.ReplayManyAsync(new OutboxDeadLetterFilter { FailedBefore = DateTime.UtcNow }) : await store.ReplayAsync(id));

        var writes = await WritesAsync();
        Assert.Equal($"UPDATE {Dispatch} off", writes[^2]);
        Assert.Equal($"UPDATE {Dispatch} on", writes[^1]);
    }

    [Fact]
    public async Task DispatchSource_WithAStoreAlreadyRegistered_IsRejected()
    {
        await using var main = Source(Main);
        await using var dispatch = Source(Dispatch, synchronousCommit: false);
        var services = new ServiceCollection();
        services.AddTestSchema().AddNpgsqlOutboxServices(main);

        var error = Assert.Throws<InvalidOperationException>(() => services.AddTestSchema().AddNpgsqlOutboxServices(main, dispatchDataSource: dispatch));

        Assert.Contains(nameof(IOutboxStore), error.Message);
    }

    private sealed class RecordingPublisher : IOutboxPublisher
    {
        public ConcurrentBag<Guid> Ids { get; } = [];
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Ids.Add(message.Id);
            return new(OutboxPublishResult.Published);
        }
    }
}

[Collection(Name)]
public sealed class SingleTableOutboxDispatchDataSourceTests(LayoutDatabases databases) : OutboxDispatchDataSourceTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxDispatchDataSourceTests";
}

[Collection(SingleTableOutboxDispatchDataSourceTests.Name)]
public sealed class SplitOutboxDispatchDataSourceTests(LayoutDatabases databases) : OutboxDispatchDataSourceTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableOutboxDispatchDataSourceTests.Name)]
public sealed class OutboxDispatchDataSourceTestsCollection : ICollectionFixture<LayoutDatabases>;
