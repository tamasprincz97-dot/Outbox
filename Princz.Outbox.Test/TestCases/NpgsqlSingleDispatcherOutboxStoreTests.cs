using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class NpgsqlSingleDispatcherOutboxStoreTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    public async Task InitializeAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS outbox.write_audit (seq bigserial PRIMARY KEY, write text NOT NULL);
            CREATE OR REPLACE FUNCTION outbox.audit_write() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO outbox.write_audit (write)
                VALUES (TG_OP || ' ' || current_setting('application_name') || ' ' || current_setting('synchronous_commit'));
                RETURN NULL;
            END $$;
            DROP TRIGGER IF EXISTS audit_write ON outbox.outbox_messages;
            CREATE TRIGGER audit_write AFTER INSERT OR UPDATE ON outbox.outbox_messages
                FOR EACH ROW EXECUTE FUNCTION outbox.audit_write();
            TRUNCATE outbox.outbox_messages, outbox.write_audit;
            """);
    }

    public async Task DisposeAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS audit_write ON outbox.outbox_messages;");
    }

    private NpgsqlDataSource Source(string name, bool synchronousCommit = true)
    {
        var builder = new NpgsqlDataSourceBuilder($"{TestDbContextFactory.ConnectionString};Application Name={name}");
        builder.ConnectionStringBuilder.Options = $"-c synchronous_commit={(synchronousCommit ? "on" : "off")}";
        return builder.Build();
    }

    private static ServiceProvider Provider(NpgsqlDataSource main, NpgsqlDataSource? dispatch = null, IOutboxPublisher? publisher = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNpgsqlOutboxServices(main, dispatchDataSource: dispatch, singleDispatcher: true);
        services.AddSystemTextJsonSerializer(TestDataFactory.OutboxJsonSerializerOptions);
        if (publisher is not null) services.AddSingleton(publisher);
        return services.BuildServiceProvider();
    }

    private static async Task SaveAsync(IServiceProvider provider, int count)
    {
        await using var unit = await provider.GetRequiredService<IOutboxUnitOfWorkProvider>().CreateUnitOfWork();
        for (var i = 0; i < count; i++)
            unit.AddOutboxMessage(new ProductAddedEvent { Id = i, Name = $"message-{i}", CreationDate = DateTime.UtcNow, OutboxMessageId = Guid.NewGuid() });
        await unit.CommitAsync();
    }

    private async Task<List<string>> WritesAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        return await db.Database.SqlQueryRaw<string>("""SELECT write AS "Value" FROM outbox.write_audit ORDER BY seq""").ToListAsync();
    }

    private async Task TerminateAsync(string applicationName)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlAsync($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = {applicationName}");
        // Terminating only signals the session, and the lock frees when it has exited.
        for (var i = 0; i < 100; i++)
        {
            var remaining = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE application_name = {applicationName}""").SingleAsync();
            if (remaining == 0) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Session {applicationName} did not exit.");
    }

    private async Task RejectUpdatesAsync(bool reject)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(reject
            ? """
              CREATE OR REPLACE FUNCTION outbox.reject_update() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'writes rejected'; END $$;
              CREATE TRIGGER reject_update BEFORE UPDATE ON outbox.outbox_messages FOR EACH ROW EXECUTE FUNCTION outbox.reject_update();
              """
            : "DROP TRIGGER reject_update ON outbox.outbox_messages;");
    }

    private static async Task AssertLostAsync(Func<Task> operation)
    {
        var error = await Record.ExceptionAsync(operation);
        Assert.True(error is NpgsqlException or InvalidOperationException, $"Unexpected failure: {error}");
    }

    private static NpgsqlSingleDispatcherOutboxStore Store(NpgsqlDataSource source) => new(source);

    [Fact]
    public async Task OnlyTheHolderReads_AndAStandbyTakesOverWhenItStops()
    {
        await using var main = Source("single-main");
        await using var provider = Provider(main);
        await SaveAsync(provider, 2);
        await using var firstSource = Source("single-first");
        await using var secondSource = Source("single-second");
        var first = Store(firstSource);
        await using var second = Store(secondSource);

        using (var held = await first.ClaimAsync(2, "first", Lease)) Assert.Equal(2, held.Count);
        using (var standby = await second.ClaimAsync(2, "second", Lease)) Assert.Equal(0, standby.Count);

        await first.DisposeAsync();

        using var takenOver = await second.ClaimAsync(2, "second", Lease);
        Assert.Equal(2, takenOver.Count);
    }

    [Fact]
    public async Task FullCycle_PublishesAndCompletesEveryMessageOnce_AndAClaimWritesNothing()
    {
        await using var main = Source("single-main");
        var publisher = new RecordingPublisher();
        await using var provider = Provider(main, publisher: publisher);
        await SaveAsync(provider, 5);

        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        Assert.Equal(new OutboxDispatchResult(5, 5, 5, 0, 0), await dispatcher.DispatchAsync("worker"));
        Assert.Equal(default, await dispatcher.DispatchAsync("worker"));

        // Five inserts and five completions: the claim itself updated no row.
        Assert.Equal(10, (await WritesAsync()).Count);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.ToListAsync();
        Assert.All(rows, m => Assert.NotNull(m.ProcessedOnUtc));
        Assert.Equal(rows.Select(m => m.Id).Order(), publisher.Ids.Order());
    }

    [Fact]
    public async Task LostSession_FencesTheOldHolder_AndTheStandbyReadsTheUnfinishedRows()
    {
        await using var main = Source("single-main");
        await using var provider = Provider(main);
        await SaveAsync(provider, 1);
        await using var oldSource = Source("single-old");
        await using var newSource = Source("single-new");
        await using var oldHolder = Store(oldSource);
        await using var newHolder = Store(newSource);
        using var held = await oldHolder.ClaimAsync(1, "old", Lease);
        var id = held[0].Id;

        await TerminateAsync("single-old");

        await AssertLostAsync(async () => await oldHolder.CompleteAsync(new[] { id }, "old"));
        await using (var db = TestDbContextFactory.CreateDbContext())
            Assert.Null((await db.OutboxMessages.SingleAsync()).ProcessedOnUtc);

        using var reread = await newHolder.ClaimAsync(1, "new", Lease);
        Assert.Equal(id, reread[0].Id);
        Assert.Equal(1, await newHolder.CompleteAsync(new[] { id }, "new"));

        // Having lost the session, the old holder is now a standby rather than a second reader.
        await SaveAsync(provider, 1);
        using var standby = await oldHolder.ClaimAsync(1, "old", Lease);
        Assert.Equal(0, standby.Count);
    }

    [Fact]
    public async Task Renew_ReportsTheBatchWhileHeld_AndNothingOnceTheSessionIsLost()
    {
        await using var main = Source("single-main");
        await using var provider = Provider(main);
        await SaveAsync(provider, 3);
        await using var source = Source("single-renew");
        await using var store = Store(source);
        using var held = await store.ClaimAsync(3, "owner", Lease);
        Assert.Equal(3, await store.RenewAsync("owner", Lease));

        await TerminateAsync("single-renew");

        await AssertLostAsync(async () => await store.RenewAsync("owner", Lease));
        Assert.Equal(0, await store.RenewAsync("owner", Lease));
    }

    [Fact]
    public async Task SessionLostMidPublish_LeavesTheRowForTheStandby()
    {
        await using var main = Source("single-main");
        var publisher = new RecordingPublisher { BeforePublish = () => TerminateAsync("single-midpublish") };
        await using var provider = Provider(main);
        await SaveAsync(provider, 1);
        await using var source = Source("single-midpublish");
        await using var store = Store(source);
        var dispatcher = new OutboxDispatcher(store, publisher, Microsoft.Extensions.Options.Options.Create(new Princz.Outbox.Outbox.Options.OutboxOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxDispatcher>.Instance);

        await AssertLostAsync(async () => await dispatcher.DispatchAsync("old"));
        Assert.Single(publisher.Ids);

        await using var standbySource = Source("single-standby");
        await using var standby = Store(standbySource);
        using var reread = await standby.ClaimAsync(1, "new", Lease);
        Assert.Equal(publisher.Ids.Single(), reread[0].Id);
    }

    [Fact]
    public async Task RejectedWrites_StopFurtherReads_AndTheOutcomesAreSavedOnRecovery()
    {
        await using var main = Source("single-main");
        await using var provider = Provider(main);
        await SaveAsync(provider, 2);
        await using var source = Source("single-reject");
        await using var store = Store(source);

        Guid completed, failed;
        using (var held = await store.ClaimAsync(2, "owner", Lease)) (completed, failed) = (held[0].Id, held[1].Id);
        await RejectUpdatesAsync(true);
        await Assert.ThrowsAsync<PostgresException>(async () => await store.CompleteAsync(new[] { completed }, "owner"));
        await Assert.ThrowsAsync<PostgresException>(async () => await store.RetryAsync(new OutboxRetry[] { new(failed, 0, "temporary") }, "owner", [TimeSpan.FromHours(1), TimeSpan.FromHours(1)]));

        // The rows are still readable, and sending them again is what this must prevent.
        await Assert.ThrowsAsync<PostgresException>(async () => await store.ClaimAsync(2, "owner", Lease));

        await RejectUpdatesAsync(false);
        using var after = await store.ClaimAsync(2, "owner", Lease);
        Assert.Equal(0, after.Count);
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.NotNull((await db.OutboxMessages.SingleAsync(m => m.Id == completed)).ProcessedOnUtc);
        Assert.Equal(1, (await db.OutboxMessages.SingleAsync(m => m.Id == failed)).RetryCount);
    }

    [Fact]
    public async Task Claim_AfterDispose_IsRefused()
    {
        await using var source = Source("single-disposed");
        var store = Store(source);
        await store.DisposeAsync();
        await store.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await store.ClaimAsync(1, "owner", Lease));
    }

    [Fact]
    public async Task Retry_BacksOffThenDeadLetters_AndReplayWaitsForTheDisk()
    {
        await using var main = Source("single-main");
        await using var provider = Provider(main);
        await SaveAsync(provider, 1);
        await using var source = Source("single-retry", synchronousCommit: false);
        await using var store = Store(source);

        Guid id;
        using (var held = await store.ClaimAsync(1, "owner", Lease)) id = held[0].Id;
        Assert.Equal(1, await store.RetryAsync(new OutboxRetry[] { new(id, 0, "temporary") }, "owner", [TimeSpan.FromHours(1), TimeSpan.FromHours(2)]));
        using (var waiting = await store.ClaimAsync(1, "owner", Lease)) Assert.Equal(0, waiting.Count);

        Assert.Equal(1, await store.RetryAsync(new OutboxRetry[] { new(id, 1, "terminal") }, "owner", [TimeSpan.Zero, TimeSpan.Zero]));
        Assert.Equal(id, Assert.Single(await store.GetDeadLettersAsync(10)).Id);
        using (var dead = await store.ClaimAsync(1, "owner", Lease)) Assert.Equal(0, dead.Count);

        Assert.Equal(1, await store.ReplayAsync(id));
        Assert.Equal("UPDATE single-retry on", (await WritesAsync())[^1]);
        using var replayed = await store.ClaimAsync(1, "owner", Lease);
        Assert.Equal(id, replayed[0].Id);
        Assert.Equal(0, replayed[0].RetryCount);
    }

    [Fact]
    public async Task Release_LeavesTheRowReadableWithoutSpendingARetry()
    {
        await using var main = Source("single-main");
        await using var provider = Provider(main);
        await SaveAsync(provider, 1);
        await using var source = Source("single-release");
        await using var store = Store(source);

        Guid id;
        using (var held = await store.ClaimAsync(1, "owner", Lease)) id = held[0].Id;
        Assert.Equal(1, await store.ReleaseAsync(new[] { id }, "owner"));

        using var again = await store.ClaimAsync(1, "owner", Lease);
        Assert.Equal(id, again[0].Id);
        Assert.Equal(0, again[0].RetryCount);
    }

    [Fact]
    public async Task ALeaseFromAClaimingDispatcher_IsRespected()
    {
        await using var main = Source("single-main");
        await using var provider = Provider(main);
        await SaveAsync(provider, 1);
        await using var claiming = new NpgsqlOutboxStore(main);
        await using var source = Source("single-lease");
        await using var store = Store(source);

        Guid id;
        using (var leased = await claiming.ClaimAsync(1, "claiming", Lease)) id = leased[0].Id;
        using (var waiting = await store.ClaimAsync(1, "owner", Lease)) Assert.Equal(0, waiting.Count);
        Assert.Equal(0, await store.CompleteAsync(new[] { id }, "owner"));
        Assert.Equal(0, await store.RetryAsync(new OutboxRetry[] { new(id, 0, "temporary") }, "owner", [TimeSpan.Zero, TimeSpan.Zero]));

        Assert.Equal(1, await claiming.ReleaseAsync(new[] { id }, "claiming"));
        using var free = await store.ClaimAsync(1, "owner", Lease);
        Assert.Equal(id, free[0].Id);
    }

    [Fact]
    public async Task Registration_DispatchesOnTheDispatchSource_AndSavesOnTheMainSource()
    {
        await using var main = Source("single-main");
        await using var dispatch = Source("single-dispatch", synchronousCommit: false);
        var publisher = new RecordingPublisher();
        await using var provider = Provider(main, dispatch, publisher);
        await SaveAsync(provider, 2);
        Assert.IsType<NpgsqlSingleDispatcherOutboxStore>(provider.GetRequiredService<IOutboxStore>());

        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync("worker");

        Assert.Equal(["INSERT single-main on", "INSERT single-main on", "UPDATE single-dispatch off", "UPDATE single-dispatch off"], await WritesAsync());
    }

    [Fact]
    public async Task Registration_WithAStoreAlreadyRegistered_IsRejected()
    {
        await using var main = Source("single-main");
        var services = new ServiceCollection();
        services.AddNpgsqlOutboxServices(main);

        var error = Assert.Throws<InvalidOperationException>(() => services.AddNpgsqlOutboxServices(main, singleDispatcher: true));

        Assert.Contains(nameof(IOutboxStore), error.Message);
    }

    [Fact]
    public async Task OneConnectionPool_IsRejected_BecauseTheHolderWouldKeepIt()
    {
        await using var oneSlot = NpgsqlDataSource.Create($"{TestDbContextFactory.ConnectionString};Maximum Pool Size=1");
        await using var main = Source("single-main");

        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddNpgsqlOutboxServices(oneSlot, singleDispatcher: true));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddNpgsqlOutboxServices(main, dispatchDataSource: oneSlot, singleDispatcher: true));
        Assert.Throws<ArgumentException>(() => new NpgsqlSingleDispatcherOutboxStore(oneSlot));
    }

    [Fact]
    public async Task TwoConnectionPool_LeavesRoomForWritesAndAdministrationWhileHoldingTheLock()
    {
        await using var twoSlots = NpgsqlDataSource.Create($"{TestDbContextFactory.ConnectionString};Maximum Pool Size=2;Timeout=2");
        await using var store = new NpgsqlSingleDispatcherOutboxStore(twoSlots);

        using (var batch = await store.ClaimAsync(10, "holder", Lease))
            Assert.Equal(0, batch.Count);

        await using (var writer = await twoSlots.OpenConnectionAsync())
            Assert.Equal(System.Data.ConnectionState.Open, writer.State);
        Assert.Empty(await store.GetDeadLettersAsync(10));
    }

    [Fact]
    public async Task UnpooledSource_IsAccepted_BecauseItHasNoConnectionLimit()
    {
        await using var unpooled = NpgsqlDataSource.Create($"{TestDbContextFactory.ConnectionString};Pooling=false;Maximum Pool Size=1");
        await using var store = new NpgsqlSingleDispatcherOutboxStore(unpooled);

        Assert.Empty(await store.GetDeadLettersAsync(10));
    }

    private sealed class RecordingPublisher : IOutboxPublisher
    {
        public ConcurrentBag<Guid> Ids { get; } = [];
        public Func<Task>? BeforePublish { get; init; }
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            if (BeforePublish is not null) await BeforePublish();
            Ids.Add(message.Id);
        }
    }
}
