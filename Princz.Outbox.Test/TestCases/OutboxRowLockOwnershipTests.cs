using Princz.Outbox.Test.TestUtils;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>Ownership is a transaction's row locks: nothing about a batch is written until its outcomes commit.</summary>
public abstract class OutboxRowLockOwnershipTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    private static readonly TimeSpan[] OneRetry = [TimeSpan.FromMinutes(1)];

    private async Task<Guid[]> SeedAsync(int count)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        var ids = new Guid[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i - count));
            db.OutboxMessages.Add(new OutboxMessageEntity { Id = ids[i], TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [(byte)(i + 1)] });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    private async Task<long> CountAsync(string predicate)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {Tables.State} WHERE " + predicate, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private NpgsqlDataSource Source(int maxPool = 10, string name = "row-lock-tests") =>
        NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + $";Maximum Pool Size={maxPool};Application Name={name}");

    private static Guid[] Ids(IOutboxReadBatch batch) => batch.Messages.Select(m => m.Id).ToArray();

    [Fact]
    public async Task ConcurrentReads_OwnDisjointEligibleRows_WithoutWaiting()
    {
        await SeedAsync(6);
        await SqlAsync($"""
            WITH rows AS (SELECT id, row_number() OVER (ORDER BY id) n FROM {Tables.State})
            UPDATE {Tables.State} m SET
              next_retry_at = CASE WHEN r.n = 5 THEN clock_timestamp() + interval '5 minutes' END,
              failed_permanently_on_utc = CASE WHEN r.n = 6 THEN clock_timestamp() END
            FROM rows r WHERE m.id = r.id
            """);
        await using var source = Source();
        using var store = PooledStore(source);
        await using var first = await store.ReadBatchAsync(2);
        var started = Stopwatch.GetTimestamp();
        await using var second = await store.ReadBatchAsync(10).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5), "SKIP LOCKED must not wait for the first batch");
        Assert.Equal(2, first.Messages.Count);
        Assert.Equal(2, second.Messages.Count);
        Assert.Empty(Ids(first).Intersect(Ids(second)));

        await first.SaveAsync(Ids(first), default);
        await second.SaveAsync(Ids(second), default);
        Assert.Equal(4, await CountAsync("processed_on_utc IS NOT NULL"));
        Assert.Equal(2, await CountAsync("processed_on_utc IS NULL"));
    }

    [Fact]
    public async Task HeldBatch_WritesNoClaim_AndItsRowsReturnAtOnceWhenDisposed()
    {
        await SeedAsync(2);
        await using var source = Source();
        using var store = PooledStore(source);
        var held = await store.ReadBatchAsync(10);
        Assert.Equal(2, held.Messages.Count);
        Assert.Equal(0, await CountAsync("processed_on_utc IS NOT NULL"));
        await using (var other = await store.ReadBatchAsync(10)) Assert.Empty(other.Messages);

        await held.DisposeAsync();
        await using var after = await store.ReadBatchAsync(10);
        Assert.Equal(2, after.Messages.Count);
    }

    [Fact]
    public async Task Save_CommitsSuccessesAndRetriesTogether_AndLeavesUnfinishedReadable()
    {
        var ids = await SeedAsync(3);
        await using var source = Source();
        using var store = PooledStore(source);
        await using (var batch = await store.ReadBatchAsync(10))
        {
            var saved = await batch.SaveAsync(new[] { ids[0] }, new[] { new OutboxRetry(ids[1], 0, "boom", null) });
            Assert.Equal(new OutboxSavedOutcomes(1, 1, 1), saved);
        }
        Assert.Equal(1, await CountAsync($"id = '{ids[0]}' AND processed_on_utc IS NOT NULL"));
        Assert.Equal(1, await CountAsync($"id = '{ids[1]}' AND retry_count = 1 AND failed_permanently_on_utc IS NOT NULL AND error = 'boom'"));
        await using var again = await store.ReadBatchAsync(10);
        Assert.Equal(ids[2], Assert.Single(again.Messages).Id);
    }

    [Fact]
    public async Task Save_RejectsForeignAndDuplicateOutcomes_AndCannotBeRepeated()
    {
        var ids = await SeedAsync(1);
        await using var source = Source();
        using var store = PooledStore(source);
        await using (var batch = await store.ReadBatchAsync(10))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(new[] { Guid.NewGuid() }, default));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(ids, default));
        }
        await using (var batch = await store.ReadBatchAsync(10))
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(ids, new[] { new OutboxRetry(ids[0], 0, "x", null) }));
        Assert.Equal(0, await CountAsync("processed_on_utc IS NOT NULL OR retry_count > 0"));
        await using var after = await store.ReadBatchAsync(10);
        Assert.Single(after.Messages);
    }

    [Fact]
    public async Task SuppressedUpdate_FailsTheCountGuard_AndRollsBackBeforeCommit()
    {
        var ids = await SeedAsync(2);
        await SqlAsync(TestSchema.In("""
            CREATE FUNCTION outbox.test_skip_update() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END $$;
            """));
        try
        {
            await using var source = Source();
            using var store = PooledStore(source);
            await using (var batch = await store.ReadBatchAsync(10))
            {
                // Only the second row's update is suppressed, so the first one's would commit without the guard.
                await SqlAsync(TestSchema.In($"CREATE TRIGGER test_skip_update BEFORE UPDATE ON {Tables.State} FOR EACH ROW WHEN (OLD.id = '{ids[1]}') EXECUTE FUNCTION outbox.test_skip_update()"));
                var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await batch.SaveAsync(ids, default));
                Assert.Equal(PostgresErrorCodes.DivisionByZero, Assert.IsType<PostgresException>(error.InnerException).SqlState);
            }
            Assert.Equal(0, await CountAsync("processed_on_utc IS NOT NULL"));
        }
        finally { await SqlAsync(TestSchema.In($"DROP TRIGGER IF EXISTS test_skip_update ON {Tables.State}; DROP FUNCTION outbox.test_skip_update()")); }
    }

    [Fact]
    public async Task DeferredCommitFailure_ReturnsNoAcknowledgement_AndTheMessageIsSentAgain()
    {
        await SeedAsync(1);
        await SqlAsync(TestSchema.In($"""
            CREATE FUNCTION outbox.test_reject_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected deferred commit failure' USING ERRCODE = '23514'; END $$;
            CREATE CONSTRAINT TRIGGER test_reject_commit AFTER UPDATE ON {Tables.State}
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION outbox.test_reject_commit()
            """));
        var publisher = new CountingPublisher();
        await using var source = Source();
        using var store = PooledStore(source);
        try
        {
            var error = await Assert.ThrowsAsync<PostgresException>(async () => await Dispatcher(store, publisher).DispatchAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        }
        finally { await SqlAsync(TestSchema.In($"DROP TRIGGER test_reject_commit ON {Tables.State}; DROP FUNCTION outbox.test_reject_commit()")); }
        Assert.Equal(0, await CountAsync("processed_on_utc IS NOT NULL"));

        var redelivered = await Dispatcher(store, publisher).DispatchAsync();
        Assert.Equal(1, redelivered.Acknowledged);
        Assert.Equal(2, publisher.Published);
        Assert.Equal(0, (await Dispatcher(store, publisher).DispatchAsync()).Acquired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortedTransaction_CannotReportSaveAsCommitted(bool confirm)
    {
        await SeedAsync(1);
        await using var source = Source();
        using var store = PooledStore(source);
        await using var batch = await store.ReadBatchAsync(10);
        await using (var abort = new NpgsqlCommand("SELECT 1 / 0", ((NpgsqlOutboxReadBatch)batch).Connection))
            await Assert.ThrowsAsync<PostgresException>(() => abort.ExecuteNonQueryAsync());
        var confirmed = confirm ? Ids(batch) : [];
        var error = await Assert.ThrowsAsync<PostgresException>(async () => await batch.SaveAsync(confirmed, default));
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, error.SqlState);
    }

    [Fact]
    public async Task TerminatedSession_CannotSave_AndANewReadRecoversTheRow()
    {
        var ids = await SeedAsync(1);
        await using var source = Source();
        using var store = PooledStore(source);
        await using (var lost = await store.ReadBatchAsync(10))
        {
            await SqlAsync($"SELECT pg_terminate_backend({((NpgsqlOutboxReadBatch)lost).Connection.ProcessID}, 5000)");
            await Assert.ThrowsAnyAsync<Exception>(async () => await lost.SaveAsync(ids, default));
        }
        Assert.Equal(0, await CountAsync("processed_on_utc IS NOT NULL"));
        await using var replacement = await store.ReadBatchAsync(10);
        Assert.Equal(new OutboxSavedOutcomes(1, 0, 0), await replacement.SaveAsync(ids, default));
    }

    [Fact]
    public async Task EmptyAndCanceledReads_ReturnTheirConnection()
    {
        await SeedAsync(1);
        await using var source = Source(maxPool: 1);
        using var store = PooledStore(source);
        await using (var blocker = await source.OpenConnectionAsync())
        {
            // Holds the only connection, so a read waits in the pool until its token fires.
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.ReadBatchAsync(10, ct: deadline.Token));
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.ReadBatchAsync(10, ct: new CancellationToken(true)));

        await using (var tableLock = new NpgsqlConnection(TestDbContextFactory.ConnectionString))
        {
            await tableLock.OpenAsync();
            await using var transaction = await tableLock.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand($"LOCK TABLE {Tables.State} IN ACCESS EXCLUSIVE MODE", tableLock, transaction))
                await command.ExecuteNonQueryAsync();
            // SKIP LOCKED skips row locks, not a table lock, so only cancellation ends this wait.
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.ReadBatchAsync(10, ct: deadline.Token));
        }

        var held = await store.ReadBatchAsync(10);
        Assert.Single(held.Messages);
        await held.SaveAsync(Ids(held), default);
        await held.DisposeAsync();
        // An empty read gives its connection back before the caller disposes, so this second read can open the only one.
        var empty = await store.ReadBatchAsync(10);
        Assert.Empty(empty.Messages);
        await using (var next = await store.ReadBatchAsync(10)) Assert.Empty(next.Messages);
        await empty.DisposeAsync();
    }

    [Fact]
    public async Task OverlappingBatches_EachHoldTheirOwnTransaction_WithinTheirOwnPublishLimit()
    {
        await SeedAsync(12);
        const string name = "row-lock-overlap";
        await using var source = Source(maxPool: 4, name: name);
        var publisher = new GatedPublisher();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.AddOutboxStorageLayout(Layout);
        services.Configure<OutboxOptions>(o => { o.BatchSize = 3; o.ConcurrentBatches = 4; o.PublishParallelism = 2; });
        await using var provider = services.BuildServiceProvider();
        var dispatch = provider.GetRequiredService<OutboxPipeline>().DispatchAsync().AsTask();

        // Four batches of three, each limited to two publishes: 4 × 2 in flight, beyond any single batch's limit.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (publisher.InFlight < 8 || await CountSessionsAsync(name, "idle in transaction") < 4) await Task.Delay(20, deadline.Token);
        Assert.Equal(8, publisher.InFlight);
        publisher.Release();
        var result = await dispatch;

        Assert.Equal(12, result.Acknowledged);
        Assert.Equal(8, publisher.MaxInFlight);
        // The default completion marks every published row processed and keeps it.
        Assert.Equal(12, await CountAsync("processed_on_utc IS NOT NULL"));
        Assert.Equal(0, await CountAsync("processed_on_utc IS NULL"));
        Assert.Equal(0, await CountSessionsAsync(name, "idle in transaction"));
    }

    private async Task<long> CountSessionsAsync(string applicationName, string state)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name = $1 AND state = $2", connection);
        command.Parameters.AddWithValue(applicationName);
        command.Parameters.AddWithValue(state);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher) =>
        new(store, publisher, Options.Create(new OutboxOptions { RetryIntervals = OneRetry }), NullLogger<OutboxDispatcher>.Instance);

    private sealed class CountingPublisher : IOutboxPublisher
    {
        private int _published;
        internal int Published => _published;
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _published);
            return new(OutboxPublishResult.Published);
        }
    }

    private sealed class GatedPublisher : IOutboxPublisher
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;
        private int _max;
        internal int InFlight => Volatile.Read(ref _inFlight);
        internal int MaxInFlight => Volatile.Read(ref _max);
        internal void Release() => _release.TrySetResult();
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen) { }
            try { await _release.Task.WaitAsync(ct); }
            finally { Interlocked.Decrement(ref _inFlight); }
            return OutboxPublishResult.Published;
        }
    }
}

[Collection(Name)]
public sealed class SingleTableOutboxRowLockOwnershipTests(LayoutDatabases databases) : OutboxRowLockOwnershipTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxRowLockOwnershipTests";
}

[Collection(SingleTableOutboxRowLockOwnershipTests.Name)]
public sealed class SplitOutboxRowLockOwnershipTests(LayoutDatabases databases) : OutboxRowLockOwnershipTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableOutboxRowLockOwnershipTests.Name)]
public sealed class OutboxRowLockOwnershipTestsCollection : ICollectionFixture<LayoutDatabases>;
