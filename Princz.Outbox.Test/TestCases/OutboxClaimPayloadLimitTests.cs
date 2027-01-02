using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A claim whose payloads do not fit in one array together. The limit is 4 KB here instead of about 2 GiB.</summary>
public abstract class OutboxClaimPayloadLimitTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    private const int Limit = 4096;
    private const string Mark = "Paused: big";
    private readonly WarningLog _log = new();
    // Each fits alone. Together the first claim of ten rows stops at the third, and the largest row fits only alone.
    private static readonly int[] Sizes = [1000, 1500, 4000, 2000, 1000, 10, 10, 3000, 10, 10, 10, 10];

    private async Task<Guid[]> SeedAsync(int[]? sizes = null)
    {
        sizes ??= Sizes;
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        var ids = new Guid[sizes.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i - ids.Length));
            var content = new byte[sizes[i]];
            Array.Fill(content, (byte)(i + 1));
            db.OutboxMessages.Add(new OutboxMessageEntity { Id = ids[i], TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = content });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    private async Task<object?> SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private NpgsqlOutboxStore Store(NpgsqlDataSource source, bool lanes = false) => lanes
        ? new NpgsqlLaneOutboxStore(source, lanes: 2) { Schema = TestSchema.Current, Layout = Layout, Completion = OutboxCompletion.MarkProcessed, MaxBatchPayload = Limit, Logger = _log }
        : new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = Layout, Completion = OutboxCompletion.MarkProcessed, MaxBatchPayload = Limit, Logger = _log };

    private static ServiceProvider Services(NpgsqlOutboxStore store, IOutboxPublisher publisher) =>
        new ServiceCollection().AddLogging().AddSingleton<IOutboxStore>(store).AddSingleton(publisher)
            .AddSingleton(Options.Create(new OutboxOptions { BatchSize = 10, ConcurrentBatches = 1 }))
            .AddSingleton<OutboxDispatcher>().AddSingleton<OutboxPipeline>().BuildServiceProvider();

    private static Guid[] IdsOf(IOutboxReadBatch batch) => batch.Messages.Select(m => m.Id).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneDrain_SendsEveryRowOnce(bool lanes)
    {
        var ids = await SeedAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source, lanes);
        var publisher = new RecordingPublisher();
        await using var provider = Services(store, publisher);

        // One drain: a claim cut short reads again at once, as a full one does, and waits for no wake or poll.
        var drained = await provider.GetRequiredService<OutboxPipeline>().DrainAsync(default);

        Assert.Null(drained.Error);
        Assert.Equal(ids.Length, drained.Result.Acknowledged);
        Assert.Equal(ids, publisher.Sent.Keys.Order());
        for (var i = 0; i < ids.Length; i++) Assert.Equal((1, Sizes[i], (byte)(i + 1)), publisher.Sent[ids[i]]);
        Assert.Equal((long)ids.Length, await SqlAsync($"SELECT count(*) FROM {Tables.State} WHERE processed_on_utc IS NOT NULL AND retry_count = 0"));
    }

    /// <summary>The retry worker reads on while <see cref="OutboxPipeline.MayHaveMore"/> says so, and then waits for its next poll.</summary>
    [Fact]
    public async Task OnePollOfTheRetryLane_SendsEveryDueRow()
    {
        var ids = await SeedAsync();
        await SqlAsync($"UPDATE {Tables.State} SET next_retry_at = now() - interval '1 minute'");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source);
        var publisher = new RecordingPublisher();
        await using var provider = Services(store, publisher);
        var pipeline = provider.GetRequiredService<OutboxPipeline>();

        while (OutboxPipeline.MayHaveMore(await pipeline.RunBatchAsync(OutboxReadLane.Due, default), 10)) { }

        Assert.Equal(ids, publisher.Sent.Keys.Order());
    }

    /// <summary>
    /// Rows at the head that this process cannot send fill every claim by their size, never by their number. They are deferred
    /// as in a full batch, or the small rows behind them would never be read.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RowsBehindLargeRowsThatCannotBeSent_AreSent(bool missingDestination, bool lanes)
    {
        const int Bad = 10;
        var ids = await SeedAsync([.. Enumerable.Repeat(1000, Bad), 10, 10, 10, 10, 10]);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source, lanes);
        var publisher = new RecordingPublisher
        {
            LargeRows = missingDestination ? OutboxPublishResult.MissingDestination("No queue is bound.") : OutboxPublishResult.UnknownType
        };
        await using var provider = Services(store, publisher);
        var pipeline = provider.GetRequiredService<OutboxPipeline>();

        // A claim takes four of the large rows. An unknown type is released at its first read and deferred at its second.
        for (var i = 0; i < 3; i++) Assert.Null((await pipeline.DrainAsync(default)).Error);

        Assert.Equal(ids[Bad..], publisher.Sent.Keys.Order());
        Assert.All(publisher.Sent.Values, sent => Assert.Equal(1, sent.Times));
        // The last two came with the small rows in a batch that was not cut short, so they follow the rules for such a batch.
        Assert.Equal(8L, await SqlAsync($"SELECT count(*) FROM {Tables.State} WHERE next_retry_at > now() AND retry_count = 0 AND processed_on_utc IS NULL"));
        Assert.Equal(missingDestination ? 10 : 18, publisher.NotSent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaimCutShort_IsLoggedOncePerStore(bool early)
    {
        await SeedAsync();
        if (early) await SqlAsync($"UPDATE {Tables.State} SET error = '{Mark}', next_retry_at = now() + interval '1 hour'");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source);

        for (var i = 0; i < 2; i++)
        {
            await using var batch = early ? (await store.ClaimEarlyAsync(10, Mark, [], null)).Batch : await store.ReadBatchAsync(10);
            Assert.Equal(2, batch.Messages.Count);
        }

        Assert.Contains("asked for 10 rows and took 2,", Assert.Single(_log.Lines), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(OutboxReadLane.Fresh)]
    [InlineData(OutboxReadLane.Due)]
    public async Task RowsThatDoNotFit_AreFreeForAnotherDispatcher(OutboxReadLane lane)
    {
        var ids = await SeedAsync();
        if (lane == OutboxReadLane.Due)
            await SqlAsync($"UPDATE {Tables.State} s SET next_retry_at = now() - interval '1 hour' + n * interval '1 second' FROM (SELECT id, row_number() OVER (ORDER BY id) n FROM {Tables.State}) r WHERE r.id = s.id");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source);
        using var other = PooledStore(source);

        await using var first = await store.ReadBatchAsync(10, lane);
        await using var second = await other.ReadBatchAsync(100, lane);

        Assert.Equal(ids[..2], IdsOf(first));
        Assert.Equal(ids[2..], IdsOf(second).Order());
    }

    [Fact]
    public async Task ClaimWithASave_LeavesTheRowsToTheNextRead()
    {
        var ids = await SeedAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source);
        await using (var first = await store.ReadBatchAsync(2))
        {
            var (saved, next) = await first.SaveAndReadNextAsync(ids[..2], default, batchSize: 10);
            Assert.Equal(new OutboxSavedOutcomes(Completed: 2, Retried: 0, Released: 0), saved);
            Assert.Null(next);
        }
        await using var second = await store.ReadBatchAsync(10);
        Assert.Equal(ids[2], Assert.Single(second.Messages).Id);
    }

    [Fact]
    public async Task EarlyClaims_FindEveryRowOnce()
    {
        var ids = await SeedAsync();
        await SqlAsync($"UPDATE {Tables.State} s SET error = '{Mark}', next_retry_at = now() + interval '1 hour' + n * interval '1 second' FROM (SELECT id, row_number() OVER (ORDER BY id) n FROM {Tables.State}) r WHERE r.id = s.id");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source);
        using var other = PooledStore(source);

        var found = new List<Guid>();
        OutboxEarlyPosition? at = null;
        do
        {
            var claim = await store.ClaimEarlyAsync(10, Mark, [], at);
            await using var batch = claim.Batch;
            Assert.NotEmpty(batch.Messages);
            found.AddRange(IdsOf(batch));
            at = claim.Reached;
            var rest = await other.ClaimEarlyAsync(100, Mark, [], null);
            await using (rest.Batch) Assert.Equal(ids.Length - batch.Messages.Count, rest.Batch.Messages.Count);
        }
        while (at is not null);
        Assert.Equal(ids, found);
    }

    private sealed class RecordingPublisher : IOutboxPublisher
    {
        private int _notSent;
        internal ConcurrentDictionary<Guid, (int Times, int Size, byte First)> Sent { get; } = new();
        /// <summary>The answer for a row of 1,000 bytes or more; null sends it.</summary>
        internal OutboxPublishResult? LargeRows { get; init; }
        internal int NotSent => Volatile.Read(ref _notSent);

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            if (LargeRows is { } answer && message.Content.Length >= 1000)
            {
                Interlocked.Increment(ref _notSent);
                return new(answer);
            }
            var (size, first) = (message.Content.Length, message.Content.Span[0]);
            Sent.AddOrUpdate(message.Id, (1, size, first), (_, seen) => (seen.Times + 1, size, first));
            return new(OutboxPublishResult.Published);
        }
    }

    private sealed class WarningLog : ILogger
    {
        internal ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Lines.Enqueue(formatter(state, exception));
        }
    }
}

[Collection(Name)]
public sealed class SingleTableOutboxClaimPayloadLimitTests(LayoutDatabases databases) : OutboxClaimPayloadLimitTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxClaimPayloadLimitTests";
}

[Collection(SingleTableOutboxClaimPayloadLimitTests.Name)]
public sealed class SplitOutboxClaimPayloadLimitTests(LayoutDatabases databases) : OutboxClaimPayloadLimitTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableOutboxClaimPayloadLimitTests.Name)]
public sealed class OutboxClaimPayloadLimitTestsCollection : ICollectionFixture<LayoutDatabases>;
