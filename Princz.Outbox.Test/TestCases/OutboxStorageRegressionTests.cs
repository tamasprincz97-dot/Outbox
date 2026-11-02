using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxStorageRegressionTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    [Fact]
    public async Task UpgradeFromPreviousSchema_PreservesPendingRowsAndAcceptsLargeNewMessages()
    {
        var database = new TestDbInDocker();
        await database.InitializeAsync();
        try
        {
            var options = new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(database.ConnectionString).Options;
            await using var db = new OutboxDbContext(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20260603000000_AddLeaseColumnsAndInboxTable");
            await db.Database.ExecuteSqlRawAsync("INSERT INTO outbox.outbox_message_types (assembly_qualified_type_name) VALUES ('upgrade')");
            var existingId = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO outbox.outbox_messages (id, type_id, occurred_on_utc, content) VALUES ({existingId}, {1}, {DateTime.UtcNow}, {new byte[] { 4, 5, 6 }})");
            await migrator.MigrateAsync();
            Assert.Equal(new byte[] { 4, 5, 6 }, (await db.OutboxMessages.SingleAsync(m => m.Id == existingId)).Content);
            db.OutboxMessageTypes.Add(new OutboxMessageEntityType { Id = 42, AssemblyQualifiedTypeName = "explicit-after-upgrade" });
            await db.SaveChangesAsync();
            var content = new byte[131072];
            new Random(457).NextBytes(content);
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = Guid.NewGuid(), TypeId = 42, OccurredOnUtc = DateTime.UtcNow, Content = content
            });
            await db.SaveChangesAsync();
            Assert.Equal(2, await db.OutboxMessages.CountAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }
        finally { await database.DisposeAsync(); }
    }

    [Fact]
    public async Task MigratedDatabase_AcceptsExplicitTypeIdAndLargePayload()
    {
        var database = new TestDbInDocker();
        await database.InitializeAsync();
        try
        {
            var options = new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(database.ConnectionString).Options;
            await using var db = new OutboxDbContext(options);
            await db.Database.MigrateAsync();
            db.OutboxMessageTypes.Add(new OutboxMessageEntityType { Id = 42, AssemblyQualifiedTypeName = "migration-regression" });
            await db.SaveChangesAsync();
            var content = new byte[8192];
            new Random(457).NextBytes(content);
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = Guid.NewGuid(), TypeId = 42, OccurredOnUtc = DateTime.UtcNow, Content = content
            });
            await db.SaveChangesAsync();
            Assert.Equal(content, (await db.OutboxMessages.SingleAsync()).Content);
        }
        finally { await database.DisposeAsync(); }
    }

    [Fact]
    public async Task MigratedDatabase_MatchesTheModelAndIndexesRetentionColumns()
    {
        var database = new TestDbInDocker();
        await database.InitializeAsync();
        try
        {
            var options = new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(database.ConnectionString).Options;
            await using var db = new OutboxDbContext(options);
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());
            var indexes = await db.Database.SqlQueryRaw<string>("SELECT indexname AS \"Value\" FROM pg_indexes WHERE schemaname = 'outbox'").ToListAsync();
            Assert.Contains("IX_outbox_messages_processed", indexes);
            Assert.Contains("IX_outbox_messages_dead_letters", indexes);
            Assert.Contains("IX_inbox_messages_processed", indexes);
        }
        finally { await database.DisposeAsync(); }
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(131072)]
    public async Task PendingMessage_LargeIncompressiblePayload_RoundTrips(int size)
    {
        var content = new byte[size];
        new Random(457).NextBytes(content);
        var id = Guid.NewGuid();
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = id, TypeId = 1, OccurredOnUtc = DateTime.UtcNow, Content = content
            });
            await db.SaveChangesAsync();
        }

        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(content, (await verify.OutboxMessages.SingleAsync(m => m.Id == id)).Content);
    }

    [Fact]
    public async Task LegacyReader_DifferentDataSources_NeverReturnsAnotherDatabaseRows()
    {
        var other = new TestDbInDockerFixture();
        await other.InitializeAsync();
        OutboxDbMethods.DrainPool();
        try
        {
            await using (var db = TestDbContextFactory.CreateDbContext())
            {
                await db.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages");
                db.OutboxMessages.Add(new OutboxMessageEntity
                {
                    Id = Guid.NewGuid(), TypeId = 1, OccurredOnUtc = DateTime.UtcNow, Content = [1, 2, 3]
                });
                await db.SaveChangesAsync();
            }

            await using var sourceA = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
            await using var sourceB = NpgsqlDataSource.Create(other.TestDbInDocker.TestDbContextFactory.ConnectionString);
            using (var first = await OutboxDbMethods.QueryUnprocessedOutboxMessages(sourceA, 10, CancellationToken.None))
            {
                foreach (var message in first.GetArrayWithActualContent()) message.Dispose();
                Assert.Equal(1, first.ActualCount);
            }
            using var second = await OutboxDbMethods.QueryUnprocessedOutboxMessages(sourceB, 10, CancellationToken.None);
            foreach (var message in second.GetArrayWithActualContent()) message.Dispose();
            Assert.Equal(0, second.ActualCount);
        }
        finally
        {
            OutboxDbMethods.DrainPool();
            await other.DisposeAsync();
        }
    }
}
