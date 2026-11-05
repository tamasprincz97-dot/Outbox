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

    [Fact]
    public async Task ConcurrentClaimsAndAcknowledgements_ReuseCommandsAcrossPhysicalConnectionsSafely()
    {
        var ids = await SeedAsync(64);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=8");
        using var store = new NpgsqlOutboxStore(source);
        var completed = await Task.WhenAll(Enumerable.Range(0, 8).Select(async worker =>
        {
            var count = 0;
            while (true)
            {
                var token = $"{worker}/{Guid.NewGuid():N}";
                using var batch = await store.ClaimAsync(2, token, TimeSpan.FromMinutes(1));
                if (batch.Count == 0) return count;
                var batchIds = batch.Select(m => m.Id).ToArray();
                count += await store.CompleteAsync(batchIds, token);
            }
        }));
        Assert.Equal(ids.Length, completed.Sum());
        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(64, await verify.OutboxMessages.CountAsync(m => m.ProcessedOnUtc != null));
    }

    [Fact]
    public async Task Claim_CommitsOwnershipAndReturnsOnlyItsOwnPayloads()
    {
        var ids = await SeedAsync(3, 8192);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        using var first = await store.ClaimAsync(2, "claim-one", TimeSpan.FromMinutes(1));
        Assert.Equal(2, first.Count);
        Assert.Equal(ids[0], first[0].Id);
        Assert.All(first[0].Content.ToArray(), b => Assert.Equal(1, b));

        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(2, await verify.OutboxMessages.CountAsync(m => m.LockedBy == "claim-one"));
        using var second = await store.ClaimAsync(2, "claim-two", TimeSpan.FromMinutes(1));
        Assert.Single(second);
        Assert.Equal(ids[2], second[0].Id);
        Assert.All(first[0].Content.ToArray(), b => Assert.Equal(1, b));
    }

    [Fact]
    public async Task ExpiredClaim_CannotAcknowledgeTheNewOwnersMessage()
    {
        var ids = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        using var first = await store.ClaimAsync(1, "old-claim", TimeSpan.FromMinutes(1));
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("UPDATE outbox.outbox_messages SET leased_until = NOW() - INTERVAL '1 second'");
        using var second = await store.ClaimAsync(1, "new-claim", TimeSpan.FromMinutes(1));
        Assert.Single(second);
        Assert.Equal(0, await store.CompleteAsync(ids, "old-claim"));
        Assert.Equal(1, await store.CompleteAsync(ids, "new-claim"));
        Assert.Equal(0, await store.CompleteAsync(ids, "new-claim"));
    }

    [Fact]
    public async Task BatchFailures_RetryDeadLetterAndReplayPreserveMessageIdentity()
    {
        var ids = await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        var intervals = new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2) };
        using (var first = await store.ClaimAsync(3, "first", TimeSpan.FromMinutes(1)))
        {
            Assert.Equal(2, await store.RetryAsync(new OutboxRetry[]
            {
                new(ids[0], 0, "temporary"), new(ids[1], 0, "temporary")
            }, "first", intervals));
            Assert.Equal(1, await store.CompleteAsync(new[] { ids[2] }, "first"));
        }
        using (var waiting = await store.ClaimAsync(3, "too-early", TimeSpan.FromMinutes(1)))
            Assert.Empty(waiting);
        await using (var db = TestDbContextFactory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("UPDATE outbox.outbox_messages SET next_retry_at = NOW() - INTERVAL '1 second' WHERE processed_on_utc IS NULL");
        using (var retry = await store.ClaimAsync(3, "second", TimeSpan.FromMinutes(1)))
        {
            Assert.Equal(2, retry.Count);
            Assert.Equal(2, await store.RetryAsync(new OutboxRetry[]
            {
                new(ids[0], 1, "permanent"), new(ids[1], 1, "permanent")
            }, "second", intervals));
        }
        Assert.Equal(2, (await store.GetDeadLettersAsync(10)).Count);
        Assert.Equal(1, await store.ReplayAsync(ids[0]));
        using var replay = await store.ClaimAsync(3, "replay", TimeSpan.FromMinutes(1));
        var message = Assert.Single(replay);
        Assert.Equal(ids[0], message.Id);
        Assert.Equal(0, message.RetryCount);
        Assert.Equal(1, (await store.GetDeadLettersAsync(10)).Count);
    }

    [Fact]
    public async Task Renew_RejectsStaleTokenAndExtendsOnlyOwnedLease()
    {
        await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        using var batch = await store.ClaimAsync(1, "owner", TimeSpan.FromSeconds(1));
        Assert.Equal(0, await store.RenewAsync("other", TimeSpan.FromMinutes(1)));
        Assert.Equal(1, await store.RenewAsync("owner", TimeSpan.FromMinutes(1)));
        await using var db = TestDbContextFactory.CreateDbContext();
        Assert.True((await db.OutboxMessages.SingleAsync()).LeasedUntil > DateTimeOffset.UtcNow.AddSeconds(30));
    }

    [Fact]
    public async Task RenewByIds_ExtendsOnlyTheNamedRowsThatTheTokenOwns()
    {
        await SeedAsync(3);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        using var owned = await store.ClaimAsync(2, "owner", TimeSpan.FromSeconds(1));
        using var foreign = await store.ClaimAsync(1, "other", TimeSpan.FromSeconds(1));
        Guid[] ownedIds = [owned[0].Id, owned[1].Id];

        Assert.Equal(0, await store.RenewAsync(ownedIds.AsMemory(), "other", TimeSpan.FromMinutes(1)));
        Assert.Equal(0, await store.RenewAsync(new[] { foreign[0].Id }.AsMemory(), "owner", TimeSpan.FromMinutes(1)));
        Assert.Equal(0, await store.RenewAsync(ReadOnlyMemory<Guid>.Empty, "owner", TimeSpan.FromMinutes(1)));
        Assert.Equal(2, await store.RenewAsync(ownedIds.AsMemory(), "owner", TimeSpan.FromMinutes(1)));

        await using var db = TestDbContextFactory.CreateDbContext();
        var limit = DateTimeOffset.UtcNow.AddSeconds(30);
        Assert.Equal(2, await db.OutboxMessages.CountAsync(m => m.LeasedUntil > limit));
    }

    [Fact]
    public async Task Release_RequeuesOnlyOwnedMessagesWithoutSpendingARetry()
    {
        var ids = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var store = new NpgsqlOutboxStore(source);
        using var first = await store.ClaimAsync(1, "owner", TimeSpan.FromMinutes(1));
        Assert.Equal(0, await store.ReleaseAsync(ids, "other"));
        Assert.Equal(1, await store.ReleaseAsync(ids, "owner"));
        using var next = await store.ClaimAsync(1, "next", TimeSpan.FromMinutes(1));
        Assert.Equal(0, Assert.Single(next).RetryCount);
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
        using var batch = await store.ClaimAsync(1, "owner", TimeSpan.FromMinutes(1));
        Assert.Equal(1, await store.RetryAsync(new OutboxRetry[] { new(ids[0], 0, error) }, "owner", [TimeSpan.FromMinutes(1)]));
    }

    [Fact]
    public async Task RepeatedDisposalAndCanceledClaim_LeaveOtherBatchesAndConnectionsUsable()
    {
        var ids = await SeedAsync(3, 8192);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Timeout=2");
        using var store = new NpgsqlOutboxStore(source);
        using var first = await store.ClaimAsync(1, "first", TimeSpan.FromMinutes(1));
        using var second = await store.ClaimAsync(1, "second", TimeSpan.FromMinutes(1));
        first.Dispose();
        first.Dispose();
        using var third = await store.ClaimAsync(1, "third", TimeSpan.FromMinutes(1));
        Assert.Equal(ids[1], second[0].Id);
        Assert.All(second[0].Content.ToArray(), b => Assert.Equal(2, b));
        Assert.All(third[0].Content.ToArray(), b => Assert.Equal(3, b));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var unused = await store.ClaimAsync(1, "canceled", TimeSpan.FromMinutes(1), canceled.Token);
        });
        Assert.Equal(1, await store.CompleteAsync(new[] { ids[1] }, "second"));
    }
}
