using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
    // Each fits alone. Together the first claim of ten rows stops at the third, and the largest row fits only alone.
    private static readonly int[] Sizes = [1000, 1500, 4000, 2000, 1000, 10, 10, 3000, 10, 10, 10, 10];

    private async Task<Guid[]> SeedAsync()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(Tables.Truncate);
        var ids = new Guid[Sizes.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(i - ids.Length));
            var content = new byte[Sizes[i]];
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
        ? new NpgsqlLaneOutboxStore(source, lanes: 2) { Schema = TestSchema.Current, Layout = Layout, Completion = OutboxCompletion.MarkProcessed, MaxBatchPayload = Limit }
        : new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = Layout, Completion = OutboxCompletion.MarkProcessed, MaxBatchPayload = Limit };

    private static Guid[] IdsOf(IOutboxReadBatch batch) => batch.Messages.Select(m => m.Id).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Drains_SendEveryRowOnce(bool lanes)
    {
        var ids = await SeedAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = Store(source, lanes);
        var publisher = new RecordingPublisher();
        var services = new ServiceCollection().AddLogging().AddSingleton<IOutboxStore>(store).AddSingleton<IOutboxPublisher>(publisher)
            .AddSingleton(Options.Create(new OutboxOptions { BatchSize = 10, ConcurrentBatches = 1 }))
            .AddSingleton<OutboxDispatcher>().AddSingleton<OutboxPipeline>();
        await using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredService<OutboxPipeline>();

        // A worker drains again at every wake. A drain that takes no row would never end this.
        for (var left = ids.Length; left > 0;)
        {
            var drained = await pipeline.DrainAsync(default);
            Assert.Null(drained.Error);
            Assert.True(drained.Result.Acknowledged > 0);
            left -= drained.Result.Acknowledged;
        }

        Assert.Equal(ids, publisher.Sent.Keys.Order());
        for (var i = 0; i < ids.Length; i++) Assert.Equal((1, Sizes[i], (byte)(i + 1)), publisher.Sent[ids[i]]);
        Assert.Equal((long)ids.Length, await SqlAsync($"SELECT count(*) FROM {Tables.State} WHERE processed_on_utc IS NOT NULL AND retry_count = 0"));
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
        internal ConcurrentDictionary<Guid, (int Times, int Size, byte First)> Sent { get; } = new();

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var (size, first) = (message.Content.Length, message.Content.Span[0]);
            Sent.AddOrUpdate(message.Id, (1, size, first), (_, seen) => (seen.Times + 1, size, first));
            return new(OutboxPublishResult.Published);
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
