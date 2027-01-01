using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// REVISION 6: no foreign keys and no convention indexes, the Split fresh index on (id), id-range keyset retention without
/// processed indexes, the completion modes, churn-table storage parameters and PK fillfactor 100. Each layout gets a database
/// built by its migration set and one built by EnsureCreated + <see cref="OutboxSchema.PostCreateSql"/>; both must agree.
/// </summary>
public sealed class OutboxPhysicalSchemaTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    private readonly List<string> _created = new();

    public static TheoryData<OutboxStorageLayout> Layouts() => new() { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split };

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        foreach (var connectionString in _created)
        {
            await using var drop = new NpgsqlCommand(
                $"DROP DATABASE {new NpgsqlConnectionStringBuilder(connectionString).Database} WITH (FORCE)", administrator);
            await drop.ExecuteNonQueryAsync();
        }
    }

    // The last migration before the payload column compression one, per layout.
    private static string PreviousMigration(OutboxStorageLayout layout) =>
        layout == OutboxStorageLayout.Split ? "20261109204416_OutboxSplitPostCreate" : "20261109204415_OutboxPostCreate";

    private static string LastMigration(OutboxStorageLayout layout) =>
        layout == OutboxStorageLayout.Split ? "20261224000001_OutboxSplitPayloadCompression" : "20261224000000_OutboxPayloadCompression";

    private static string PayloadTable(OutboxStorageLayout layout) =>
        layout == OutboxStorageLayout.Split ? "outbox_message_records" : "outbox_messages";

    private async Task<NpgsqlDataSource> CreateDatabaseAsync(OutboxStorageLayout layout, bool migrate, string? migration = null)
    {
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        var name = "schema_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", administrator))
            await create.ExecuteNonQueryAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString;
        _created.Add(connectionString);
        await using (var context = OutboxContentColumnsTests.CreateContext(layout, connectionString))
        {
            if (migrate)
            {
                await context.GetService<IMigrator>().MigrateAsync(migration);
            }
            else
            {
                await context.Database.EnsureCreatedAsync();
                await context.Database.ExecuteSqlRawAsync(OutboxSchema.PostCreateSql(layout, schema: TestSchema.Current));
            }
            await context.Database.ExecuteSqlRawAsync(
                TestSchema.In("INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES ({0}, {1})"),
                TestDataFactory.ProductAddedEventTypeId, typeof(ProductAddedEvent).AssemblyQualifiedName!);
        }
        return NpgsqlDataSource.Create(connectionString);
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql, params object[] parameters)
    {
        await using var command = source.CreateCommand(sql);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<string>> ListAsync(NpgsqlDataSource source, string sql)
    {
        var rows = new List<string>();
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    // Everything the outbox schema defines: columns, constraints, indexes, storage parameters and functions.
    private static readonly string Catalog = TestSchema.In("""
        SELECT x FROM (
            SELECT 'col ' || a.attrelid::regclass || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod) || ' ' || a.attnotnull
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
            WHERE c.relnamespace = 'outbox'::regnamespace AND c.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped
            UNION ALL SELECT 'con ' || conrelid::regclass || ' ' || conname || ': ' || pg_get_constraintdef(oid)
            FROM pg_constraint WHERE connamespace = 'outbox'::regnamespace
            UNION ALL SELECT 'idx ' || indexname || ': ' || indexdef FROM pg_indexes WHERE schemaname = 'outbox'
            UNION ALL SELECT 'rel ' || relname || ': ' || array_to_string(reloptions, ',')
            FROM pg_class WHERE relnamespace = 'outbox'::regnamespace AND reloptions IS NOT NULL
            UNION ALL SELECT 'fn ' || proname FROM pg_proc WHERE pronamespace = 'outbox'::regnamespace
        ) s(x) WHERE x NOT LIKE '%__EFMigrationsHistory%' ORDER BY x
        """);

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Schema_HasNoForeignKeys_OnlyTheNamedIndexes_TheFreshIndexOnId_StorageParameters_AndFillfactor100(OutboxStorageLayout layout)
    {
        await using var migrated = await CreateDatabaseAsync(layout, migrate: true);
        await using var created = await CreateDatabaseAsync(layout, migrate: false);
        var split = layout == OutboxStorageLayout.Split;
        var churn = split ? "outbox_message_state" : "outbox_messages";
        var prefix = split ? "IX_outbox_message_state" : "IX_outbox_messages";

        foreach (var db in new[] { migrated, created })
        {
            // No foreign keys at all in the outbox schema.
            Assert.Equal(0L, await ScalarAsync<long>(db,
                TestSchema.In("SELECT count(*) FROM pg_constraint WHERE connamespace = 'outbox'::regnamespace AND contype = 'f'")));
            // Only the primary keys and the indexes this design names: no FK-convention index, no processed index.
            string[] expected = split
                ? ["IX_inbox_messages_processed", "IX_outbox_message_state_dead_letters", "IX_outbox_message_state_due",
                   "IX_outbox_message_state_fresh", "IX_scheduled_messages_due", "PK_inbox_messages", "PK_outbox_message_records", "PK_outbox_message_state",
                   "PK_outbox_message_types", "PK_scheduled_messages"]
                : ["IX_inbox_messages_processed", "IX_outbox_messages_dead_letters", "IX_outbox_messages_due", "IX_outbox_messages_fresh",
                   "IX_scheduled_messages_due", "PK_inbox_messages", "PK_outbox_message_types", "PK_outbox_messages", "PK_scheduled_messages"];
            Assert.Equal(expected, await ListAsync(db, TestSchema.In("SELECT indexname::text FROM pg_indexes WHERE schemaname = 'outbox' " +
                "AND tablename <> '__EFMigrationsHistory' ORDER BY indexname COLLATE \"C\"")));
            // The fresh index: (id) with the lane predicate, on the churn table.
            Assert.Equal(
                TestSchema.In($"CREATE INDEX \"{prefix}_fresh\" ON outbox.{churn} USING btree (id) WHERE ((processed_on_utc IS NULL) AND (failed_permanently_on_utc IS NULL) AND (next_retry_at IS NULL))"),
                await ScalarAsync<string>(db, TestSchema.In("SELECT indexdef FROM pg_indexes WHERE schemaname = 'outbox' AND indexname = $1"), prefix + "_fresh"));
            // fillfactor=100 on every outbox message PK.
            foreach (var table in OutboxLayoutSql.For(layout, TestSchema.Current).Tables)
            {
                Assert.Equal(["fillfactor=100"], await ScalarAsync<string[]>(db,
                    "SELECT i.reloptions FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid WHERE x.indrelid = $1::regclass AND x.indisprimary",
                    TestSchema.In("outbox.") + table));
            }
            // The churn table's storage parameters; records only vacuum_truncate.
            var options = (await ScalarAsync<string[]>(db, "SELECT reloptions FROM pg_class WHERE oid = $1::regclass", TestSchema.In("outbox.") + churn))
                .Select(o => o.Replace("=false", "=off", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
            Assert.Equal(OutboxSchema.ChurnStorageParameters.Select(p => $"{p.Name}={(p.Value is false ? "off" : p.Value)}").Order(StringComparer.Ordinal), options);
            if (split)
            {
                Assert.Equal(["vacuum_truncate=false"], await ScalarAsync<string[]>(db,
                    TestSchema.In("SELECT reloptions FROM pg_class WHERE oid = 'outbox.outbox_message_records'::regclass")));
            }

            Assert.Equal(2L, await ScalarAsync<long>(db,
                TestSchema.In("SELECT count(*) FROM pg_proc WHERE pronamespace = 'outbox'::regnamespace AND proname IN ('message_time', 'id_upper_bound')")));
            Assert.Equal('l', await AttCompressionAsync(db, layout));
        }
        // The migration set and EnsureCreated + PostCreateSql build the same schema.
        Assert.Equal(await ListAsync(migrated, Catalog), await ListAsync(created, Catalog));
    }

    // ------------------------------------------------------------------ payload column compression (lz4)

    /// <summary>An 8 KB JSON payload: compressible and above the ~2 KB TOAST threshold, so PostgreSQL compresses it.</summary>
    private static readonly byte[] Json8K = System.Text.Encoding.UTF8.GetBytes(
        "[" + string.Join(",", Enumerable.Range(0, 170).Select(static i => $"{{\"sku\":\"SKU-{i:D6}\",\"name\":\"Product {i}\",\"price\":{i}.99}}")) + "]");

    /// <summary>
    /// A database as an earlier version left it: migrated up to the migration before the compression one, with the payload
    /// column on the server default. The earlier migrations run <see cref="OutboxSchema.PostCreateSql"/>, which now sets lz4
    /// itself, so the column is put back here.
    /// </summary>
    private async Task<NpgsqlDataSource> CreateEarlierDatabaseAsync(OutboxStorageLayout layout)
    {
        var db = await CreateDatabaseAsync(layout, migrate: true, PreviousMigration(layout));
        await using (var reset = db.CreateCommand(TestSchema.In($"ALTER TABLE outbox.{PayloadTable(layout)} ALTER COLUMN content SET COMPRESSION DEFAULT")))
            await reset.ExecuteNonQueryAsync();
        return db;
    }

    private string ConnectionStringOf(NpgsqlDataSource db) =>
        _created.Single(c => new NpgsqlConnectionStringBuilder(c).Database == new NpgsqlConnectionStringBuilder(db.ConnectionString).Database);

    private async Task MigrateAsync(NpgsqlDataSource db, OutboxStorageLayout layout)
    {
        await using var context = OutboxContentColumnsTests.CreateContext(layout, ConnectionStringOf(db));
        await context.Database.MigrateAsync();
    }

    private static Task<char> AttCompressionAsync(NpgsqlDataSource db, OutboxStorageLayout layout) =>
        ScalarAsync<char>(db, "SELECT attcompression FROM pg_attribute WHERE attrelid = $1::regclass AND attname = 'content'",
            TestSchema.In("outbox.") + PayloadTable(layout));

    /// <summary>Writes only the payload row (the tables have no foreign keys); enough to see how its content is stored.</summary>
    private static async Task<Guid> InsertPayloadAsync(NpgsqlDataSource db, OutboxStorageLayout layout, byte[] content)
    {
        var id = OutboxMessageIds.New();
        await using var command = db.CreateCommand(TestSchema.In($"INSERT INTO outbox.{PayloadTable(layout)} (id, type_id, content_format, content_encoding, content) ") +
            $"VALUES ($1, {TestDataFactory.ProductAddedEventTypeId}, 1, 0, $2)");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = content });
        await command.ExecuteNonQueryAsync();
        return id;
    }

    /// <summary>The stored row reads back as <paramref name="content"/>, kept with <paramref name="compression"/> (null: not compressed).</summary>
    private static async Task AssertStoredAsync(NpgsqlDataSource db, OutboxStorageLayout layout, Guid id, byte[] content, string? compression)
    {
        await using var command = db.CreateCommand(TestSchema.In($"SELECT content, pg_column_compression(content) FROM outbox.{PayloadTable(layout)} WHERE id = $1"));
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(content, (byte[])reader[0]);
        Assert.Equal(compression, reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static async Task<long> RecordedAsync(NpgsqlDataSource db, string migration) =>
        await ScalarAsync<long>(db, $"SELECT count(*) FROM {TestSchema.History} WHERE \"MigrationId\" = $1", migration);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> LockTimeoutAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SHOW lock_timeout", connection);
        return (string)(await command.ExecuteScalarAsync())!; // ! SHOW always returns one row
    }

    /// <summary>An open transaction that has read the payload table holds ACCESS SHARE on it until it ends.</summary>
    private static async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> HoldAsync(NpgsqlDataSource db,
        OutboxStorageLayout layout, string lockSql = "")
    {
        var connection = await db.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, lockSql.Length > 0 ? lockSql : TestSchema.In($"SELECT count(*) FROM outbox.{PayloadTable(layout)}"), transaction);
        return (connection, transaction);
    }

    private static PostgresException PostgresErrorOf(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            if (x is PostgresException p) return p;
        throw new Xunit.Sdk.XunitException($"No PostgresException in {e}");
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Upgrade_PutsThePayloadColumnOnLz4_OldRowsReadBackUnchanged_AndNewLargeRowsUseLz4(OutboxStorageLayout layout)
    {
        await using var db = await CreateEarlierDatabaseAsync(layout);
        Assert.NotEqual('l', await AttCompressionAsync(db, layout));
        var small = "{\"sku\":\"SKU-1\"}"u8.ToArray();
        var oldLarge = await InsertPayloadAsync(db, layout, Json8K);
        var oldSmall = await InsertPayloadAsync(db, layout, small);
        Assert.True(Json8K.Length > 8000);
        await AssertStoredAsync(db, layout, oldLarge, Json8K, "pglz");

        await MigrateAsync(db, layout);

        Assert.Equal('l', await AttCompressionAsync(db, layout));
        Assert.Equal(1L, await RecordedAsync(db, LastMigration(layout)));
        // Rows written before keep their pglz bytes; a row below the TOAST threshold is not compressed at all.
        await AssertStoredAsync(db, layout, oldLarge, Json8K, "pglz");
        await AssertStoredAsync(db, layout, oldSmall, small, null);
        var fresh = await InsertPayloadAsync(db, layout, Json8K);
        await AssertStoredAsync(db, layout, fresh, Json8K, "lz4");
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Upgrade_BlockedByAnOpenTransaction_FailsWithinSeconds_IsNotRecorded_AndALaterRunSucceeds(OutboxStorageLayout layout)
    {
        await using var db = await CreateEarlierDatabaseAsync(layout);
        var (holder, transaction) = await HoldAsync(db, layout);
        await using (holder)
        {
            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => MigrateAsync(db, layout));
            watch.Stop();
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, PostgresErrorOf(error).SqlState);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(15));
            Assert.Equal(0L, await RecordedAsync(db, LastMigration(layout)));
            Assert.Equal(1L, await RecordedAsync(db, PreviousMigration(layout)));
            Assert.NotEqual('l', await AttCompressionAsync(db, layout));
            await transaction.RollbackAsync();
        }

        await MigrateAsync(db, layout);
        Assert.Equal('l', await AttCompressionAsync(db, layout));
        Assert.Equal(1L, await RecordedAsync(db, LastMigration(layout)));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PayloadCompressionSql_Blocked_FailsAfterItsLockTimeout_AndLeavesTheSessionLockTimeoutAsItWas(OutboxStorageLayout layout)
    {
        await using var db = await CreateEarlierDatabaseAsync(layout);
        await using var runner = await db.OpenConnectionAsync();
        await ExecuteAsync(runner, "SET lock_timeout = '42s'");
        var (holder, transaction) = await HoldAsync(db, layout);
        await using (holder)
        {
            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(runner, OutboxSchema.PayloadCompressionSql(layout, schema: TestSchema.Current)));
            watch.Stop();
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(15));
            Assert.Equal("42s", await LockTimeoutAsync(runner));
            await transaction.RollbackAsync();
        }

        // Inside a transaction, as in a migration: the statements after it see the caller's lock_timeout again.
        await using (var migration = await runner.BeginTransactionAsync())
        {
            await ExecuteAsync(runner, OutboxSchema.PayloadCompressionSql(layout, schema: TestSchema.Current), migration);
            Assert.Equal("42s", await LockTimeoutAsync(runner));
            await migration.CommitAsync();
        }
        Assert.Equal('l', await AttCompressionAsync(db, layout));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PayloadCompressionSql_Blocked_KeepsAShorterLockTimeoutOfTheCaller(OutboxStorageLayout layout)
    {
        await using var db = await CreateEarlierDatabaseAsync(layout);
        await using var runner = await db.OpenConnectionAsync();
        await ExecuteAsync(runner, "SET lock_timeout = '500ms'");
        var (holder, transaction) = await HoldAsync(db, layout);
        await using (holder)
        {
            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(runner, OutboxSchema.PayloadCompressionSql(layout, schema: TestSchema.Current)));
            watch.Stop();
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(0.4), TimeSpan.FromSeconds(2.5));
            Assert.Equal("500ms", await LockTimeoutAsync(runner));
            await transaction.RollbackAsync();
        }
    }

    /// <summary>A partitioned database at the previous migration, every payload partition on the server default.</summary>
    private async Task<NpgsqlDataSource> CreateEarlierPartitionedDatabaseAsync(OutboxStorageLayout layout)
    {
        var db = await CreateEarlierDatabaseAsync(layout);
        await using (var enable = db.CreateCommand(OutboxPartitioning.EnableSql(layout, TimeSpan.FromDays(1), 3, schema: TestSchema.Current)))
            await enable.ExecuteNonQueryAsync();
        return db;
    }

    // In the order the snippet visits them: the same query without ORDER BY.
    private static Task<List<string>> PartitionsAsync(NpgsqlDataSource db, OutboxStorageLayout layout) =>
        ListAsync(db, TestSchema.In($"SELECT inhrelid::regclass::text FROM pg_catalog.pg_inherits WHERE inhparent = 'outbox.{PayloadTable(layout)}'::regclass"));

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PayloadCompressionSql_OnAPartitionedTable_HasOneLockLimitForAllPartitions(OutboxStorageLayout layout)
    {
        await using var db = await CreateEarlierPartitionedDatabaseAsync(layout);
        var partitions = await PartitionsAsync(db, layout);
        // Readers of single partitions (as the partition guard does) leave the parent free; each wait alone is under 5 s.
        var (first, firstTransaction) = await HoldAsync(db, layout, $"SELECT count(*) FROM {partitions[0]}");
        var (second, secondTransaction) = await HoldAsync(db, layout, $"SELECT count(*) FROM {partitions[1]}");
        await using (first)
        await using (second)
        {
            var releases = Task.WhenAll(
                Task.Delay(TimeSpan.FromSeconds(4)).ContinueWith(_ => firstTransaction.RollbackAsync()).Unwrap(),
                Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ => secondTransaction.RollbackAsync()).Unwrap());
            await using var runner = await db.OpenConnectionAsync();
            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(runner, OutboxSchema.PayloadCompressionSql(layout, schema: TestSchema.Current)));
            watch.Stop();
            await releases;
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(7));
        }
        Assert.NotEqual('l', await AttCompressionAsync(db, layout));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Downgrade_Blocked_FailsWithinSeconds_AndDownThenUpRestoresLz4(OutboxStorageLayout layout)
    {
        await using var db = await CreateEarlierPartitionedDatabaseAsync(layout);
        await MigrateAsync(db, layout);
        var (holder, transaction) = await HoldAsync(db, layout);
        await using (holder)
        {
            await using var context = OutboxContentColumnsTests.CreateContext(layout, ConnectionStringOf(db));
            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => context.GetService<IMigrator>().MigrateAsync(PreviousMigration(layout)));
            watch.Stop();
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, PostgresErrorOf(error).SqlState);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(15));
            Assert.Equal(1L, await RecordedAsync(db, LastMigration(layout)));
            await transaction.RollbackAsync();
        }
        const string NotDefault = "SELECT count(*) FROM pg_attribute WHERE attname = 'content' AND attcompression <> '' AND attrelid IN " +
            "(SELECT $1::regclass UNION ALL SELECT inhrelid FROM pg_inherits WHERE inhparent = $1::regclass)";
        var table = TestSchema.In("outbox.") + PayloadTable(layout);

        await using (var context = OutboxContentColumnsTests.CreateContext(layout, ConnectionStringOf(db)))
            await context.GetService<IMigrator>().MigrateAsync(PreviousMigration(layout));
        Assert.Equal(0L, await ScalarAsync<long>(db, NotDefault, table));
        Assert.Equal(0L, await RecordedAsync(db, LastMigration(layout)));

        await MigrateAsync(db, layout);
        Assert.Equal('l', await AttCompressionAsync(db, layout));
        Assert.Equal(0L, await ScalarAsync<long>(db, NotDefault.Replace("<> ''", "<> 'l'"), table));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task PayloadCompressionSql_OnAColumnAlreadyOnLz4_TakesNoLock(OutboxStorageLayout layout)
    {
        await using var db = await CreateDatabaseAsync(layout, migrate: true);
        var (holder, transaction) = await HoldAsync(db, layout, TestSchema.In($"LOCK TABLE outbox.{PayloadTable(layout)} IN ACCESS EXCLUSIVE MODE"));
        await using (holder)
        {
            await using var runner = await db.OpenConnectionAsync();
            // Any lock request on the table would wait behind the holder; this fails it fast instead of after 5 s.
            await ExecuteAsync(runner, "SET statement_timeout = '2s'");
            await ExecuteAsync(runner, OutboxSchema.PayloadCompressionSql(layout, schema: TestSchema.Current));
            await transaction.RollbackAsync();
        }
    }

    public static TheoryData<OutboxStorageLayout, bool> LayoutsAndParentOnLz4() => new()
    {
        { OutboxStorageLayout.SingleTable, false }, { OutboxStorageLayout.SingleTable, true },
        { OutboxStorageLayout.Split, false }, { OutboxStorageLayout.Split, true },
    };

    // parentOnLz4: the parent alone on lz4, as the ALTER that options.md documented before left a partitioned database.
    [Theory]
    [MemberData(nameof(LayoutsAndParentOnLz4))]
    public async Task Upgrade_OfAPartitionedDatabase_PutsTheExistingAndLaterPartitionsOnLz4(OutboxStorageLayout layout, bool parentOnLz4)
    {
        await using var db = await CreateEarlierPartitionedDatabaseAsync(layout);
        var parent = TestSchema.In("outbox.") + PayloadTable(layout);
        if (parentOnLz4)
        {
            await using var alter = db.CreateCommand($"ALTER TABLE {parent} ALTER COLUMN content SET COMPRESSION lz4");
            await alter.ExecuteNonQueryAsync();
        }
        const string Partitions = "SELECT count(*) FROM pg_inherits i JOIN pg_attribute a ON a.attrelid = i.inhrelid AND a.attname = 'content' " +
            "WHERE i.inhparent = $1::regclass";
        var count = await ScalarAsync<long>(db, Partitions, parent);
        Assert.True(count >= 4);
        Assert.Equal(0L, await ScalarAsync<long>(db, Partitions + " AND a.attcompression = 'l'", parent));

        await MigrateAsync(db, layout);

        Assert.Equal('l', await AttCompressionAsync(db, layout));
        Assert.Equal(count, await ScalarAsync<long>(db, Partitions + " AND a.attcompression = 'l'", parent));
        // Partition maintenance creates later partitions LIKE the parent, so they get lz4 too.
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, $"LOCK TABLE ONLY {parent} IN SHARE UPDATE EXCLUSIVE MODE", transaction);
            await using var create = new NpgsqlCommand(
                TestSchema.In($"SELECT outbox.create_partitions('{parent}'::regclass, interval '1 day', now() + interval '5 days', 3)"), connection, transaction);
            Assert.True((int)(await create.ExecuteScalarAsync())! > 0); // ! the function returns the number it made
            await transaction.CommitAsync();
        }
        var later = await ScalarAsync<long>(db, Partitions, parent);
        Assert.True(later > count);
        Assert.Equal(later, await ScalarAsync<long>(db, Partitions + " AND a.attcompression = 'l'", parent));
        var fresh = await InsertPayloadAsync(db, layout, Json8K);
        await AssertStoredAsync(db, layout, fresh, Json8K, "lz4");
    }

    [Fact]
    public async Task IdUpperBound_IsTheSmallestIdAtOrAfterTheCutoff_InSqlAndInline()
    {
        await using var db = await CreateDatabaseAsync(OutboxStorageLayout.SingleTable, migrate: true);
        var whole = new DateTimeOffset(2026, 11, 9, 12, 0, 0, 123, TimeSpan.Zero);
        var sub = whole.AddTicks(5_000); // 0.5 ms later
        async Task<bool> BelowAsync(Guid id, DateTimeOffset cutoff) =>
            await ScalarAsync<bool>(db, TestSchema.In($"SELECT $1::uuid < outbox.id_upper_bound($2) AND outbox.id_upper_bound($2) = {OutboxSchema.IdUpperBoundSql("$2")}"),
                id, cutoff);
        foreach (var _ in Enumerable.Range(0, 20))
        {
            Assert.True(await BelowAsync(OutboxMessageIds.New(whole.AddMilliseconds(-1)), whole));
            Assert.False(await BelowAsync(OutboxMessageIds.New(whole), whole));
            Assert.True(await BelowAsync(Guid.CreateVersion7(whole.AddMilliseconds(-1)), whole));
            Assert.False(await BelowAsync(Guid.CreateVersion7(whole), whole));
            // A sub-millisecond cutoff rounds up: an id of the millisecond it falls in is earlier, the next one is not.
            Assert.True(await BelowAsync(OutboxMessageIds.New(whole), sub));
            Assert.False(await BelowAsync(OutboxMessageIds.New(whole.AddMilliseconds(1)), sub));
        }
        Assert.Equal(whole.UtcDateTime, await ScalarAsync<DateTime>(db, TestSchema.In("SELECT outbox.message_time(outbox.id_upper_bound($1))"), whole));
    }

    /// <summary>6000 messages in id order, a third each processed, dead-lettered and pending, all older than now; then ANALYZE.</summary>
    private static async Task SeedAsync(NpgsqlDataSource db, OutboxStorageLayout layout)
    {
        var id = "(lpad(to_hex((extract(epoch FROM now()) * 1000)::bigint - 100000 + g), 12, '0') || substr(md5(g::text), 1, 20))::uuid";
        var records = layout == OutboxStorageLayout.Split ? "outbox_message_records" : "outbox_messages";
        await using (var command = db.CreateCommand(TestSchema.In($"""
            INSERT INTO outbox.{records} (id, type_id, content_format, content_encoding, content)
            SELECT {id}, {TestDataFactory.ProductAddedEventTypeId}, 1, 0, '\x7b7d'::bytea FROM generate_series(1, 6000) g
            """)))
        {
            await command.ExecuteNonQueryAsync();
        }

        var state = layout == OutboxStorageLayout.Split ? "outbox_message_state" : "outbox_messages";
        if (layout == OutboxStorageLayout.Split)
        {
            await using (var command = db.CreateCommand(TestSchema.In("INSERT INTO outbox.outbox_message_state (id) SELECT id FROM outbox.outbox_message_records")))
                await command.ExecuteNonQueryAsync();
        }

        await using (var command = db.CreateCommand(TestSchema.In($"""
            UPDATE outbox.{state} s SET processed_on_utc = now() - interval '1 hour' FROM (SELECT id, row_number() OVER (ORDER BY id) n FROM outbox.{state}) o
            WHERE s.id = o.id AND o.n % 3 = 0;
            UPDATE outbox.{state} s SET failed_permanently_on_utc = now() - interval '1 hour', retry_count = 5 FROM (SELECT id, row_number() OVER (ORDER BY id) n FROM outbox.{state}) o
            WHERE s.id = o.id AND o.n % 3 = 1;
            """)))
        {
            await command.ExecuteNonQueryAsync();
        }
        // VACUUM cannot run in the implicit transaction of a multi-statement command.
        foreach (var table in OutboxLayoutSql.For(layout, TestSchema.Current).Tables)
        {
            await using (var command = db.CreateCommand(TestSchema.In($"VACUUM ANALYZE outbox.{table}")))
                await command.ExecuteNonQueryAsync();
        }
    }

    private static readonly Regex IdRange = new(@"Index Cond: \(\(id > .+\) AND \(id < .+\)\)", RegexOptions.CultureInvariant);

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Purges_ScanThePrimaryKeyByIdRange(OutboxStorageLayout layout)
    {
        await using var db = await CreateDatabaseAsync(layout, migrate: true);
        await SeedAsync(db, layout);
        var sql = OutboxLayoutSql.For(layout, TestSchema.Current);
        var statements = new List<(string Sql, string Table)>
        {
            (sql.PurgeProcessed, sql.Tables[^1]), (sql.PurgeFailed, sql.Tables[^1]),
        };
        foreach (var (statement, table) in statements)
        {
            await using var connection = await db.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand("EXPLAIN (COSTS OFF) " + statement, connection, transaction)
            {
                Parameters =
                {
                    new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz, TypedValue = DateTime.UtcNow },
                    new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer, TypedValue = 100 },
                    new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, TypedValue = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff") },
                    new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, TypedValue = Guid.Empty },
                },
            };
            var plan = string.Join("\n", await ReadLinesAsync(command));
            Assert.Contains($"Index Scan using \"PK_{table}\" on {table}", plan, StringComparison.Ordinal);
            Assert.Matches(IdRange, plan);
        }
    }

    private static async Task<List<string>> ReadLinesAsync(NpgsqlCommand command)
    {
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        return lines;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Purge_WalksTheKeysetInSmallBatches_KeepingPendingAndYoungRows(OutboxStorageLayout layout)
    {
        await using var db = await CreateDatabaseAsync(layout, migrate: true);
        await SeedAsync(db, layout);
        using var store = new NpgsqlPooledOutboxStore(db) { Schema = TestSchema.Current, Layout = layout };
        var state = OutboxLayoutSql.For(layout, TestSchema.Current).Tables[^1];
        // Processed one hour ago: a cutoff 2 hours ago keeps them, now takes all 2000; batches of 7 walk the range once.
        var none = await store.PurgeAsync(DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddDays(-30), 7);
        Assert.Equal((0, 0), (none.Processed, none.Failed));
        var purged = await store.PurgeAsync(DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow.AddDays(-30), 7);
        Assert.Equal((2000, 2000), (purged.Processed, purged.Failed));
        Assert.Equal(2000L, await ScalarAsync<long>(db, TestSchema.In($"SELECT count(*) FROM outbox.{state}")));
        foreach (var table in OutboxLayoutSql.For(layout, TestSchema.Current).Tables)
            Assert.Equal(2000L, await ScalarAsync<long>(db, TestSchema.In($"SELECT count(*) FROM outbox.{table} WHERE id IN (SELECT id FROM outbox.{state} WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL)")));
    }
}
