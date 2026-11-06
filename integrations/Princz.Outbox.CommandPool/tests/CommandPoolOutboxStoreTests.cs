using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Outbox.Storage;
using Testcontainers.PostgreSql;
using Xunit;

namespace Princz.Outbox.CommandPool.Tests;

public sealed class CommandPoolPostgres : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
    public string ConnectionString => _container.GetConnectionString();
    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync();
        db.OutboxMessageTypes.Add(new OutboxMessageEntityType { Id = 1, AssemblyQualifiedTypeName = "optional-adapter-test" });
        await db.SaveChangesAsync();
    }
    public OutboxDbContext CreateContext() => new(new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(ConnectionString).Options);
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

public sealed class CommandPoolOutboxStoreTests(CommandPoolPostgres fixture) : IClassFixture<CommandPoolPostgres>
{
    private async Task<(Guid[] Ids, byte[][] Payloads)> SeedAsync(int count, int payloadSize = 128)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
        var ids = new Guid[count];
        var payloads = new byte[count][];
        for (var index = 0; index < count; index++)
        {
            ids[index] = Guid.NewGuid();
            payloads[index] = RandomNumberGenerator.GetBytes(payloadSize);
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = ids[index], TypeId = 1, Content = payloads[index], OccurredOnUtc = DateTime.UtcNow.AddSeconds(index - count)
            });
        }
        await db.SaveChangesAsync();
        return (ids, payloads);
    }

    [Fact]
    public async Task Claim_CommitsBeforeReturning_AndPayloadsSurviveTheNextPoolUse()
    {
        var seeded = await SeedAsync(3, 256 * 1024);
        await using var source = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var store = new CommandPoolOutboxStore(source);
        using var first = await store.ClaimAsync(2, "first", TimeSpan.FromMinutes(1));
        using var second = await store.ClaimAsync(2, "second", TimeSpan.FromMinutes(1));
        Assert.Equal(2, first.Count);
        Assert.Equal(seeded.Ids[0], first[0].Id);
        Assert.Equal(seeded.Payloads[0], first[0].Content.ToArray());
        Assert.Equal(seeded.Ids[2], Assert.Single(second).Id);
        await using var observer = fixture.CreateContext();
        Assert.Equal(2, await observer.OutboxMessages.CountAsync(x => x.LockedBy == "first"));
    }

    [Fact]
    public async Task ConcurrentClaimers_ReceiveDisjointMessages()
    {
        var seeded = await SeedAsync(30);
        await using var source = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var store = new CommandPoolOutboxStore(source);
        var calls = Enumerable.Range(0, 6).Select(index => store.ClaimAsync(5, $"owner-{index}", TimeSpan.FromMinutes(1)).AsTask()).ToArray();
        var batches = await Task.WhenAll(calls);
        try
        {
            var claimed = batches.SelectMany(batch => batch).Select(message => message.Id).ToArray();
            Assert.Equal(30, claimed.Length);
            Assert.Equal(30, claimed.Distinct().Count());
            Assert.Equal(seeded.Ids.Order(), claimed.Order());
        }
        finally { foreach (var batch in batches) batch.Dispose(); }
    }

    [Fact]
    public async Task OldClaimToken_CannotCompleteRetryOrRenewAnotherOwnersDelivery()
    {
        var seeded = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var store = new CommandPoolOutboxStore(source);
        using var first = await store.ClaimAsync(1, "expired", TimeSpan.FromMinutes(1));
        await using (var db = fixture.CreateContext())
            await db.Database.ExecuteSqlRawAsync("UPDATE outbox.outbox_messages SET leased_until = NOW() - INTERVAL '1 second'");
        using var second = await store.ClaimAsync(1, "current", TimeSpan.FromMinutes(1));
        Assert.Single(second);
        Assert.Equal(0, await store.CompleteAsync(seeded.Ids, "expired"));
        Assert.Equal(0, await store.RetryAsync(new OutboxRetry[] { new(seeded.Ids[0], 0, "stale") }, "expired", [TimeSpan.FromMinutes(1)]));
        Assert.Equal(0, await store.RenewAsync("expired", TimeSpan.FromMinutes(2)));
        Assert.Equal(1, await store.RenewAsync("current", TimeSpan.FromMinutes(2)));
        Assert.Equal(1, await store.CompleteAsync(seeded.Ids, "current"));
        Assert.Equal(0, await store.CompleteAsync(seeded.Ids, "current"));
    }

    [Fact]
    public async Task RetryDeadLetterAndReplay_PreserveIdentityAndPayload()
    {
        var seeded = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var store = new CommandPoolOutboxStore(source);
        using var first = await store.ClaimAsync(1, "first", TimeSpan.FromMinutes(1));
        Assert.Equal(1, await store.RetryAsync(new OutboxRetry[] { new(seeded.Ids[0], 0, "permanent") }, "first", [TimeSpan.FromMinutes(1)]));
        Assert.Single(await store.GetDeadLettersAsync(10));
        Assert.Equal(1, await store.ReplayAsync(seeded.Ids[0]));
        using var replay = await store.ClaimAsync(1, "replay", TimeSpan.FromMinutes(1));
        Assert.Equal(seeded.Ids[0], Assert.Single(replay).Id);
        Assert.Equal(seeded.Payloads[0], replay[0].Content.ToArray());
        Assert.Equal(0, replay[0].RetryCount);
    }

    [Fact]
    public async Task CanceledCommand_DoesNotClaimMessages_AndDatasourceRemainsUsable()
    {
        var seeded = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var store = new CommandPoolOutboxStore(source);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var batch = await store.ClaimAsync(1, "canceled", TimeSpan.FromMinutes(1), canceled.Token);
        });
        using var retry = await store.ClaimAsync(1, "retry", TimeSpan.FromMinutes(1));
        Assert.Equal(seeded.Ids[0], Assert.Single(retry).Id);
    }

    [Fact]
    public async Task SeparateDatasources_NeverReuseEachOthersConnection()
    {
        await SeedAsync(1);
        var sourceAString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { ApplicationName = "adapter-source-a" }.ConnectionString;
        var sourceBString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { ApplicationName = "adapter-source-b" }.ConnectionString;
        await using var sourceA = NpgsqlDataSource.Create(sourceAString);
        await using var sourceB = NpgsqlDataSource.Create(sourceBString);
        await using var storeA = new CommandPoolOutboxStore(sourceA);
        await using var storeB = new CommandPoolOutboxStore(sourceB);
        using var first = await storeA.ClaimAsync(1, "a", TimeSpan.FromMinutes(1));
        using var second = await storeB.ClaimAsync(1, "b", TimeSpan.FromMinutes(1));
        await using var inspect = sourceA.CreateCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND application_name = 'adapter-source-b'");
        Assert.Equal(1L, await inspect.ExecuteScalarAsync());
    }

    [Fact]
    public async Task SingleConnectionDatasource_LeavesItsOnlyPoolSlotAvailableAfterClaim()
    {
        var seeded = await SeedAsync(1);
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 1, Timeout = 2 }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using var store = new CommandPoolOutboxStore(source);
        using var batch = await store.ClaimAsync(1, "owner", TimeSpan.FromMinutes(1));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using (var business = await source.OpenConnectionAsync(deadline.Token))
        {
            await using var query = new NpgsqlCommand("SELECT 1", business);
            Assert.Equal(1, await query.ExecuteScalarAsync(deadline.Token));
        }
        Assert.Equal(1, await store.CompleteAsync(seeded.Ids, "owner", deadline.Token));
    }

    [Fact]
    public async Task CancellationWhileQueryIsBlocked_DiscardsSlotAndLeavesDeliveryEligible()
    {
        var seeded = await SeedAsync(1);
        await using var source = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var store = new CommandPoolOutboxStore(source);
        await using (var blocker = await source.OpenConnectionAsync())
        await using (var transaction = await blocker.BeginTransactionAsync())
        {
            await using var tableLock = new NpgsqlCommand("LOCK TABLE outbox.outbox_messages IN ACCESS EXCLUSIVE MODE", blocker, transaction);
            await tableLock.ExecuteNonQueryAsync();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                using var unused = await store.ClaimAsync(1, "canceled-blocked", TimeSpan.FromMinutes(1), cancellation.Token);
            });
        }
        using var retry = await store.ClaimAsync(1, "retry", TimeSpan.FromMinutes(1));
        Assert.Equal(seeded.Ids[0], Assert.Single(retry).Id);
    }

    [Fact]
    public async Task Disposal_IsIdempotent_AndReturnsAllRetainedConnections()
    {
        await SeedAsync(1);
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 2 }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString);
        var store = new CommandPoolOutboxStore(source);
        using var batch = await store.ClaimAsync(1, "owner", TimeSpan.FromMinutes(1));
        await store.DisposeAsync();
        await store.DisposeAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var first = await source.OpenConnectionAsync(deadline.Token);
        await using var second = await source.OpenConnectionAsync(deadline.Token);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await store.RenewAsync("owner", TimeSpan.FromMinutes(1)));
    }
}

