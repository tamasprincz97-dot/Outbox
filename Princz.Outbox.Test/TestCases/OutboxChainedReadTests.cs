using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A save that also claims its lane's next batch (<see cref="IOutboxReadBatch.SaveAndReadNextAsync"/>), and the drain that uses it.</summary>
public abstract class OutboxChainedReadTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    private async Task SeedAsync(int count)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        for (var i = 0; i < count; i++)
        {
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i)), TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = [(byte)i]
            });
        }

        await db.SaveChangesAsync();
    }

    private async Task<int> ProcessedAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        return await db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null);
    }

    /// <summary>Every id in the order the fresh lane claims them.</summary>
    private async Task<Guid[]> IdsInClaimOrderAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        return await db.OutboxMessages.OrderBy(m => m.Id).Select(m => m.Id).ToArrayAsync();
    }

    private NpgsqlOutboxStore Store(NpgsqlDataSource source, bool lanes) =>
        lanes ? new NpgsqlLaneOutboxStore(source, lanes: 2) { Schema = TestSchema.Current, Layout = Layout, Completion = OutboxCompletion.MarkProcessed } : PooledStore(source);

    private static Guid[] IdsOf(IOutboxReadBatch batch) => batch.Messages.Select(m => m.Id).ToArray();

    /// <summary>A data source whose sessions <see cref="BusyAsync"/> can count.</summary>
    private NpgsqlDataSource Source(out string pool) => NpgsqlDataSource.Create(PoolSessions.Named(TestDbContextFactory.ConnectionString, out pool));

    /// <summary>How many of the pool's connections are still inside a transaction.</summary>
    private async Task<int> BusyAsync(string pool) => (await PoolSessions.CountAsync(TestDbContextFactory.ConnectionString, pool)).Busy;

    /// <summary>A pooled store's empty read rolls back after it has returned, so its connection is busy a moment longer.</summary>
    private async Task<int> BusyAfterBackgroundRollbacksAsync(string pool)
    {
        for (var waited = 0; ; waited += 20)
        {
            var busy = await BusyAsync(pool);
            if (busy == 0 || waited >= 10_000) return busy;
            await Task.Delay(20);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAndReadNext_CommitsTheSave_AndHandsOverTheNextRowsStillLocked(bool lanes)
    {
        await SeedAsync(5);
        var ids = await IdsInClaimOrderAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source, lanes);
        var first = await store.ReadBatchAsync(2);
        Assert.Equal(ids[..2], IdsOf(first));

        var (saved, next) = await first.SaveAndReadNextAsync(ids[..2], default, batchSize: 2);

        Assert.Equal(new OutboxSavedOutcomes(Completed: 2, Retried: 0, Released: 0), saved);
        Assert.NotNull(next);
        Assert.Equal(ids[2..4], IdsOf(next));
        Assert.Equal(new byte[] { 2 }, next.Messages[0].Content.ToArray());
        // The save is durable before the next batch is dispatched, and ending the first batch does not release the next one's rows.
        await first.DisposeAsync();
        Assert.Equal(2, await ProcessedAsync());
        using (var competitor = PooledStore(source))
        await using (var others = await competitor.ReadBatchAsync(10))
            Assert.Equal(ids[4..], IdsOf(others));

        Assert.Equal(2, (await next.SaveAsync(ids[2..4], default)).Completed);
        await next.DisposeAsync();
        Assert.Equal(4, await ProcessedAsync());
        // The connection is free again: the store reads the last row.
        await using var last = await store.ReadBatchAsync(10);
        Assert.Equal(ids[4..], IdsOf(last));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAndReadNext_WithNoRowLeft_ReturnsAnEmptyBatch_AndGivesTheConnectionBack(bool lanes)
    {
        await SeedAsync(2);
        var ids = await IdsInClaimOrderAsync();
        await using var source = Source(out var pool);
        using var store = Store(source, lanes);
        var first = await store.ReadBatchAsync(2);

        var (saved, next) = await first.SaveAndReadNextAsync(ids, default, batchSize: 2);

        Assert.Equal(2, saved.Completed);
        // Not null: the claim ran and found nothing, so the caller need not read again.
        Assert.NotNull(next);
        Assert.Empty(next.Messages);
        await first.DisposeAsync();
        await next.DisposeAsync();
        Assert.Equal(2, await ProcessedAsync());
        await using (var again = await store.ReadBatchAsync(2))
            Assert.Empty(again.Messages);
        // A pooled store holds no connection between batches; a lane store keeps its lane.
        if (!lanes) Assert.Equal(0, await BusyAfterBackgroundRollbacksAsync(pool));
    }

    /// <summary>On the wire, warm: a claim is one round trip, a save with its COMMIT is one, and so is a save that also claims.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaimAndSave_AreOneRoundTripEach_AndOneTogether(bool lanes)
    {
        const int Warm = 4, Batches = 24;
        await SeedAsync(2 * 2 * (Batches + 1));
        var frames = new PostgresFrames();
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(database.Host!, database.Port, frames);
        (database.Host, database.Port, database.SslMode, database.GssEncryptionMode) = ("127.0.0.1", proxy.Port, SslMode.Disable, GssEncryptionMode.Disable);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        using var store = Store(source, lanes);
        for (var i = 0; i < Batches; i++)
        {
            var before = frames.Sent;
            var batch = await store.ReadBatchAsync(2);
            var claimed = frames.Sent;
            Assert.Equal(2, (await batch.SaveAsync(IdsOf(batch), default)).Completed);
            await batch.DisposeAsync();
            if (i < Warm) continue;
            // BEGIN travels in front of the claim, and for a pooled connection the reset as well.
            Assert.Equal(new(Syncs: 1, Queries: lanes ? 1 : 2), claimed - before);
            Assert.Equal(new(Syncs: 1, Queries: 0), frames.Sent - claimed);
        }

        var open = await store.ReadBatchAsync(2);
        for (var i = 0; i < Batches; i++)
        {
            var before = frames.Sent;
            var (saved, next) = await open.SaveAndReadNextAsync(IdsOf(open), default, batchSize: 2);
            await open.DisposeAsync();
            Assert.Equal(2, saved.Completed);
            Assert.Equal(2, next!.Messages.Count);
            open = next;
            if (i >= Warm) Assert.Equal(new(Syncs: 1, Queries: 0), frames.Sent - before);
        }
        await open.DisposeAsync();
    }

    /// <summary>DeleteInline: one chained save deletes the row stored inline and marks the one stored out of line, and the batch
    /// it claims knows which of its own rows are which.</summary>
    [Fact]
    public async Task SaveAndReadNext_WithDeleteInline_DeletesAndMarks_AndTheClaimedBatchRoutesItsOwnRows()
    {
        Guid[] ids;
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
            // Random, so incompressible: the 8 KB contents go out of line (TOAST), the 512 B ones stay in their rows.
            int[] sizes = [512, 8192, 8192, 512];
            ids = sizes.Select((_, i) => OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i - 10))).ToArray();
            for (var i = 0; i < sizes.Length; i++)
            {
                db.OutboxMessages.Add(new OutboxMessageEntity
                {
                    Id = ids[i], TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None,
                    Content = RandomNumberGenerator.GetBytes(sizes[i]),
                });
            }

            await db.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = Layout, Completion = OutboxCompletion.DeleteInline };
        var first = await store.ReadBatchAsync(2);

        var (saved, next) = await first.SaveAndReadNextAsync(ids[..2], default, batchSize: 2);

        Assert.Equal(new OutboxSavedOutcomes(Completed: 2, Retried: 0, Released: 0), saved);
        Assert.NotNull(next);
        Assert.Equal(ids[2..], IdsOf(next));
        await first.DisposeAsync();
        await using (next)
            Assert.Equal(2, (await next.SaveAsync(ids[2..], default)).Completed);
        await using var verify = TestDbContextFactory.CreateDbContext();
        var rows = await verify.OutboxMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(ids[1..3], rows.Select(m => m.Id));
        Assert.All(rows, m => Assert.NotNull(m.ProcessedOnUtc));
    }

    [Fact]
    public async Task SaveAndReadNext_SavesRetriesToo()
    {
        await SeedAsync(3);
        var ids = await IdsInClaimOrderAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        await using var first = await store.ReadBatchAsync(2);

        var (saved, next) = await first.SaveAndReadNextAsync(ids[..1], new[] { new OutboxRetry(ids[1], 0, "boom", TimeSpan.FromMinutes(1)) }, batchSize: 2);

        Assert.Equal(new OutboxSavedOutcomes(Completed: 1, Retried: 1, Released: 0), saved);
        Assert.NotNull(next);
        await using (next) Assert.Equal(ids[2..], IdsOf(next));
        await using var db = TestDbContextFactory.CreateDbContext();
        var retried = await db.OutboxMessages.SingleAsync(m => m.RetryCount == 1);
        Assert.Equal(ids[1], retried.Id);
        Assert.NotNull(retried.NextRetryAt);
    }

    /// <summary>The fault the plan names: the claim fails after the COMMIT, and the caller must still learn that the save committed.</summary>
    [Fact]
    public async Task ClaimFailingAfterTheCommit_ReportsTheSaveAsCommitted()
    {
        await SeedAsync(4);
        var ids = await IdsInClaimOrderAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var batch = await store.ReadBatchAsync(2);
        // The open transaction stays read-write. The one the claim begins is read-only, where a locking read fails.
        await using (var breakNextTransaction = new NpgsqlCommand("SET default_transaction_read_only = on", ((NpgsqlOutboxReadBatch)batch).Connection))
            await breakNextTransaction.ExecuteNonQueryAsync();

        var (saved, next) = await batch.SaveAndReadNextAsync(ids[..2], default, batchSize: 2);

        Assert.Equal(new OutboxSavedOutcomes(Completed: 2, Retried: 0, Released: 0), saved);
        Assert.Null(next);
        // Ending the failed claim's transaction is not an error either.
        await batch.DisposeAsync();
        Assert.Equal(2, await ProcessedAsync());
        // Nothing stayed claimed, and the store works on.
        await using var rest = await store.ReadBatchAsync(10);
        Assert.Equal(ids[2..], IdsOf(rest));
    }

    [Fact]
    public async Task OutcomeThatDidNotUpdateItsRow_FailsBeforeTheCommit_AndClaimsNothing()
    {
        await SeedAsync(4);
        var ids = await IdsInClaimOrderAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = PooledStore(source);
        var batch = await store.ReadBatchAsync(2);
        // Inside the batch's own transaction, so the completion finds one row already processed.
        await using (var steal = new NpgsqlCommand($"UPDATE {Tables.State} SET processed_on_utc = now() WHERE id = $1", ((NpgsqlOutboxReadBatch)batch).Connection)
            { Parameters = { new NpgsqlParameter<Guid> { TypedValue = ids[0] } } })
        {
            await steal.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => batch.SaveAndReadNextAsync(ids[..2], default, batchSize: 2).AsTask());

        await batch.DisposeAsync();
        Assert.Equal(0, await ProcessedAsync());
        await using var all = await store.ReadBatchAsync(10);
        Assert.Equal(ids, IdsOf(all));
    }

    [Fact]
    public async Task Drain_WithoutClaimWithSave_ReadsBeforeEveryBatch()
    {
        await SeedAsync(35);
        await using var source = Source(out var pool);
        using var inner = PooledStore(source);
        var store = new CountingStore(inner);
        var publisher = new CountingPublisher();
        await using var provider = Pipeline(store, publisher, claimWithSave: false);

        var drained = await provider.GetRequiredService<OutboxPipeline>().DrainAsync(default);

        Assert.Null(drained.Error);
        Assert.Equal(35, publisher.Published);
        Assert.Equal(35, await ProcessedAsync());
        // The drain's first read, then the lane reads three times: two full batches and the partial one that ends it.
        Assert.Equal(4, store.Reads);
        Assert.Equal(0, await BusyAsync(pool));
    }

    [Theory]
    [InlineData(35)]
    [InlineData(30)]
    public async Task Drain_ReadsOncePerLane_AndThenClaimsWithEachSave(int messages)
    {
        await SeedAsync(messages);
        await using var source = Source(out var pool);
        using var inner = PooledStore(source);
        var store = new CountingStore(inner);
        var publisher = new CountingPublisher();
        await using var provider = Pipeline(store, publisher);

        var drained = await provider.GetRequiredService<OutboxPipeline>().DrainAsync(default);

        Assert.Null(drained.Error);
        Assert.Equal(messages, drained.Result.Acknowledged);
        Assert.Equal(messages, publisher.Published);
        Assert.Equal(messages, await ProcessedAsync());
        // The drain's first read, then the lane's first read; every later batch came with the save before it.
        Assert.Equal(2, store.Reads);
        Assert.Equal(0, await BusyAsync(pool));
    }

    [Fact]
    public async Task StopRightAfterAChainedSave_ReleasesTheBatchItClaimed()
    {
        await SeedAsync(30);
        await using var source = Source(out var pool);
        using var inner = PooledStore(source);
        using var stopping = new CancellationTokenSource();
        await using var provider = Pipeline(new StopAfterChainedSave(inner, stopping), new CountingPublisher());

        var drained = await provider.GetRequiredService<OutboxPipeline>().DrainAsync(stopping.Token);

        // The drain's first batch and the lane's first batch were saved; the batch claimed with the second save was not dispatched.
        Assert.IsType<OperationCanceledException>(drained.Error, exactMatch: false);
        Assert.Equal(20, await ProcessedAsync());
        Assert.Equal(0, await BusyAsync(pool));
        await using var released = await inner.ReadBatchAsync(100);
        Assert.Equal(10, released.Messages.Count);
    }

    private static ServiceProvider Pipeline(IOutboxStore store, IOutboxPublisher publisher, bool claimWithSave = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton(publisher);
        // ClaimWithSave is off unless it is set, so the control leaves it alone.
        var options = new OutboxOptions { BatchSize = 10, ConcurrentBatches = 1, PublishParallelism = 4 };
        if (claimWithSave) options.ClaimWithSave = true;
        services.AddSingleton(Options.Create(options));
        services.AddSingleton<OutboxDispatcher>();
        services.AddSingleton<OutboxPipeline>();
        return services.BuildServiceProvider();
    }

    private sealed class CountingPublisher : IOutboxPublisher
    {
        private int _published;
        public int Published => Volatile.Read(ref _published);
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _published);
            return new(OutboxPublishResult.Published);
        }
    }

    /// <summary>Counts the reads that reach the store. Batches are passed through, so their saves still claim.</summary>
    private sealed class CountingStore(IOutboxStore inner) : IOutboxStore
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            return inner.ReadBatchAsync(batchSize, lane, ct);
        }
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => inner.GetBacklogAsync(ct);
    }

    /// <summary>Requests the stop while a chained save is returning, which is after the dispatcher last looked at the token.</summary>
    private sealed class StopAfterChainedSave(IOutboxStore inner, CancellationTokenSource stopping) : IOutboxStore
    {
        public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) =>
            new Batch(await inner.ReadBatchAsync(batchSize, lane, ct), stopping);
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => inner.GetDeadLettersAsync(limit, ct);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => inner.ReplayAsync(id, ct);
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => inner.GetBacklogAsync(ct);

        private sealed class Batch(IOutboxReadBatch inner, CancellationTokenSource stopping) : IOutboxReadBatch
        {
            public IReadOnlyList<OutboxStoredMessage> Messages => inner.Messages;
            public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
                CancellationToken ct = default) => inner.SaveAsync(confirmed, failures, ct);
            public async ValueTask<OutboxSavedAndNext> SaveAndReadNextAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
                int batchSize, CancellationToken ct = default)
            {
                var saved = await inner.SaveAndReadNextAsync(confirmed, failures, batchSize, ct);
                stopping.Cancel();
                return saved;
            }
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}

[Collection(Name)]
public sealed class SingleTableOutboxChainedReadTests(LayoutDatabases databases) : OutboxChainedReadTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxChainedReadTests";
}

[Collection(SingleTableOutboxChainedReadTests.Name)]
public sealed class SplitOutboxChainedReadTests(LayoutDatabases databases) : OutboxChainedReadTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableOutboxChainedReadTests.Name)]
public sealed class OutboxChainedReadTestsCollection : ICollectionFixture<LayoutDatabases>;
