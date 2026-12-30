using Princz.Outbox.Test.TestUtils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;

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
            // Column tetris: 8-byte columns, then 4- and 2-byte ones (type_id 4 + two smallints 2 + 2 keep retry_count
            // 4-aligned), then the nullable uuid and the variable-length ones (uuid is char-aligned, so it adds no padding).
            var columns = await db.Database.SqlQueryRaw<string>(
                TestSchema.In("SELECT attname::text AS \"Value\" FROM pg_attribute WHERE attrelid = 'outbox.outbox_messages'::regclass AND attnum > 0 AND NOT attisdropped ORDER BY attnum"))
                .ToListAsync();
            Assert.Equal(["id", "processed_on_utc", "next_retry_at", "failed_permanently_on_utc", "type_id", "content_format", "content_encoding", "retry_count", "error", "correlation_id", "traceparent", "content", "metadata"], columns);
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
                Id = OutboxMessageIds.New(), TypeId = 42, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = content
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
            // The snapshot of the package has the default schema, so in a run with another one the model always differs from it.
            Assert.Equal(TestSchema.Current != "outbox", db.Database.HasPendingModelChanges());
            var indexes = await db.Database.SqlQueryRaw<string>(TestSchema.In("SELECT indexname AS \"Value\" FROM pg_indexes WHERE schemaname = 'outbox'")).ToListAsync();
            // Retention walks the primary key by id range (REVISION 6): no processed index.
            Assert.DoesNotContain("IX_outbox_messages_processed", indexes);
            Assert.Contains("IX_outbox_messages_dead_letters", indexes);
            Assert.Contains("IX_inbox_messages_processed", indexes);
            Assert.Contains("IX_outbox_messages_fresh", indexes);
            Assert.Contains("IX_outbox_messages_due", indexes);
            Assert.DoesNotContain("IX_outbox_messages_pending", indexes);
        }
        finally { await database.DisposeAsync(); }
    }

    // §6 test 10, Split: column order of both tables, every index on state with its predicate, no foreign key, no type_id
    // index, and the model matches the migration set. (The migrated and EnsureCreated catalogs are compared in
    // OutboxPhysicalSchemaTests.)
    [Fact]
    public async Task MigratedSplitDatabase_ColumnsIndexesAndModel()
    {
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        var name = "regression_split_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", administrator))
            await create.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<OutboxSplitDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString).Options;
            await using (var db = new OutboxSplitDbContext(options))
            {
                await db.Database.MigrateAsync();
                Assert.Equal(TestSchema.Current != "outbox", db.Database.HasPendingModelChanges());
                async Task<List<string>> ListAsync(string sql) => await db.Database.SqlQueryRaw<string>(sql).ToListAsync();
                string Columns(string table) =>
                    TestSchema.In($"SELECT attname::text AS \"Value\" FROM pg_attribute WHERE attrelid = 'outbox.{table}'::regclass AND attnum > 0 AND NOT attisdropped ORDER BY attnum");
                Assert.Equal(["id", "type_id", "content_format", "content_encoding", "correlation_id", "traceparent", "content", "metadata"],
                    await ListAsync(Columns("outbox_message_records")));
                Assert.Equal(["id", "processed_on_utc", "next_retry_at", "failed_permanently_on_utc", "retry_count", "error"],
                    await ListAsync(Columns("outbox_message_state")));
                Assert.Equal(
                [
                    TestSchema.In("CREATE INDEX \"IX_outbox_message_state_dead_letters\" ON outbox.outbox_message_state USING btree (failed_permanently_on_utc, id) WHERE (failed_permanently_on_utc IS NOT NULL)"),
                    TestSchema.In("CREATE INDEX \"IX_outbox_message_state_due\" ON outbox.outbox_message_state USING btree (next_retry_at, id) WHERE ((processed_on_utc IS NULL) AND (failed_permanently_on_utc IS NULL) AND (next_retry_at IS NOT NULL))"),
                    TestSchema.In("CREATE INDEX \"IX_outbox_message_state_fresh\" ON outbox.outbox_message_state USING btree (id) WHERE ((processed_on_utc IS NULL) AND (failed_permanently_on_utc IS NULL) AND (next_retry_at IS NULL))"),
                    TestSchema.In("CREATE UNIQUE INDEX \"PK_outbox_message_state\" ON outbox.outbox_message_state USING btree (id) WITH (fillfactor='100')"),
                ], await ListAsync(TestSchema.In("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE schemaname = 'outbox' AND tablename = 'outbox_message_state' ORDER BY indexname COLLATE \"C\"")));
                Assert.Equal(["PK_outbox_message_records"],
                    await ListAsync(TestSchema.In("SELECT indexname::text AS \"Value\" FROM pg_indexes WHERE schemaname = 'outbox' AND tablename = 'outbox_message_records'")));
                Assert.Empty(await ListAsync(TestSchema.In("SELECT conname::text AS \"Value\" FROM pg_constraint WHERE connamespace = 'outbox'::regnamespace AND contype = 'f'")));
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", administrator);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(131072)]
    public async Task PendingMessage_LargeIncompressiblePayload_RoundTrips(int size)
    {
        var content = new byte[size];
        new Random(457).NextBytes(content);
        var id = OutboxMessageIds.New();
        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = id, TypeId = 1, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = content
            });
            await db.SaveChangesAsync();
        }

        await using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(content, (await verify.OutboxMessages.SingleAsync(m => m.Id == id)).Content);
    }
}
