using Princz.Outbox.Test.TestUtils;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

public abstract class OutboxDispatcherContractTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    private async Task SeedAsync(int count, bool truncate = true, int firstContent = 0)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        if (truncate) await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        for (var i = 0; i < count; i++)
        {
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i)), TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [(byte)(firstContent + i)]
            });
        }

        await db.SaveChangesAsync();
    }

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, TimeSpan? timeout = null, int parallelism = 2) =>
        new(store, publisher, Options.Create(new OutboxOptions
        {
            BatchSize = 10, PublishParallelism = parallelism,
            PublishBatchTimeout = timeout ?? TimeSpan.FromSeconds(5),
            RetryIntervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)]
        }), NullLogger<OutboxDispatcher>.Instance);

    [Fact]
    public async Task EfRegistration_HoldsTheRowLockWhilePublishing()
    {
        await SeedAsync(1);
        var publisher = new BlockingPublisher();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(TestDbContextFactory);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddOutboxServices<FirstMicroserviceDbContext>();
        services.Configure<OutboxOptions>(o => { o.PublishBatchTimeout = TimeSpan.FromSeconds(5); });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatch = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync().AsTask();
        await publisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            using var competitor = PooledStore(source);
            await using var batch = await competitor.ReadBatchAsync(1);
            Assert.Empty(batch.Messages);
        }
        finally { publisher.Release.TrySetResult(); }
        Assert.Equal(1, (await dispatch.WaitAsync(TimeSpan.FromSeconds(10))).Acknowledged);
    }

    [Fact]
    public async Task MixedBatch_PublishesHealthyMessagesAndBatchesFailedOutcomes()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var result = await Dispatcher(store, new SelectivelyFailingPublisher()).DispatchAsync();
        Assert.Equal(3, result.Acquired);
        Assert.Equal(2, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(2, await db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null));
        var retry = await db.OutboxMessages.SingleAsync(m => m.ProcessedOnUtc == null);
        Assert.Equal(1, retry.RetryCount);
        Assert.NotNull(retry.NextRetryAt);
    }

    [Fact]
    public async Task SlowPublisher_KeepsItsRowsFromACompetingReaderUntilSaved()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new BlockingPublisher();
        var task = Dispatcher(store, publisher).DispatchAsync().AsTask();
        await publisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            // No lease to expire: however long the broker waits, the open transaction keeps the row.
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            await using var competing = await store.ReadBatchAsync(1);
            Assert.Empty(competing.Messages);
        }
        finally { publisher.Release.TrySetResult(); }
        Assert.Equal(1, (await task.WaitAsync(TimeSpan.FromSeconds(10))).Acknowledged);
    }

    [Fact]
    public async Task PublishDeadline_WithNoSuccessInTheBatch_IsAnOutageThatSpendsNoRetries()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var result = await Dispatcher(store, new BlockingPublisher(), timeout: TimeSpan.FromMilliseconds(100)).DispatchAsync();
        Assert.Equal(0, result.Acknowledged);
        Assert.Equal(0, result.Retried);
        Assert.Equal(1, result.Released);
        Assert.True(result.PublisherUnavailable);
        await using var db = TestDbContextFactory.CreateDbContext();
        var row = await db.OutboxMessages.SingleAsync();
        Assert.Equal(0, row.RetryCount);
    }

    [Fact]
    public async Task PublishDeadline_AfterASuccess_SpendsARetryForTheHungMessage()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var result = await Dispatcher(store, new BlockingAfterFirstPublisher(), timeout: TimeSpan.FromMilliseconds(300), parallelism: 1).DispatchAsync();
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.Equal(1, result.Released);
        Assert.False(result.PublisherUnavailable);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        Assert.Equal([0, 1, 0], rows.Select(m => m.RetryCount));
    }

    [Fact]
    public async Task UnavailableException_WithNoSuccess_SpendsNoRetryButBadMessagesStillDo()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new DelegatePublisher(static m => m.Content.Span[0] == 0
            ? OutboxPublishResult.Failed("poison")
            : OutboxPublishResult.Unavailable("broker down"));
        var result = await Dispatcher(store, publisher).DispatchAsync();
        Assert.Equal(1, result.Retried);
        Assert.Equal(2, result.Released);
        Assert.True(result.PublisherUnavailable);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        Assert.Equal([1, 0, 0], rows.Select(m => m.RetryCount));
    }

    [Fact]
    public async Task UnavailableException_AfterASuccess_SpendsARetry()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new DelegatePublisher(static m => m.Content.Span[0] == 0 ? OutboxPublishResult.Published : OutboxPublishResult.Unavailable("flapping"));
        var result = await Dispatcher(store, publisher).DispatchAsync();
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.False(result.PublisherUnavailable);
    }

    [Fact]
    public async Task OutageIndependentOfMessage_AfterASuccess_SpendsNoRetryAndReportsTheOutage()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new DelegatePublisher(static m => m.Content.Span[0] == 0
            ? OutboxPublishResult.Published
            : OutboxPublishResult.Outage("exchange missing"));
        var result = await Dispatcher(store, publisher).DispatchAsync();
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(0, result.Retried);
        Assert.Equal(1, result.Released);
        Assert.True(result.PublisherUnavailable);
    }

    [Fact]
    public async Task DueLane_AloneUnavailableRowSpendsItsRetries_OnlyAnIndependentOutageDoesNot()
    {
        await SeedAsync(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() - interval '1 minute'");
        }

        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);

        var outage = await Dispatcher(store, new DelegatePublisher(static _ =>
            OutboxPublishResult.Outage("connection closed"))).DispatchAsync(OutboxReadLane.Due);
        Assert.True(outage.PublisherUnavailable);
        Assert.Empty(await store.GetDeadLettersAsync(10));

        // No other row shares the batch to prove the broker reachable, yet the row is charged and reaches its limit.
        var unroutable = await Dispatcher(store, new DelegatePublisher(static _ =>
            OutboxPublishResult.Unavailable("unroutable"))).DispatchAsync(OutboxReadLane.Due);
        Assert.False(unroutable.PublisherUnavailable);
        Assert.Single(await store.GetDeadLettersAsync(10));
    }

    /// <summary>Seeds <paramref name="due"/> rows on their last attempt, due now (content 0, 1 ...), then one fresh row (content 0).</summary>
    private async Task SeedDueAndFreshAsync(int due)
    {
        await SeedAsync(due);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() - interval '1 minute'");
        }
        await SeedAsync(1, truncate: false);
    }

    private static OutboxDispatcher ClockedDispatcher(IOutboxStore store, Func<OutboxStoredMessage, OutboxPublishResult> outcome,
        ManualClock clock, TimeSpan? chargeUnavailableAfter = null) =>
        new(store, new DelegatePublisher(outcome), Options.Create(new OutboxOptions
        {
            BatchSize = 10, PublishParallelism = 2, PublishBatchTimeout = TimeSpan.FromSeconds(5),
            RetryIntervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)], ChargeUnavailableAfter = chargeUnavailableAfter,
        }), NullLogger<OutboxDispatcher>.Instance, clock);

    private async Task<int> DueRetryCountAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        return (await db.OutboxMessages.AsNoTracking().ToListAsync()).Max(m => m.RetryCount);
    }

    [Fact]
    public async Task DueLane_DuringAFreshOutageOfThisProcess_SpendsNoRetry()
    {
        await SeedDueAndFreshAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var dispatcher = ClockedDispatcher(store, static _ => OutboxPublishResult.Unavailable("broker down"), new ManualClock());

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.True(due.PublisherUnavailable);
        Assert.Equal(0, due.Retried);
        Assert.Empty(await store.GetDeadLettersAsync(10));
        Assert.Equal(1, await DueRetryCountAsync());
    }

    [Fact]
    public async Task DueLane_AfterAFreshPublishEndedTheOutage_IsCharged()
    {
        await SeedDueAndFreshAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var outcome = OutboxPublishResult.Unavailable("broker down");
        var dispatcher = ClockedDispatcher(store, _ => outcome, new ManualClock());

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        outcome = OutboxPublishResult.Published;
        Assert.Equal(1, (await dispatcher.DispatchAsync()).Acknowledged);
        outcome = OutboxPublishResult.Unavailable("unroutable");
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.False(due.PublisherUnavailable);
        Assert.Single(await store.GetDeadLettersAsync(10));
    }

    [Fact]
    public async Task DueLane_AfterTheFreshOutageMarkIsOld_IsCharged()
    {
        await SeedDueAndFreshAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var clock = new ManualClock();
        var dispatcher = ClockedDispatcher(store, static _ => OutboxPublishResult.Unavailable("broker down"), clock);

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        // PublishBatchTimeout (5 s) + 31 s: the fresh lane has not read for longer than a batch and the worker's longest pause.
        clock.Advance(TimeSpan.FromSeconds(5 + 31));
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.False(due.PublisherUnavailable);
        Assert.Single(await store.GetDeadLettersAsync(10));
    }

    [Fact]
    public async Task DueLane_DuringAFreshOutage_ChargesUnavailableBesideAPublishedSibling()
    {
        await SeedDueAndFreshAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        Func<OutboxStoredMessage, OutboxPublishResult> outcome = static _ => OutboxPublishResult.Unavailable("broker down");
        var dispatcher = ClockedDispatcher(store, m => outcome(m), new ManualClock());

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        outcome = static m => m.Content.Span[0] == 0 ? OutboxPublishResult.Published : OutboxPublishResult.Unavailable("unroutable");
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.False(due.PublisherUnavailable);
        Assert.Equal(1, due.Acknowledged);
        Assert.Equal("unroutable", Assert.Single(await store.GetDeadLettersAsync(10)).Error);
    }

    [Fact]
    public async Task FreshBatchChargedThroughChargeUnavailableAfter_EndsTheFreshOutageForTheDueLane()
    {
        await SeedDueAndFreshAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var clock = new ManualClock();
        var dispatcher = ClockedDispatcher(store, static _ => OutboxPublishResult.Unavailable("hangs"), clock,
            chargeUnavailableAfter: TimeSpan.FromSeconds(10));

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        // Well inside the mark's age limit (5 + 30 s), so only the charged batch can have ended it.
        clock.Advance(TimeSpan.FromSeconds(10));
        var charged = await dispatcher.DispatchAsync();
        Assert.False(charged.PublisherUnavailable);
        Assert.Equal(1, charged.Retried);

        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);
        Assert.False(due.PublisherUnavailable);
        Assert.Single(await store.GetDeadLettersAsync(10));
    }

    [Fact]
    public async Task DueLane_JustInsideTheFreshOutageMarkAge_SpendsNoRetry()
    {
        await SeedDueAndFreshAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var clock = new ManualClock();
        var dispatcher = ClockedDispatcher(store, static _ => OutboxPublishResult.Unavailable("broker down"), clock);

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        // PublishBatchTimeout (5 s) + 29 s: the fresh lane may still be in its pause or its next batch.
        clock.Advance(TimeSpan.FromSeconds(5 + 29));
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.True(due.PublisherUnavailable);
        Assert.Empty(await store.GetDeadLettersAsync(10));
    }

    [Fact]
    public async Task DueLane_WithAClockThatStartsAtZero_StillSeesTheFreshOutage()
    {
        await SeedDueAndFreshAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var dispatcher = ClockedDispatcher(store, static _ => OutboxPublishResult.Unavailable("broker down"), new ManualClock(start: 0));

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        Assert.True((await dispatcher.DispatchAsync(OutboxReadLane.Due)).PublisherUnavailable);
        Assert.Empty(await store.GetDeadLettersAsync(10));
    }

    [Fact]
    public async Task DueLane_AfterADuePublishEndedTheFreshOutage_IsCharged()
    {
        await SeedDueAndFreshAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        Func<OutboxStoredMessage, OutboxPublishResult> outcome = static _ => OutboxPublishResult.Unavailable("broker down");
        var dispatcher = ClockedDispatcher(store, m => outcome(m), new ManualClock());

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        // Content 0 is published; content 1 is released by an outage and read again by the next due batch.
        outcome = static m => m.Content.Span[0] == 0 ? OutboxPublishResult.Published : OutboxPublishResult.Outage("closed");
        Assert.Equal(1, (await dispatcher.DispatchAsync(OutboxReadLane.Due)).Acknowledged);
        outcome = static _ => OutboxPublishResult.Unavailable("unroutable");
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.False(due.PublisherUnavailable);
        Assert.Equal("unroutable", Assert.Single(await store.GetDeadLettersAsync(10)).Error);
    }

    [Fact]
    public async Task FreshBatchWithoutBrokerEvidence_KeepsTheFreshOutageForTheDueLane()
    {
        await SeedDueAndFreshAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var outcome = OutboxPublishResult.Unavailable("broker down");
        var dispatcher = ClockedDispatcher(store, _ => outcome, new ManualClock());

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        // Another version may know this type; the batch reached no broker.
        outcome = OutboxPublishResult.UnknownType;
        Assert.False((await dispatcher.DispatchAsync()).PublisherUnavailable);
        outcome = OutboxPublishResult.Unavailable("broker down");
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.True(due.PublisherUnavailable);
        Assert.Empty(await store.GetDeadLettersAsync(10));
    }

    [Theory]
    [InlineData(OutboxReadLane.Fresh)]
    [InlineData(OutboxReadLane.Due)]
    public async Task BatchThatStartedBeforeANewerFreshOutage_KeepsItsMarkForTheDueLane(OutboxReadLane olderLane)
    {
        // The due row on its last attempt (content 9) is not due yet, so the older batch cannot read it.
        await SeedAsync(1, firstContent: 9);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() + interval '1 hour'");
        }
        // The older batch: content 0 is published at once, content 1 waits.
        await SeedAsync(2, truncate: false);
        if (olderLane == OutboxReadLane.Due)
        {
            await using var db = TestDbContextFactory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute' WHERE next_retry_at IS NULL");
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new WaitingSecondPublisher();
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions
        {
            BatchSize = 10, PublishParallelism = 2, PublishBatchTimeout = TimeSpan.FromSeconds(5),
            RetryIntervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)],
        }), NullLogger<OutboxDispatcher>.Instance, new ManualClock());

        var older = dispatcher.DispatchAsync(olderLane).AsTask();
        try
        {
            await publisher.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // A fresh batch that starts while the older one publishes meets the outage and sets the mark.
            await SeedAsync(1, truncate: false, firstContent: 2);
            Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        }
        finally { publisher.Release.TrySetResult(); }
        var olderResult = await older.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, olderResult.Acknowledged);

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute' WHERE next_retry_at > now() + interval '30 minutes'");
        }
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.True(due.PublisherUnavailable);
        Assert.Equal(0, due.Retried);
        Assert.Empty(await store.GetDeadLettersAsync(10));
        await using var check = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, (await check.OutboxMessages.AsNoTracking().ToListAsync()).Single(m => m.Content[0] == 9).RetryCount);
    }

    [Fact]
    public async Task BatchThatStartedBeforeARenewedFreshOutage_KeepsTheRenewedMarkForTheDueLane()
    {
        // The due row on its last attempt (content 9) is not due yet, so the older batch cannot read it.
        await SeedAsync(1, firstContent: 9);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() + interval '1 hour'");
        }
        // The older due batch: content 0 is published at once, content 1 waits.
        await SeedAsync(2, truncate: false);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute' WHERE next_retry_at IS NULL");
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new WaitingSecondPublisher();
        var clock = new ManualClock();
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions
        {
            BatchSize = 10, PublishParallelism = 2, PublishBatchTimeout = TimeSpan.FromSeconds(5),
            RetryIntervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)],
        }), NullLogger<OutboxDispatcher>.Instance, clock);
        // A first fresh outage is marked before the older batch starts.
        await SeedAsync(1, truncate: false, firstContent: 3);
        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        // The renewed mark must take a new time: the due batch reads 61 seconds after the first mark, beyond the
        // 35 second limit, and 30 seconds after the renewed one.
        clock.Advance(TimeSpan.FromSeconds(30));

        var older = dispatcher.DispatchAsync(OutboxReadLane.Due).AsTask();
        try
        {
            await publisher.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // A fresh batch that starts while the older one publishes meets the outage again and renews the mark.
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        }
        finally { publisher.Release.TrySetResult(); }
        var olderResult = await older.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, olderResult.Acknowledged);

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute' WHERE next_retry_at > now() + interval '30 minutes'");
        }
        clock.Advance(TimeSpan.FromSeconds(30));
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.True(due.PublisherUnavailable);
        Assert.Equal(0, due.Retried);
        Assert.Empty(await store.GetDeadLettersAsync(10));
        await using var check = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, (await check.OutboxMessages.AsNoTracking().ToListAsync()).Single(m => m.Content[0] == 9).RetryCount);
    }

    [Fact]
    public async Task BatchThatStartedAfterTheFreshBatchThatMetTheOutage_EndsTheMark_AlsoWhenTheMarkIsSetWhileItPublishes()
    {
        var (due, deadLetters) = await HangingFreshBatchMarksWhileANewerDueBatchPublishesAsync(newestFreshBatchMarksFirst: false);

        Assert.False(due.PublisherUnavailable);
        Assert.Equal(1, due.Retried);
        Assert.Equal(1, deadLetters);
    }

    [Fact]
    public async Task BatchThatStartedBeforeTheNewestFreshBatchThatMetTheOutage_KeepsTheMark_WhenAnOlderFreshBatchMarksLast()
    {
        var (due, deadLetters) = await HangingFreshBatchMarksWhileANewerDueBatchPublishesAsync(newestFreshBatchMarksFirst: true);

        Assert.True(due.PublisherUnavailable);
        Assert.Equal(0, due.Retried);
        Assert.Equal(0, deadLetters);
    }

    [Fact]
    public async Task BatchThatStartedAfterTheFreshBatchThatMetTheOutage_EndsTheMark_AlsoWhenItEndedBeforeTheMarkIsSet()
    {
        var (due, deadLetters) = await HangingFreshBatchMarksWhileANewerDueBatchPublishesAsync(newestFreshBatchMarksFirst: false,
            newerBatchEndsFirst: true);

        Assert.False(due.PublisherUnavailable);
        Assert.Equal(1, due.Retried);
        Assert.Equal(1, deadLetters);
    }

    /// <summary>
    /// Due batch 1 starts, fresh batch 2 starts and hangs, and fresh batch 3 publishes and ends. The older success of batch 1,
    /// which ends after that, must not hide the newer one when batch 2 then marks an outage.
    /// </summary>
    [Fact]
    public async Task OlderSuccessAfterANewerOne_DoesNotKeepTheDueLaneFromCharging()
    {
        await SeedAsync(1, firstContent: 9);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() + interval '1 hour'");
        }
        await SeedAsync(2, truncate: false);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute' WHERE next_retry_at IS NULL");
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new WaitingSecondPublisher();
        var dispatcher = Dispatcher(store, publisher);

        var older = dispatcher.DispatchAsync(OutboxReadLane.Due).AsTask();
        try
        {
            await publisher.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await SeedAsync(1, truncate: false, firstContent: 5);
            var hanging = dispatcher.DispatchAsync().AsTask();
            await publisher.FreshWaiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await SeedAsync(1, truncate: false);
            Assert.Equal(1, (await dispatcher.DispatchAsync()).Acknowledged);
            publisher.Release.TrySetResult();
            Assert.Equal(1, (await older.WaitAsync(TimeSpan.FromSeconds(10))).Acknowledged);
            publisher.FreshRelease.TrySetResult();
            Assert.True((await hanging.WaitAsync(TimeSpan.FromSeconds(10))).PublisherUnavailable);
        }
        finally
        {
            publisher.FreshRelease.TrySetResult();
            publisher.Release.TrySetResult();
        }
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute' WHERE next_retry_at > now() + interval '30 minutes'");
        }

        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.False(due.PublisherUnavailable);
        Assert.Equal(1, due.Retried);
    }

    [Fact]
    public async Task FreshBatchWithASuccessAndAnOutage_KeepsTheDueLaneFromCharging()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var due = false;
        var dispatcher = Dispatcher(store, new DelegatePublisher(m => due ? OutboxPublishResult.Unavailable("down")
            : m.Content.Span[0] == 0 ? OutboxPublishResult.Published : OutboxPublishResult.Outage("closed")));
        var fresh = await dispatcher.DispatchAsync();
        Assert.True(fresh.PublisherUnavailable);
        Assert.Equal(1, fresh.Acknowledged);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() - interval '1 minute' WHERE processed_on_utc IS NULL");
        }

        due = true;
        var result = await dispatcher.DispatchAsync(OutboxReadLane.Due);

        Assert.True(result.PublisherUnavailable);
        Assert.Equal(0, result.Retried);
    }

    /// <summary>
    /// Fresh batch H starts and hangs (content 5). Due batch A starts after it: content 0 is published, content 1 waits. With
    /// <paramref name="newestFreshBatchMarksFirst"/>, fresh batch M starts after A and meets the outage (content 2). Then H ends
    /// as an outage, then A ends, or A ends before H with <paramref name="newerBatchEndsFirst"/>. Returns the dispatch of the
    /// due row on its last attempt (content 9) and the dead letters.
    /// </summary>
    private async Task<(OutboxDispatchResult Due, int DeadLetters)> HangingFreshBatchMarksWhileANewerDueBatchPublishesAsync(
        bool newestFreshBatchMarksFirst, bool newerBatchEndsFirst = false)
    {
        await SeedAsync(1, firstContent: 9);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() + interval '1 hour'");
        }
        await SeedAsync(2, truncate: false);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute' WHERE next_retry_at IS NULL");
        }
        await SeedAsync(1, truncate: false, firstContent: 5);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new WaitingSecondPublisher();
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions
        {
            BatchSize = 10, PublishParallelism = 2, PublishBatchTimeout = TimeSpan.FromSeconds(5),
            RetryIntervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)],
        }), NullLogger<OutboxDispatcher>.Instance, new ManualClock());

        var hanging = dispatcher.DispatchAsync().AsTask();
        Task<OutboxDispatchResult>? newer = null;
        try
        {
            await publisher.FreshWaiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            newer = dispatcher.DispatchAsync(OutboxReadLane.Due).AsTask();
            await publisher.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (newestFreshBatchMarksFirst)
            {
                await SeedAsync(1, truncate: false, firstContent: 2);
                Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
            }
            if (newerBatchEndsFirst)
            {
                publisher.Release.TrySetResult();
                await newer.WaitAsync(TimeSpan.FromSeconds(10));
            }
            publisher.FreshRelease.TrySetResult();
            Assert.True((await hanging.WaitAsync(TimeSpan.FromSeconds(10))).PublisherUnavailable);
        }
        finally
        {
            publisher.FreshRelease.TrySetResult();
            publisher.Release.TrySetResult();
        }
        Assert.NotNull(newer);
        Assert.Equal(1, (await newer.WaitAsync(TimeSpan.FromSeconds(10))).Acknowledged);

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute' WHERE next_retry_at > now() + interval '30 minutes'");
        }
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);
        return (due, (await store.GetDeadLettersAsync(10)).Count);
    }

    /// <summary>
    /// Publishes content 0, holds content 1 until <see cref="Release"/> and content 5 until <see cref="FreshRelease"/> and then
    /// reports them Unavailable, and finds everything else unavailable.
    /// </summary>
    private sealed class WaitingSecondPublisher : IOutboxPublisher
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FreshWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FreshRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            switch (message.Content.Span[0])
            {
                case 0: return OutboxPublishResult.Published;
                case 1:
                    Waiting.TrySetResult();
                    await Release.Task.WaitAsync(ct);
                    return OutboxPublishResult.Unavailable("broker down");
                case 5:
                    FreshWaiting.TrySetResult();
                    await FreshRelease.Task.WaitAsync(ct);
                    return OutboxPublishResult.Unavailable("broker down");
                default: return OutboxPublishResult.Unavailable("broker down");
            }
        }
    }

    [Fact]
    public async Task Rejected_DeadLettersAtOnce_WhateverAttemptsRemain()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var result = await Dispatcher(store, new DelegatePublisher(static m => m.Content.Span[0] == 0
            ? OutboxPublishResult.Published : OutboxPublishResult.Rejected("schema mismatch"))).DispatchAsync();
        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        var dead = Assert.Single(await store.GetDeadLettersAsync(10));
        Assert.Equal(1, dead.RetryCount);
        Assert.Equal("schema mismatch", dead.Error);
    }

    [Fact]
    public async Task FailedWithRetryAfter_WaitsTheHint_ButAddsNoAttempt()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var dispatcher = Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.Failed("throttled", TimeSpan.FromHours(3))));
        await dispatcher.DispatchAsync();
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            var wait = await db.Database.SqlQueryRaw<double>(
                $"SELECT extract(epoch FROM next_retry_at - now())::float8 AS \"Value\" FROM {Tables.State}").SingleAsync();
            Assert.InRange(wait, TimeSpan.FromHours(3).TotalSeconds - 30, TimeSpan.FromHours(3).TotalSeconds + 30);
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 second'");
        }
        // Two intervals allow two attempts: the hint does not extend that.
        await dispatcher.DispatchAsync(OutboxReadLane.Due);
        Assert.Single(await store.GetDeadLettersAsync(10));
    }

    [Fact]
    public async Task RepeatedOutageCycles_NeverDeadLetter()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var dispatcher = Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.Unavailable("broker down")));
        for (var i = 0; i < 10; i++)
            Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        Assert.Empty(await store.GetDeadLettersAsync(10));
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Equal(0, m.RetryCount));
    }

    [Fact]
    public async Task ChargeUnavailableAfter_EndsAFreshOutageOfHangingMessages_AndAnOutageRestartsItsClock()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var clock = new ManualClock();
        var outcome = OutboxPublishResult.Unavailable("hangs");
        var dispatcher = new OutboxDispatcher(store, new DelegatePublisher(_ => outcome), Options.Create(new OutboxOptions
        {
            BatchSize = 10, PublishParallelism = 2, PublishBatchTimeout = TimeSpan.FromSeconds(5),
            RetryIntervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)], ChargeUnavailableAfter = TimeSpan.FromMinutes(1),
        }), NullLogger<OutboxDispatcher>.Instance, clock);

        // The first batch starts the clock; until the limit the batches stay outages.
        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);

        // A publisher's outage is broker-wide evidence: never charged, and the clock starts again after it.
        outcome = OutboxPublishResult.Outage("connection closed");
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        outcome = OutboxPublishResult.Unavailable("hangs");
        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        await using (var db = TestDbContextFactory.CreateDbContext())
            Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Equal(0, m.RetryCount));

        clock.Advance(TimeSpan.FromMinutes(1));
        var charged = await dispatcher.DispatchAsync();
        Assert.False(charged.PublisherUnavailable);
        Assert.Equal(2, charged.Retried);

        // The broker has not recovered, so the clock stays expired: every later batch is charged at once, without another
        // free window.
        for (var batch = 0; batch < 3; batch++)
        {
            await SeedAsync(2, truncate: false);
            var next = await dispatcher.DispatchAsync();
            Assert.False(next.PublisherUnavailable);
            Assert.Equal(2, next.Retried);
        }

        // A publish ends the outage: the next hanging batch starts a new clock and is not charged.
        outcome = OutboxPublishResult.Published;
        await SeedAsync(1, truncate: false);
        Assert.Equal(1, (await dispatcher.DispatchAsync()).Acknowledged);
        outcome = OutboxPublishResult.Unavailable("hangs");
        await SeedAsync(2, truncate: false);
        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
    }

    private sealed class ManualClock(long start = 1) : TimeProvider
    {
        private long _ticks = start;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [Fact]
    public async Task InterruptedMessages_AreRepublishedAloneAndOnlyTheOneThatFailsAloneSpendsARetry()
    {
        await SeedAsync(4);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new SharedChannelFaultPublisher(poison: 1);
        var result = await Dispatcher(store, publisher, parallelism: 4).DispatchAsync();
        Assert.Equal(3, result.Acknowledged);
        Assert.Equal(1, result.Retried);
        Assert.False(result.PublisherUnavailable);
        Assert.Equal(1, publisher.MaxInFlightDuringSerialPass);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        Assert.Equal([0, 1, 0, 0], rows.Select(m => m.RetryCount));
        Assert.Equal([true, false, true, true], rows.Select(m => m.ProcessedOnUtc is not null));
    }

    [Fact]
    public async Task RepeatedInterruptions_DeadLetterOnlyThePoisonRow()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var dispatcher = new OutboxDispatcher(store, new SharedChannelFaultPublisher(poison: 1), Options.Create(new OutboxOptions
        {
            BatchSize = 10, PublishParallelism = 3, RetryIntervals = [TimeSpan.Zero, TimeSpan.Zero]
        }), NullLogger<OutboxDispatcher>.Instance);
        // Released rows stay fresh; the poison row's zero-delay retries move it to the due lane.
        for (var i = 0; i < 5; i++)
        {
            await dispatcher.DispatchAsync();
            await dispatcher.DispatchAsync(OutboxReadLane.Due);
        }
        var dead = Assert.Single(await store.GetDeadLettersAsync(10));
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(rows[1].Id, dead.Id);
        Assert.Equal([true, false, true], rows.Select(m => m.ProcessedOnUtc is not null));
        Assert.Equal(0, rows[0].RetryCount);
        Assert.Equal(0, rows[2].RetryCount);
    }

    [Fact]
    public async Task OutageDuringSerialPass_ReleasesRemainingRowsWithoutSpendingRetries()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var calls = 0;
        var publisher = new DelegatePublisher(_ => Interlocked.Increment(ref calls) <= 3
            ? OutboxPublishResult.Interrupted("channel closed")
            : OutboxPublishResult.Unavailable("broker down"));
        var result = await Dispatcher(store, publisher, parallelism: 3).DispatchAsync();
        Assert.Equal(4, calls);
        Assert.Equal(0, result.Retried);
        Assert.Equal(3, result.Released);
        Assert.True(result.PublisherUnavailable);
    }

    [Fact]
    public void DefaultOptions_PublishSixteenPerBatch_AsMeasuredInE3()
        => Assert.Equal(16, new OutboxOptions().PublishParallelism);

    [Fact]
    public async Task SixtyFourAtOnce_PublishOnASingleConnection()
    {
        var options = new OutboxOptions { PublishParallelism = 64 };
        await SeedAsync(100);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Timeout=5");
        using var store = PooledStore(source);
        var publisher = new GatheringPublisher(64);
        var dispatch = new OutboxDispatcher(store, publisher, Options.Create(options), NullLogger<OutboxDispatcher>.Instance).DispatchAsync().AsTask();
        try
        {
            await publisher.Gathered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            // Publishes beyond the limit would need a moment to arrive.
            await Task.Delay(200);
            Assert.Equal(64, publisher.InFlight);
        }
        finally { publisher.Release.TrySetResult(); }
        var result = await dispatch.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(100, result.Acknowledged);
    }

    private sealed class GatheringPublisher(int target) : IOutboxPublisher
    {
        private int _inFlight;
        internal int InFlight => Volatile.Read(ref _inFlight);
        internal TaskCompletionSource Gathered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _inFlight) >= target) Gathered.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            finally { Interlocked.Decrement(ref _inFlight); }
            return OutboxPublishResult.Published;
        }
    }

    /// <summary>Behaves like a shared channel: every first attempt is interrupted, and alone only the poison row fails.</summary>
    private sealed class SharedChannelFaultPublisher(byte poison) : IOutboxPublisher
    {
        private readonly ConcurrentDictionary<Guid, int> _attempts = new();
        private int _inFlight;
        public int MaxInFlightDuringSerialPass;
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var inFlight = Interlocked.Increment(ref _inFlight);
            try
            {
                var alone = _attempts.AddOrUpdate(message.Id, 1, static (_, attempts) => attempts + 1) % 2 == 0;
                await Task.Yield();
                if (alone) MaxInFlightDuringSerialPass = Math.Max(MaxInFlightDuringSerialPass, inFlight);
                return !alone || message.Content.Span[0] == poison ? OutboxPublishResult.Interrupted("channel closed") : OutboxPublishResult.Published;
            }
            finally { Interlocked.Decrement(ref _inFlight); }
        }
    }

    [Fact]
    public async Task HostCancellation_DoesNotSpendTheMessageRetryBudget()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new BlockingPublisher();
        using var cancellation = new CancellationTokenSource();
        var dispatch = Dispatcher(store, publisher).DispatchAsync(cancellation.Token).AsTask();
        await publisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, (await db.OutboxMessages.SingleAsync()).RetryCount);
    }

    // A per-message publisher whose send the stop cut short reports Unavailable. With a published sibling, or on the due
    // lane, Unavailable is normally charged; during a stop it must not be.
    [Fact]
    public async Task HostCancellation_UnavailableBesideAPublishedSibling_SpendsNoRetry()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new UnavailableOnStopPublisher(firstPublishes: true);
        using var cancellation = new CancellationTokenSource();
        var dispatch = Dispatcher(store, publisher).DispatchAsync(cancellation.Token).AsTask();
        await publisher.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        Assert.NotNull(rows[0].ProcessedOnUtc);
        Assert.Null(rows[1].ProcessedOnUtc);
        Assert.Equal(0, rows[1].RetryCount);
        Assert.Null(rows[1].NextRetryAt);
    }

    [Fact]
    public async Task HostCancellation_UnavailableOnTheDueLane_SpendsNoRetry()
    {
        await SeedAsync(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                $"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() - interval '1 minute'");
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new UnavailableOnStopPublisher(firstPublishes: false);
        using var cancellation = new CancellationTokenSource();
        var dispatch = Dispatcher(store, publisher).DispatchAsync(OutboxReadLane.Due, cancellation.Token).AsTask();
        await publisher.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        // One retry was left: charging the stop would have dead-lettered the row.
        Assert.Empty(await store.GetDeadLettersAsync(10));
        await using var verification = TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, (await verification.OutboxMessages.SingleAsync()).RetryCount);
    }

    [Fact]
    public async Task PublishDeadline_DoesNotSpendRetryBudgetOfMessagesNeverAttempted()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var result = await Dispatcher(store, new BlockingPublisher(), timeout: TimeSpan.FromMilliseconds(100), parallelism: 1).DispatchAsync();
        Assert.Equal(0, result.Retried);
        Assert.Equal(3, result.Released);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        Assert.All(rows, m =>
        {
            Assert.Equal(0, m.RetryCount);
            Assert.Null(m.NextRetryAt);
        });
    }

    [Fact]
    public async Task HostCancellation_AcknowledgesPublishedWorkAndReleasesTheRest()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var publisher = new BlockingAfterFirstPublisher();
        using var cancellation = new CancellationTokenSource();
        var dispatch = Dispatcher(store, publisher, parallelism: 1).DispatchAsync(cancellation.Token).AsTask();
        await publisher.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        Assert.NotNull(rows[0].ProcessedOnUtc);
        Assert.All(rows.Skip(1), m =>
        {
            Assert.Null(m.ProcessedOnUtc);
            Assert.Equal(0, m.RetryCount);
        });
    }

    [Fact]
    public async Task BlockedRead_ThrowsTimeoutAfterBatchReadTimeout_AndGivesTheConnectionBack()
    {
        await SeedAsync(1);
        // One connection: the read after the timeout succeeds only if the timed-out read gave it back.
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Timeout=5");
        using var store = PooledStore(source);
        var dispatcher = new OutboxDispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.Published), Options.Create(new OutboxOptions
        {
            BatchSize = 10, BatchReadTimeout = TimeSpan.FromSeconds(1)
        }), NullLogger<OutboxDispatcher>.Instance);
        await using (var locker = TestDbContextFactory.CreateDbContext())
        {
            await using var transaction = await locker.Database.BeginTransactionAsync();
            await locker.Database.ExecuteSqlRawAsync($"LOCK TABLE {Tables.State} IN ACCESS EXCLUSIVE MODE");
            await Assert.ThrowsAsync<TimeoutException>(async () => await dispatcher.DispatchAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(1, (await dispatcher.DispatchAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Acknowledged);
    }

    private sealed class DelegatePublisher(Func<OutboxStoredMessage, OutboxPublishResult> outcome) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(outcome(message));
    }

    /// <summary>Blocks until the stop, then reports the cut-short send as Unavailable instead of throwing.</summary>
    private sealed class UnavailableOnStopPublisher(bool firstPublishes) : IOutboxPublisher
    {
        private int _calls;
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (firstPublishes && Interlocked.Increment(ref _calls) == 1) return OutboxPublishResult.Published;
            Blocked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return OutboxPublishResult.Unavailable("stopping");
        }
    }

    private sealed class BlockingAfterFirstPublisher : IOutboxPublisher
    {
        private int _calls;
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 1) return OutboxPublishResult.Published;
            Blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return OutboxPublishResult.Published;
        }
    }

    private sealed class SelectivelyFailingPublisher : IOutboxPublisher
    {
        // Throws: an exception a publisher could not classify is charged as a failure.
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            message.Content.Span[0] == 1 ? ValueTask.FromException<OutboxPublishResult>(new InvalidOperationException("poison")) : new(OutboxPublishResult.Published);
    }

    private sealed class BlockingPublisher : IOutboxPublisher
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return OutboxPublishResult.Published;
        }
    }
}

[Collection(Name)]
public sealed class SingleTableOutboxDispatcherContractTests(LayoutDatabases databases) : OutboxDispatcherContractTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxDispatcherContractTests";
}

[Collection(SingleTableOutboxDispatcherContractTests.Name)]
public sealed class SplitOutboxDispatcherContractTests(LayoutDatabases databases) : OutboxDispatcherContractTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableOutboxDispatcherContractTests.Name)]
public sealed class OutboxDispatcherContractTestsCollection : ICollectionFixture<LayoutDatabases>;
