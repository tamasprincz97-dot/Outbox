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
    private async Task SeedAsync(int count, bool truncate = true, int fromSecond = 0)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        if (truncate) await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        for (var i = 0; i < count; i++)
        {
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(fromSecond + i)), TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [(byte)i]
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

    public const string UnknownTypeKind = "unknown type", MissingDestinationKind = "missing destination";
    private const string MissingDestinationText = "No queue is bound for the message.";

    private static OutboxPublishResult Unsendable(string kind) =>
        kind == UnknownTypeKind ? OutboxPublishResult.UnknownType : OutboxPublishResult.MissingDestination(MissingDestinationText);

    // The seeded rows have type id 1.
    private static string StoredError(string kind) => kind == UnknownTypeKind ? "Type id 1 has no registered type or route in this process." : MissingDestinationText;

    /// <summary>Every unfinished row whose content byte is below <paramref name="below"/>: deferred with no retry spent.</summary>
    private async Task AssertDeferredAsync(int below, string error)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        var rows = (await db.OutboxMessages.ToListAsync()).Where(m => m.Content[0] < below).ToList();
        Assert.NotEmpty(rows);
        var now = DateTime.UtcNow;
        Assert.All(rows, m =>
        {
            Assert.Null(m.ProcessedOnUtc);
            Assert.Null(m.FailedPermanentlyOnUtc);
            Assert.Equal(0, m.RetryCount);
            Assert.Equal(error, m.Error);
            // ! A deferred row always has its time.
            Assert.InRange(m.NextRetryAt!.Value - now, TimeSpan.FromSeconds(50), TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(10));
        });
    }

    private async Task MakeDueAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 second' WHERE next_retry_at IS NOT NULL");
    }

    /// <summary>
    /// A full batch of rows this process cannot send is put off without spending a retry, so it does not stay first in the
    /// fresh lane: the rows behind it are published by a later read. A missing destination is deferred at the first read and
    /// still counts as an outage there; rows of an unknown type are released at the first read, so that another version can
    /// take them, and deferred when this process reads them again.
    /// </summary>
    [Theory]
    [InlineData(UnknownTypeKind)]
    [InlineData(MissingDestinationKind)]
    public async Task FullBatchOfUnsendableRows_IsDeferred_AndTheRowsBehindItArePublished(string kind)
    {
        await SeedAsync(15);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var published = 0;
        var dispatcher = Dispatcher(store, new DelegatePublisher(m =>
        {
            if (m.Content.Span[0] < 10) return Unsendable(kind);
            Interlocked.Increment(ref published);
            return OutboxPublishResult.Published;
        }));

        var first = await dispatcher.DispatchAsync();
        Assert.Equal(kind == MissingDestinationKind ? 10 : 0, first.Retried);
        Assert.Equal(kind == MissingDestinationKind, first.PublisherUnavailable);
        for (var i = 0; i < 2 && Volatile.Read(ref published) < 5; i++) await dispatcher.DispatchAsync();

        Assert.Equal(5, published);
        await AssertDeferredAsync(10, StoredError(kind));
        Assert.Empty(await store.GetDeadLettersAsync(10));
    }

    /// <summary>Deferred rows come back through the due lane, are put off again while the cause lasts, and are sent once it is gone.</summary>
    [Theory]
    [InlineData(UnknownTypeKind)]
    [InlineData(MissingDestinationKind)]
    public async Task DeferredRows_WhenDue_AreDeferredAgainWithoutACharge_AndPublishedOnceTheyCanBe(string kind)
    {
        await SeedAsync(10);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var sendable = false;
        var dispatcher = Dispatcher(store, new DelegatePublisher(_ => Volatile.Read(ref sendable) ? OutboxPublishResult.Published : Unsendable(kind)));
        if (kind == UnknownTypeKind) Assert.Equal(0, (await dispatcher.DispatchAsync()).Retried);
        Assert.Equal(10, (await dispatcher.DispatchAsync()).Retried);

        await MakeDueAsync();
        var again = await dispatcher.DispatchAsync(OutboxReadLane.Due);
        Assert.Equal(10, again.Retried);
        Assert.False(again.PublisherUnavailable);
        await AssertDeferredAsync(10, StoredError(kind));
        Assert.Empty(await store.GetDeadLettersAsync(10));

        await MakeDueAsync();
        Volatile.Write(ref sendable, true);
        Assert.Equal(10, (await dispatcher.DispatchAsync(OutboxReadLane.Due)).Acknowledged);
    }

    /// <summary>A due row that was only ever deferred is deferred again, whatever its batch published; a row that failed before is charged.</summary>
    [Theory]
    [InlineData(UnknownTypeKind)]
    [InlineData(MissingDestinationKind)]
    public async Task DueLane_DefersARowNeverCharged_EvenBesideAPublishedMessage(string kind)
    {
        await SeedAsync(3);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute'");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);

        var result = await Dispatcher(store, new DelegatePublisher(m => m.Content.Span[0] < 2 ? Unsendable(kind) : OutboxPublishResult.Published))
            .DispatchAsync(OutboxReadLane.Due);

        Assert.Equal(1, result.Acknowledged);
        Assert.Equal(2, result.Retried);
        Assert.False(result.PublisherUnavailable);
        await AssertDeferredAsync(2, StoredError(kind));
    }

    /// <summary>
    /// Unknown types are deferred only when they fill at least half of a full read that brings back a row this process
    /// released before: below half the others still get most of each batch, in a partial read nothing waits behind them, and
    /// at the first read another version may take them.
    /// </summary>
    [Theory]
    [InlineData(15, 5, true)]
    [InlineData(16, 4, false)]
    [InlineData(9, 9, false)]
    public async Task UnknownTypes_AreDeferredWhenTheyFillHalfOfAFullReadAgain(int rows, int unknown, bool deferred)
    {
        await SeedAsync(rows);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var dispatcher = Dispatcher(store, new DelegatePublisher(m =>
            m.Content.Span[0] < unknown ? OutboxPublishResult.UnknownType : OutboxPublishResult.Published));

        var first = await dispatcher.DispatchAsync();
        var second = await dispatcher.DispatchAsync();

        Assert.Equal(0, first.Retried);
        Assert.Equal(rows - unknown, first.Acknowledged + second.Acknowledged);
        Assert.Equal(deferred ? unknown : 0, second.Retried);
        Assert.Equal(0, first.Released + second.Released);
        Assert.False(first.PublisherUnavailable || second.PublisherUnavailable);
        await using var db = TestDbContextFactory.CreateDbContext();
        var waiting = await db.OutboxMessages.Where(m => m.ProcessedOnUtc == null).ToListAsync();
        Assert.Equal(unknown, waiting.Count);
        Assert.All(waiting, m =>
        {
            Assert.Equal(0, m.RetryCount);
            Assert.Equal(deferred, m.NextRetryAt is not null);
        });
    }

    /// <summary>
    /// A rolling deploy: an old process reads a full batch of a type only the new version knows first. It releases the rows,
    /// the new version publishes them at once, and the old process defers none of them.
    /// </summary>
    [Fact]
    public async Task FullReadOfUnknownTypes_IsReleasedAtFirst_SoAnotherVersionPublishesThemAtOnce()
    {
        await SeedAsync(10);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var old = Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.UnknownType));
        var current = Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.Published));

        Assert.Equal(0, (await old.DispatchAsync()).Retried);
        Assert.Equal(10, (await current.DispatchAsync()).Acknowledged);
        // Rows the old process has not read before are released again.
        await SeedAsync(10, truncate: false, fromSecond: 10);
        Assert.Equal(0, (await old.DispatchAsync()).Retried);

        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.All(await db.OutboxMessages.ToListAsync(), m => Assert.Null(m.NextRetryAt));
    }

    /// <summary>
    /// A full read that brings back one row of an unknown type this process released before defers all its rows of unknown
    /// types, also those it reads for the first time.
    /// </summary>
    [Fact]
    public async Task FullReadWithOneReleasedUnknownType_DefersEveryUnknownTypeInIt()
    {
        await SeedAsync(10);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var old = Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.UnknownType));
        var current = Dispatcher(store, new DelegatePublisher(static m =>
            m.Content.Span[0] < 9 ? OutboxPublishResult.Published : OutboxPublishResult.UnknownType));

        Assert.Equal(0, (await old.DispatchAsync()).Retried);
        Assert.Equal(9, (await current.DispatchAsync()).Acknowledged);
        await SeedAsync(9, truncate: false, fromSecond: 10);
        Assert.Equal(10, (await old.DispatchAsync()).Retried);

        await using var db = TestDbContextFactory.CreateDbContext();
        var waiting = await db.OutboxMessages.Where(m => m.ProcessedOnUtc == null).ToListAsync();
        Assert.Equal(10, waiting.Count);
        Assert.All(waiting, m =>
        {
            Assert.Equal(0, m.RetryCount);
            Assert.Equal(StoredError(UnknownTypeKind), m.Error);
            Assert.NotNull(m.NextRetryAt);
        });
    }

    /// <summary>
    /// Rows are compared with the newest one this process released by id, so a row committed late with a lower id counts as
    /// read before, although this process never saw it, and its full read is deferred.
    /// </summary>
    [Fact]
    public async Task FullReadWithALateRowBelowTheNewestReleased_IsDeferred()
    {
        await SeedAsync(10, fromSecond: 10);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var old = Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.UnknownType));
        var current = Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.Published));

        Assert.Equal(0, (await old.DispatchAsync()).Retried);
        Assert.Equal(10, (await current.DispatchAsync()).Acknowledged);
        await SeedAsync(1, truncate: false, fromSecond: 5);
        await SeedAsync(9, truncate: false, fromSecond: 20);
        Assert.Equal(10, (await old.DispatchAsync()).Retried);

        await using var db = TestDbContextFactory.CreateDbContext();
        var waiting = await db.OutboxMessages.Where(m => m.ProcessedOnUtc == null).ToListAsync();
        Assert.Equal(10, waiting.Count);
        Assert.All(waiting, m =>
        {
            Assert.Equal(0, m.RetryCount);
            Assert.NotNull(m.NextRetryAt);
        });
    }

    /// <summary>A due row of an unknown type that was charged before is deferred, not charged again, and keeps its count.</summary>
    [Fact]
    public async Task DueLane_UnknownTypeOfARowThatFailedBefore_IsDeferredAndKeepsItsCount()
    {
        await SeedAsync(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET retry_count = 2, next_retry_at = now() - interval '1 minute'");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);

        var result = await Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.UnknownType))
            .DispatchAsync(OutboxReadLane.Due);

        Assert.Equal(1, result.Retried);
        Assert.Empty(await store.GetDeadLettersAsync(10));
        await using var verify = TestDbContextFactory.CreateDbContext();
        var row = await verify.OutboxMessages.SingleAsync();
        Assert.Equal(2, row.RetryCount);
        Assert.Null(row.FailedPermanentlyOnUtc);
        Assert.Equal(StoredError(UnknownTypeKind), row.Error);
        Assert.True(row.NextRetryAt > DateTime.UtcNow);
    }

    /// <summary>
    /// A row that was only ever deferred and then meets a plain Unavailable in the due lane, such as a publish timeout, is
    /// deferred again. Otherwise it would count as a row that failed, and every later missing destination would be charged
    /// until it is dead-lettered while the destination is still missing.
    /// </summary>
    [Fact]
    public async Task DueLane_DeferredRowMeetingAPlainUnavailable_IsDeferredAgain_AndNeverCharged()
    {
        await SeedAsync(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute'");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);

        var timedOut = await Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.Unavailable("publish timed out")))
            .DispatchAsync(OutboxReadLane.Due);
        Assert.Equal(1, timedOut.Retried);
        await AssertDeferredAsync(1, "publish timed out");

        var missing = Dispatcher(store, new DelegatePublisher(static _ => OutboxPublishResult.MissingDestination(MissingDestinationText)));
        for (var i = 0; i < 4; i++)
        {
            await MakeDueAsync();
            Assert.Equal(1, (await missing.DispatchAsync(OutboxReadLane.Due)).Retried);
        }
        await AssertDeferredAsync(1, MissingDestinationText);
        Assert.Empty(await store.GetDeadLettersAsync(10));
    }

    [Fact]
    public async Task DueLane_MissingDestinationOfARowThatFailedBefore_IsCharged()
    {
        await SeedAsync(1);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET retry_count = 1, next_retry_at = now() - interval '1 minute'");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);

        var result = await Dispatcher(store, new DelegatePublisher(_ => OutboxPublishResult.MissingDestination(MissingDestinationText)))
            .DispatchAsync(OutboxReadLane.Due);

        Assert.False(result.PublisherUnavailable);
        var dead = Assert.Single(await store.GetDeadLettersAsync(10));
        Assert.Equal(2, dead.RetryCount);
    }

    /// <summary>Once the broker is shown reachable, by a published message or by an expired ChargeUnavailableAfter, a missing destination is charged.</summary>
    [Fact]
    public async Task FreshMissingDestination_IsCharged_BesideAPublishedMessage_OrAfterChargeUnavailableAfter()
    {
        await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var beside = await Dispatcher(store, new DelegatePublisher(m => m.Content.Span[0] == 0
            ? OutboxPublishResult.Published : OutboxPublishResult.MissingDestination(MissingDestinationText))).DispatchAsync();
        Assert.Equal(1, beside.Acknowledged);
        Assert.Equal(1, beside.Retried);
        Assert.False(beside.PublisherUnavailable);

        await SeedAsync(10);
        var clock = new ManualClock();
        var dispatcher = new OutboxDispatcher(store, new DelegatePublisher(_ => OutboxPublishResult.MissingDestination(MissingDestinationText)),
            Options.Create(new OutboxOptions
            {
                BatchSize = 10, PublishParallelism = 2, PublishBatchTimeout = TimeSpan.FromSeconds(5),
                RetryIntervals = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)], ChargeUnavailableAfter = TimeSpan.FromMinutes(1),
            }), NullLogger<OutboxDispatcher>.Instance, clock);
        // The first batch starts the outage clock and is not charged; its rows go back to the fresh lane for the next one.
        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"UPDATE {Tables.State} SET next_retry_at = NULL");
        clock.Advance(TimeSpan.FromMinutes(1));
        var charged = await dispatcher.DispatchAsync();
        Assert.False(charged.PublisherUnavailable);
        Assert.Equal(10, charged.Retried);
        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.All(await verify.OutboxMessages.ToListAsync(), m => Assert.Equal(1, m.RetryCount));
    }

    /// <summary>
    /// The hosted worker with default options: rows that cannot be sent at the head of the fresh lane do not stop the
    /// rows behind them. The test ends as soon as every healthy row is published.
    /// </summary>
    [Theory]
    [InlineData(UnknownTypeKind, 1, false)]
    [InlineData(UnknownTypeKind, 4, false)]
    [InlineData(UnknownTypeKind, 1, true)]
    [InlineData(UnknownTypeKind, 4, true)]
    [InlineData(MissingDestinationKind, 1, false)]
    [InlineData(MissingDestinationKind, 4, false)]
    [InlineData(MissingDestinationKind, 1, true)]
    [InlineData(MissingDestinationKind, 4, true)]
    // A thousand take ten deferred batches, each followed by a pause that must not grow.
    [InlineData(MissingDestinationKind, 1, false, 1000)]
    public async Task Worker_PublishesTheRowsBehindUnsendableOnes(string kind, int concurrentBatches, bool claimWithSave, int bad = 100)
    {
        const int Good = 300;
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
            var start = DateTimeOffset.UtcNow.AddMinutes(-10);
            for (var i = 0; i < bad + Good; i++)
            {
                db.OutboxMessages.Add(new OutboxMessageEntity
                {
                    Id = OutboxMessageIds.New(start.AddMilliseconds(i)), TypeId = 1, ContentFormat = OutboxContentFormat.Raw,
                    ContentEncoding = OutboxContentEncoding.None, Content = [i < bad ? (byte)0 : (byte)1]
                });
            }
            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var good = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxPublisher>(new DelegatePublisher(m =>
        {
            if (m.Content.Span[0] == 0) return Unsendable(kind);
            Interlocked.Increment(ref good);
            return OutboxPublishResult.Published;
        }));
        services.AddOutboxStorageLayout(Layout);
        services.AddNpgsqlOutboxServices(source);
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.ConcurrentBatches = concurrentBatches;
            o.ClaimWithSave = claimWithSave;
        });
        await using var provider = services.BuildServiceProvider();
        var workers = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToArray();
        foreach (var worker in workers) await worker.StartAsync(default);
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (Volatile.Read(ref good) < Good) await Task.Delay(20, patience.Token);
        }
        finally
        {
            foreach (var worker in workers) await worker.StopAsync(default);
        }
        Assert.Equal(Good, Volatile.Read(ref good));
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

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 1;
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
