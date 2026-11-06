using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxStoreContractTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private async Task<Guid[]> SeedAsync(int count, int size = 16)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
        var ids = new Guid[count];
        for (var i = 0; i < count; i++)
        {
            var payload = new byte[size];
            Array.Fill(payload, (byte)(i + 1));
            ids[i] = Guid.NewGuid();
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = ids[i], TypeId = 1, Content = payload, OccurredOnUtc = DateTime.UtcNow.AddSeconds(i - count)
            });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    private static readonly TimeSpan[] Intervals = [TimeSpan.FromMinutes(1)];

    [Fact]
    public async Task ConcurrentReadsAndSaves_ReuseCommandsAcrossPhysicalConnectionsSafely()
    {
        var ids = await SeedAsync(64);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=8");
        using var store = new NpgsqlOutboxStore(source);
        var completed = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            var count = 0;
            while (true)
            {
                await using var batch = await store.ReadBatchAsync(2);
                if (batch.Messages.Count == 0) return count;
                var batchIds = batch.Messages.Select(m => m.Id).ToArray();
                count += (await batch.SaveAsync(batchIds, default, Intervals)).Completed;
            }
        }));
        Assert.Equal(ids.Length, completed.Sum());
        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(64, await verify.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null));
    }

    [Fact]
    public async Task Read_OwnsRowsWithoutWritingThem_AndReturnsOnlyItsOwnPayloads()
    {
        var ids = await SeedAsync(3, 8192);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        await using var first = await store.ReadBatchAsync(2);
        Assert.Equal(2, first.Messages.Count);
        Assert.Equal(ids[0], first.Messages[0].Id);
        Assert.All(first.Messages[0].Content.ToArray(), b => Assert.Equal(1, b));

        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, await verify.OutboxMessages.CountAsync(m => m.LockedBy != null || m.LeasedUntil != null));
        await using var second = await store.ReadBatchAsync(2);
        Assert.Single(second.Messages);
        Assert.Equal(ids[2], second.Messages[0].Id);
        Assert.All(first.Messages[0].Content.ToArray(), b => Assert.Equal(1, b));
        Assert.All(second.Messages[0].Content.ToArray(), b => Assert.Equal(3, b));
    }

    [Fact]
    public async Task BatchFailures_RetryDeadLetterAndReplayPreserveMessageIdentity()
    {
        var ids = await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var intervals = new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2) };
        await using (var first = await store.ReadBatchAsync(3))
        {
            var saved = await first.SaveAsync(new[] { ids[2] }, new OutboxRetry[]
            {
                new(ids[0], 0, "temporary"), new(ids[1], 0, "temporary")
            }, intervals);
            Assert.Equal(new OutboxSavedOutcomes(1, 2, 0), saved);
        }
        await using (var waiting = await store.ReadBatchAsync(3))
            Assert.Empty(waiting.Messages);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("UPDATE outbox.outbox_messages SET next_retry_at = NOW() - INTERVAL '1 second' WHERE processed_on_utc IS NULL");
        await using (var retry = await store.ReadBatchAsync(3))
        {
            Assert.Equal(2, retry.Messages.Count);
            Assert.All(retry.Messages, m => Assert.Equal(1, m.RetryCount));
            Assert.Equal(2, (await retry.SaveAsync(default, new OutboxRetry[]
            {
                new(ids[0], 1, "permanent"), new(ids[1], 1, "permanent")
            }, intervals)).Retried);
        }
        Assert.Equal(2, (await store.GetDeadLettersAsync(10)).Count);
        Assert.Equal(1, await store.ReplayAsync(ids[0]));
        await using var replay = await store.ReadBatchAsync(3);
        var message = Assert.Single(replay.Messages);
        Assert.Equal(ids[0], message.Id);
        Assert.Equal(0, message.RetryCount);
        Assert.Equal(1, (await store.GetDeadLettersAsync(10)).Count);
    }

    [Fact]
    public async Task ReleasedRows_AreImmediatelyReadable_WithoutSpendingARetry()
    {
        var ids = await SeedAsync(2);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        await using (var first = await store.ReadBatchAsync(2))
            Assert.Equal(new OutboxSavedOutcomes(1, 0, 1), await first.SaveAsync(new[] { ids[0] }, default, Intervals));
        await using var next = await store.ReadBatchAsync(2);
        var released = Assert.Single(next.Messages);
        Assert.Equal(ids[1], released.Id);
        Assert.Equal(0, released.RetryCount);
        await using var db = TestDbContextFactory.CreateDbContext();
        var row = await db.OutboxMessages.SingleAsync(m => m.Id == ids[1]);
        Assert.Null(row.NextRetryAt);
        Assert.Null(row.Error);
    }

    public static TheoryData<string> UnstorableErrors => new()
    {
        new string('x', 3999) + "\U0001F600 split by truncation",
        "broker said \0 nul",
    };

    [Theory]
    [MemberData(nameof(UnstorableErrors))]
    public async Task Retry_ErrorPostgresCannotStoreAsIs_StillRecordsTheFailure(string error)
    {
        var ids = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        await using (var batch = await store.ReadBatchAsync(1))
            Assert.Equal(1, (await batch.SaveAsync(default, new OutboxRetry[] { new(ids[0], 0, error) }, [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1)])).Retried);
        await using var db = TestDbContextFactory.CreateDbContext();
        var row = await db.OutboxMessages.SingleAsync();
        Assert.Equal(1, row.RetryCount);
        Assert.False(string.IsNullOrEmpty(row.Error));
    }

    [Fact]
    public async Task RepeatedDisposalAndCanceledRead_LeaveOtherBatchesAndConnectionsUsable()
    {
        var ids = await SeedAsync(3, 8192);
        // Each held batch owns a connection, so two batches need two.
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=2;Timeout=2");
        using var store = new NpgsqlOutboxStore(source);
        var first = await store.ReadBatchAsync(1);
        await using var second = await store.ReadBatchAsync(1);
        await first.DisposeAsync();
        await first.DisposeAsync();
        // The abandoned batch rolled back, so its row is the oldest eligible one again.
        await using var third = await store.ReadBatchAsync(1);
        Assert.Equal(ids[0], third.Messages[0].Id);
        Assert.Equal(ids[1], second.Messages[0].Id);
        Assert.All(second.Messages[0].Content.ToArray(), b => Assert.Equal(2, b));
        Assert.All(third.Messages[0].Content.ToArray(), b => Assert.Equal(1, b));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var unused = await store.ReadBatchAsync(1, canceled.Token);
        });
        Assert.Equal(1, (await second.SaveAsync(new[] { ids[1] }, default, Intervals)).Completed);
    }
}
