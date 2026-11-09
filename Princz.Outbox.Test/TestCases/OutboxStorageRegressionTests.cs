using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Princz.Outbox.Outbox.Database;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxStorageRegressionTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    [Fact]
    public async Task MigratedDatabase_OrdersColumnsWithoutAlignmentPadding()
    {
        var database = new TestDbInDocker();
        await database.InitializeAsync();
        try
        {
            var options = new DbContextOptionsBuilder<OutboxDbContext>().UseNpgsql(database.ConnectionString).Options;
            await using var db = new OutboxDbContext(options);
            await db.Database.MigrateAsync();
            // Column tetris: 8-byte columns, then 4-byte ones, then variable-length ones.
            var columns = await db.Database.SqlQueryRaw<string>(
                "SELECT attname::text AS \"Value\" FROM pg_attribute WHERE attrelid = 'outbox.outbox_messages'::regclass AND attnum > 0 AND NOT attisdropped ORDER BY attnum")
                .ToListAsync();
            Assert.Equal(["id", "occurred_on_utc", "processed_on_utc", "next_retry_at", "failed_permanently_on_utc", "type_id", "retry_count", "error", "content"], columns);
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
            Assert.Contains("IX_outbox_messages_fresh", indexes);
            Assert.Contains("IX_outbox_messages_due", indexes);
            Assert.DoesNotContain("IX_outbox_messages_pending", indexes);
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
}
