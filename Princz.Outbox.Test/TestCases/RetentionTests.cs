using Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

public abstract class RetentionTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    /// <summary>The retention the Npgsql registration path builds for this layout.</summary>
    private static ServiceProvider NpgsqlPath(NpgsqlDataSource source, OutboxStorageLayout layout, OutboxCompletion? completion = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        if (completion is { } chosen) services.AddOutboxCompletion(chosen);
        services.AddOutboxStorageLayout(layout);
        return services.BuildServiceProvider();
    }

    // Both registration paths: EF (AddOutboxServices, layout from the model) and Npgsql (AddOutboxStorageLayout).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupService_DeletesProcessedRowsPastRetention_LeavesRecentRows(bool npgsqlPath)
    {
        // Arrange: processed retention needs processed rows, so this dispatches with MarkProcessed (not the default).
        await using var sp = TestDataFactory.BuildServiceProvider(TestDbContextFactory, completion: OutboxCompletion.MarkProcessed);
        var dbFactory = sp.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();

        using var setupContext = dbFactory.CreateDbContext();
        await setupContext.Database.ExecuteSqlRawAsync(Tables.Truncate);
        await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products CASCADE");

        // Create 10 messages and process them
        var (_, _) = await TestDataFactory.CreateTestData(dbFactory, count: 10);

        var harness = sp.GetRequiredService<ITestHarness>();
        await harness.Start();

        using var processorScope = sp.CreateScope();
        var outboxProcessor = processorScope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        await outboxProcessor.DispatchAsync(CancellationToken.None);

        // Insert 5 more messages that remain unprocessed
        var (_, _) = await TestDataFactory.CreateTestData(dbFactory, count: 5);

        // Run cleanup 8 days later, so the first 10 are past retention. (Backdating processed_on_utc instead would describe
        // messages processed before their id time; retention walks ids below the cutoff, so it would never see them.)
        var later = new LaterClock(TimeSpan.FromDays(8));

        // Act
        var cleanupOptions = Options.Create(new OutboxOptions
        {
            BatchSize = 100,
            PollInterval = TimeSpan.FromSeconds(60),
            PublishParallelism = 1,
            ProcessedRetentionDuration = TimeSpan.FromDays(7),
            FailedRetentionDuration = TimeSpan.FromDays(30),
            InboxRetentionDuration = TimeSpan.FromDays(7),
        });

        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var npgsql = NpgsqlPath(source, Layout);
        var retention = (npgsqlPath ? npgsql : sp).GetRequiredService<IOutboxRetention>();
        Assert.Equal(Layout, ((NpgsqlOutboxStore)retention).Layout);
        var cleanup = new OutboxCleanupService(
            retention,
            cleanupOptions,
            later,
            NullLogger<OutboxCleanupService>.Instance);

        await cleanup.CleanupAsync(CancellationToken.None);

        // Assert — only 5 unprocessed messages remain
        using var assertContext = dbFactory.CreateDbContext();
        var remaining = await assertContext.OutboxMessages.CountAsync();
        Assert.Equal(5, remaining);

        var allUnprocessed = await assertContext.OutboxMessages
            .AllAsync(m => m.ProcessedOnUtc == null);
        Assert.True(allUnprocessed);
        // Under Split no orphan record or state row is left behind either.
        foreach (var table in new[] { Tables.FirstInsert, Tables.State })
            Assert.Equal(5L, await assertContext.Database.SqlQueryRaw<long>($"SELECT count(*) AS \"Value\" FROM {table}").SingleAsync());
    }

    // Under DeleteMessage nothing is marked processed: published rows are gone at once, the processed purge finds
    // nothing, and dead letters still wait for FailedRetentionDuration and then go from every table.
    [Fact]
    public async Task DeleteMessage_LeavesNothingProcessed_AndRetentionStillPurgesDeadLetters()
    {
        await using var sp = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
        var dbFactory = sp.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();
        using (var setupContext = dbFactory.CreateDbContext())
        {
            await setupContext.Database.ExecuteSqlRawAsync(Tables.Truncate);
            await setupContext.Database.ExecuteSqlRawAsync("TRUNCATE data.products CASCADE");
        }
        await TestDataFactory.CreateTestData(dbFactory, count: 5);

        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var npgsql = NpgsqlPath(source, Layout, OutboxCompletion.DeleteMessage);
        var store = (NpgsqlOutboxStore)npgsql.GetRequiredService<IOutboxStore>();
        Assert.Equal(OutboxCompletion.DeleteMessage, store.Completion);
        await using (var batch = await store.ReadBatchAsync(10))
        {
            var ids = batch.Messages.Select(m => m.Id).ToArray();
            Assert.Equal(5, ids.Length);
            // Three published, two dead-lettered (a null delay).
            Assert.Equal(new OutboxSavedOutcomes(3, 2, 0), await batch.SaveAsync(ids[..3],
                ids[3..].Select(id => new OutboxRetry(id, 0, "terminal", null)).ToArray()));
        }
        Assert.Equal(2L, await CountAsync(source, Tables.State));
        Assert.Equal(2L, await CountAsync(source, Tables.FirstInsert));
        var backlog = await store.GetBacklogAsync();
        Assert.Null(backlog.OldestPending);
        Assert.Equal(2L, backlog.DeadLetters);

        var retention = npgsql.GetRequiredService<IOutboxRetention>();
        var later = DateTime.UtcNow.AddMinutes(1);
        // Dead letters inside their retention stay; there is nothing processed to purge.
        var kept = await retention.PurgeAsync(later, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(-1), 100);
        Assert.Equal((0, 0), (kept.Processed, kept.Failed));
        Assert.Equal(2L, await CountAsync(source, Tables.State));

        var purged = await retention.PurgeAsync(later, later, DateTime.UtcNow.AddDays(-1), 100);
        Assert.Equal((0, 2), (purged.Processed, purged.Failed));
        Assert.Equal(0L, await CountAsync(source, Tables.State));
        Assert.Equal(0L, await CountAsync(source, Tables.FirstInsert));
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, string table)
    {
        await using var command = source.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed class LaterClock(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + ahead;
    }

    [Fact]
    public async Task CleanupService_DeletesInboxRowsPastRetention()
    {
        // Arrange
        await using var sp = TestDataFactory.BuildServiceProvider(TestDbContextFactory);
        var dbFactory = sp.GetRequiredService<IDbContextFactory<FirstMicroserviceDbContext>>();

        using var setupContext = dbFactory.CreateDbContext();
        await setupContext.Database.ExecuteSqlRawAsync(TestSchema.In("TRUNCATE outbox.inbox_messages"));

        var pastCutoff = DateTime.UtcNow.AddDays(-8);
        var recent = DateTime.UtcNow.AddMinutes(-30);

        await setupContext.Database.ExecuteSqlRawAsync(
            TestSchema.In("INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc) VALUES ({0}, 1, {1})"),
            Guid.NewGuid(), pastCutoff);

        await setupContext.Database.ExecuteSqlRawAsync(
            TestSchema.In("INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc) VALUES ({0}, 1, {1})"),
            Guid.NewGuid(), recent);

        // Act
        var cleanupOptions = Options.Create(new OutboxOptions
        {
            BatchSize = 100,
            PollInterval = TimeSpan.FromSeconds(60),
            PublishParallelism = 1,
            ProcessedRetentionDuration = TimeSpan.FromDays(7),
            FailedRetentionDuration = TimeSpan.FromDays(30),
            InboxRetentionDuration = TimeSpan.FromDays(7),
        });

        var cleanup = new OutboxCleanupService(
            sp.GetRequiredService<IOutboxRetention>(),
            cleanupOptions,
            TimeProvider.System,
            NullLogger<OutboxCleanupService>.Instance);

        await cleanup.CleanupAsync(CancellationToken.None);

        // Assert — only 1 inbox_messages row remains (the recent one)
        using var assertContext = dbFactory.CreateDbContext();
        var remaining = await assertContext.InboxMessages.CountAsync();
        Assert.Equal(1, remaining);
    }

    private static readonly DateTime InboxCutoff = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>25 expired times, one minute apart, oldest first: three batches of <see cref="PurgeInboxAsync"/>.</summary>
    private static readonly DateTime[] ExpiredTimes = [.. Enumerable.Range(0, 25).Select(i => InboxCutoff.AddMinutes(i - 60))];

    [Fact]
    public async Task InboxPurge_EqualTimesSpanBatches_DeletesExactlyTheExpiredRows()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var same = InboxCutoff.AddHours(-1);
        // Newest first, so the table order is not the time order.
        var ids = await SeedInboxAsync(source,
        [
            InboxCutoff.AddMinutes(1), InboxCutoff,
            .. Enumerable.Range(1, 4).Select(i => InboxCutoff.AddMinutes(-i)),
            .. Enumerable.Repeat(same, 25),
            .. Enumerable.Range(1, 3).Select(i => same.AddMinutes(-i)),
        ]);

        Assert.Equal(32, await PurgeInboxAsync(store));
        Assert.Equal([ids[1], ids[0]], await InboxIdsAsync(source));
    }

    [Fact]
    public async Task InboxPurge_RowCommittedBehindThePosition_WaitsForTheNextPass()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await SeedInboxAsync(source, ExpiredTimes);
        // 15 rows are left only after the first batch.
        await CreateInboxDeleteTriggerAsync(source, TestSchema.In("""
            IF (SELECT count(*) FROM outbox.inbox_messages) = 15 THEN
                INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc)
                VALUES (gen_random_uuid(), 1, '2025-12-01Z');
            END IF;
            """));
        try
        {
            Assert.Equal(25, await PurgeInboxAsync(store));
            Assert.Single(await InboxIdsAsync(source));
            Assert.Equal(1, await PurgeInboxAsync(store));
            Assert.Empty(await InboxIdsAsync(source));
        }
        finally
        {
            await DropInboxDeleteTriggerAsync(source);
        }
    }

    [Fact]
    public async Task InboxPurge_OldestRowLocked_DeletesTheOthersWithoutWaiting()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var ids = await SeedInboxAsync(source, ExpiredTimes);
        await using (var holder = await source.OpenConnectionAsync())
        await using (var transaction = await holder.BeginTransactionAsync())
        {
            await using (var hold = new NpgsqlCommand(TestSchema.In("SELECT 1 FROM outbox.inbox_messages WHERE message_id = $1 FOR UPDATE"), holder, transaction))
            {
                hold.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ids[0] });
                await hold.ExecuteNonQueryAsync();
            }
            Assert.Equal(24, await PurgeInboxAsync(store).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal([ids[0]], await InboxIdsAsync(source));
        }

        Assert.Equal(1, await PurgeInboxAsync(store));
        Assert.Empty(await InboxIdsAsync(source));
    }

    [Fact]
    public async Task InboxPurge_TwoStoresAtOnce_DeleteEveryExpiredRowOnce()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var first = PooledStore(source);
        using var second = PooledStore(source);
        await SeedInboxAsync(source, Enumerable.Range(0, 1000).Select(i => InboxCutoff.AddSeconds(i / 25 - 60)));

        var counts = await Task.WhenAll(Task.Run(() => PurgeInboxAsync(first)), Task.Run(() => PurgeInboxAsync(second)));
        // A pass skips the rows the other has locked, so a batch can come back short and end that pass early. Only the total
        // is guaranteed, after one more pass that runs alone.
        var rest = await PurgeInboxAsync(first);

        Assert.Equal(1000, counts.Sum() + rest);
        Assert.Empty(await InboxIdsAsync(source));
    }

    [Fact]
    public async Task InboxPurge_CanceledInALaterBatch_KeepsTheFirstBatchAndANewPassDeletesTheRest()
    {
        const long key = 20251223;
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var ids = await SeedInboxAsync(source, ExpiredTimes);
        // 5 rows are left inside the second batch, which then waits for the test's lock.
        await CreateInboxDeleteTriggerAsync(source, TestSchema.In($"""
            IF (SELECT count(*) FROM outbox.inbox_messages) = 5 THEN
                PERFORM pg_advisory_xact_lock({key});
            END IF;
            """));
        try
        {
            await using (var holder = await source.OpenConnectionAsync())
            await using (var transaction = await holder.BeginTransactionAsync())
            {
                await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", holder, transaction))
                    await hold.ExecuteNonQueryAsync();
                using var cancellation = new CancellationTokenSource();
                var purge = PurgeInboxAsync(store, cancellation.Token);
                using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                {
                    while (await CountAsync(source, $"pg_locks WHERE locktype = 'advisory' AND objid = {key} AND NOT granted") == 0)
                        await Task.Delay(20, limit.Token);
                }

                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => purge.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(ids[10..], await InboxIdsAsync(source));
            }

            Assert.Equal(15, await PurgeInboxAsync(store));
            Assert.Empty(await InboxIdsAsync(source));
        }
        finally
        {
            await DropInboxDeleteTriggerAsync(source);
        }
    }

    /// <summary>One pass in batches of 10; returns the inbox rows deleted.</summary>
    private static async Task<int> PurgeInboxAsync(NpgsqlPooledOutboxStore store, CancellationToken ct = default) =>
        (await store.PurgeAsync(InboxCutoff, InboxCutoff, InboxCutoff, batchSize: 10, ct)).Inbox;

    /// <summary>Replaces the inbox rows with one per time, and returns their message ids in the same order.</summary>
    private static async Task<Guid[]> SeedInboxAsync(NpgsqlDataSource source, IEnumerable<DateTime> times)
    {
        var processed = times.ToArray();
        var ids = Array.ConvertAll(processed, _ => Guid.NewGuid());
        await ExecuteAsync(source, TestSchema.In("TRUNCATE outbox.inbox_messages"));
        await using var command = source.CreateCommand(
            TestSchema.In("INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc) SELECT id, 1, t FROM unnest($1, $2) AS u(id, t)"));
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        command.Parameters.Add(new NpgsqlParameter<DateTime[]> { TypedValue = processed });
        await command.ExecuteNonQueryAsync();
        return ids;
    }

    /// <summary>The message ids left in the inbox, oldest first.</summary>
    private static async Task<Guid[]> InboxIdsAsync(NpgsqlDataSource source)
    {
        await using var command = source.CreateCommand(TestSchema.In("SELECT ARRAY(SELECT message_id FROM outbox.inbox_messages ORDER BY processed_on_utc)"));
        return (Guid[])(await command.ExecuteScalarAsync())!;
    }

    private static Task CreateInboxDeleteTriggerAsync(NpgsqlDataSource source, string body) => ExecuteAsync(source, TestSchema.In($"""
        CREATE FUNCTION outbox.test_inbox_deleted() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN {body} RETURN NULL; END $$;
        CREATE TRIGGER test_inbox_deleted AFTER DELETE ON outbox.inbox_messages
            FOR EACH STATEMENT EXECUTE FUNCTION outbox.test_inbox_deleted();
        """));

    private static Task DropInboxDeleteTriggerAsync(NpgsqlDataSource source) =>
        ExecuteAsync(source, TestSchema.In("DROP FUNCTION outbox.test_inbox_deleted() CASCADE"));

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}

[Collection(Name)]
public sealed class SingleTableRetentionTests(LayoutDatabases databases) : RetentionTests(databases, OutboxStorageLayout.SingleTable)
{
internal const string Name = "RetentionTests";
}

[Collection(SingleTableRetentionTests.Name)]
public sealed class SplitRetentionTests(LayoutDatabases databases) : RetentionTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableRetentionTests.Name)]
public sealed class RetentionTestsCollection : ICollectionFixture<LayoutDatabases>;

/// <summary>The hosted loop, without a database: a failing purge is logged, the next tick runs again and a stop ends it.</summary>
public sealed class OutboxCleanupServiceLoopTests
{
private sealed class ThrowingRetention : IOutboxRetention
{
    private int _calls;
    internal TaskCompletionSource SecondCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore,
        int batchSize, CancellationToken ct = default)
    {
        if (Interlocked.Increment(ref _calls) == 2) SecondCall.TrySetResult();
        return ValueTask.FromException<OutboxPurged>(new InvalidOperationException("purge failed"));
    }
}

/// <summary>Ticks only when the test fires the one timer the service creates.</summary>
private sealed class TickClock : TimeProvider
{
    internal TaskCompletionSource<Action> Timer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Timer.TrySetResult(() => callback(state));
        return new NoTimer();
    }
    private sealed class NoTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

[Fact]
public async Task FailingPurge_RunsAgainOnTheNextTick_AndStopEndsTheLoop()
{
    var retention = new ThrowingRetention();
    var clock = new TickClock();
    using var cleanup = new OutboxCleanupService(retention, Options.Create(new OutboxOptions()), clock,
        NullLogger<OutboxCleanupService>.Instance);
    await cleanup.StartAsync(CancellationToken.None);
    var tick = await clock.Timer.Task.WaitAsync(TimeSpan.FromSeconds(10));
    tick();
    await retention.SecondCall.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await cleanup.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    Assert.True(cleanup.ExecuteTask!.IsCompleted);
}
}
