using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Utils;
using Xunit;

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

    private async Task<NpgsqlDataSource> CreateDatabaseAsync(OutboxStorageLayout layout, bool migrate)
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
            if (migrate) await context.Database.MigrateAsync();
            else
            {
                await context.Database.EnsureCreatedAsync();
                await context.Database.ExecuteSqlRawAsync(OutboxSchema.PostCreateSql(layout));
            }
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO outbox.outbox_message_types (id, assembly_qualified_type_name) VALUES ({0}, {1})",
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
    private const string Catalog = """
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
        """;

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
                "SELECT count(*) FROM pg_constraint WHERE connamespace = 'outbox'::regnamespace AND contype = 'f'"));
            // Only the primary keys and the indexes this design names: no FK-convention index, no processed index.
            string[] expected = split
                ? ["IX_inbox_messages_processed", "IX_outbox_message_state_dead_letters", "IX_outbox_message_state_due",
                   "IX_outbox_message_state_fresh", "PK_inbox_messages", "PK_outbox_message_records", "PK_outbox_message_state",
                   "PK_outbox_message_types"]
                : ["IX_inbox_messages_processed", "IX_outbox_messages_dead_letters", "IX_outbox_messages_due", "IX_outbox_messages_fresh",
                   "PK_inbox_messages", "PK_outbox_message_types", "PK_outbox_messages"];
            Assert.Equal(expected, await ListAsync(db, "SELECT indexname::text FROM pg_indexes WHERE schemaname = 'outbox' ORDER BY indexname COLLATE \"C\""));
            // The fresh index: (id) with the lane predicate, on the churn table.
            Assert.Equal(
                $"CREATE INDEX \"{prefix}_fresh\" ON outbox.{churn} USING btree (id) WHERE ((processed_on_utc IS NULL) AND (failed_permanently_on_utc IS NULL) AND (next_retry_at IS NULL))",
                await ScalarAsync<string>(db, "SELECT indexdef FROM pg_indexes WHERE schemaname = 'outbox' AND indexname = $1", prefix + "_fresh"));
            // fillfactor=100 on every outbox message PK.
            foreach (var table in OutboxLayoutSql.For(layout).Tables)
                Assert.Equal(["fillfactor=100"], await ScalarAsync<string[]>(db,
                    "SELECT i.reloptions FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid WHERE x.indrelid = $1::regclass AND x.indisprimary",
                    "outbox." + table));
            // The churn table's storage parameters; records only vacuum_truncate.
            var options = (await ScalarAsync<string[]>(db, "SELECT reloptions FROM pg_class WHERE oid = $1::regclass", "outbox." + churn))
                .Select(o => o.Replace("=false", "=off", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
            Assert.Equal(OutboxSchema.ChurnStorageParameters.Select(p => $"{p.Name}={(p.Value is false ? "off" : p.Value)}").Order(StringComparer.Ordinal), options);
            if (split)
                Assert.Equal(["vacuum_truncate=false"], await ScalarAsync<string[]>(db,
                    "SELECT reloptions FROM pg_class WHERE oid = 'outbox.outbox_message_records'::regclass"));
            Assert.Equal(2L, await ScalarAsync<long>(db,
                "SELECT count(*) FROM pg_proc WHERE pronamespace = 'outbox'::regnamespace AND proname IN ('message_time', 'id_upper_bound')"));
        }
        // The migration set and EnsureCreated + PostCreateSql build the same schema.
        Assert.Equal(await ListAsync(migrated, Catalog), await ListAsync(created, Catalog));
    }

    [Fact]
    public async Task IdUpperBound_IsTheSmallestIdAtOrAfterTheCutoff_InSqlAndInline()
    {
        await using var db = await CreateDatabaseAsync(OutboxStorageLayout.SingleTable, migrate: true);
        var whole = new DateTimeOffset(2026, 11, 9, 12, 0, 0, 123, TimeSpan.Zero);
        var sub = whole.AddTicks(5_000); // 0.5 ms later
        async Task<bool> BelowAsync(Guid id, DateTimeOffset cutoff) =>
            await ScalarAsync<bool>(db, $"SELECT $1::uuid < outbox.id_upper_bound($2) AND outbox.id_upper_bound($2) = {OutboxSchema.IdUpperBoundSql("$2")}",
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
        Assert.Equal(whole.UtcDateTime, await ScalarAsync<DateTime>(db, "SELECT outbox.message_time(outbox.id_upper_bound($1))", whole));
    }

    /// <summary>6000 messages in id order, a third each processed, dead-lettered and pending, all older than now; then ANALYZE.</summary>
    private static async Task SeedAsync(NpgsqlDataSource db, OutboxStorageLayout layout)
    {
        var id = "(lpad(to_hex((extract(epoch FROM now()) * 1000)::bigint - 100000 + g), 12, '0') || substr(md5(g::text), 1, 20))::uuid";
        var records = layout == OutboxStorageLayout.Split ? "outbox_message_records" : "outbox_messages";
        await using (var command = db.CreateCommand($"""
            INSERT INTO outbox.{records} (id, type_id, content_format, content_encoding, content)
            SELECT {id}, {TestDataFactory.ProductAddedEventTypeId}, 1, 0, '\x7b7d'::bytea FROM generate_series(1, 6000) g
            """))
            await command.ExecuteNonQueryAsync();
        var state = layout == OutboxStorageLayout.Split ? "outbox_message_state" : "outbox_messages";
        if (layout == OutboxStorageLayout.Split)
            await using (var command = db.CreateCommand("INSERT INTO outbox.outbox_message_state (id) SELECT id FROM outbox.outbox_message_records"))
                await command.ExecuteNonQueryAsync();
        await using (var command = db.CreateCommand($"""
            UPDATE outbox.{state} s SET processed_on_utc = now() - interval '1 hour' FROM (SELECT id, row_number() OVER (ORDER BY id) n FROM outbox.{state}) o
            WHERE s.id = o.id AND o.n % 3 = 0;
            UPDATE outbox.{state} s SET failed_permanently_on_utc = now() - interval '1 hour', retry_count = 5 FROM (SELECT id, row_number() OVER (ORDER BY id) n FROM outbox.{state}) o
            WHERE s.id = o.id AND o.n % 3 = 1;
            """))
            await command.ExecuteNonQueryAsync();
        // VACUUM cannot run in the implicit transaction of a multi-statement command.
        foreach (var table in OutboxLayoutSql.For(layout).Tables)
            await using (var command = db.CreateCommand($"VACUUM ANALYZE outbox.{table}"))
                await command.ExecuteNonQueryAsync();
    }

    private static readonly Regex IdRange = new(@"Index Cond: \(\(id > .+\) AND \(id < .+\)\)", RegexOptions.CultureInvariant);

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Purges_ScanThePrimaryKeyByIdRange(OutboxStorageLayout layout)
    {
        await using var db = await CreateDatabaseAsync(layout, migrate: true);
        await SeedAsync(db, layout);
        var sql = OutboxLayoutSql.For(layout);
        var statements = new List<(string Sql, string Table)>
        {
            (sql.PurgeProcessed, sql.Tables[^1]), (sql.PurgeFailed, sql.Tables[^1]),
        };
        if (sql.PurgeHistory is { } history) statements.Add((history, "outbox_message_records"));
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
        using var store = new NpgsqlPooledOutboxStore(db) { Layout = layout };
        var state = OutboxLayoutSql.For(layout).Tables[^1];
        // Processed one hour ago: a cutoff 2 hours ago keeps them, now takes all 2000; batches of 7 walk the range once.
        var none = await store.PurgeAsync(DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddDays(-30), 7);
        Assert.Equal((0, 0), (none.Processed, none.Failed));
        var purged = await store.PurgeAsync(DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow.AddDays(-30), 7);
        Assert.Equal((2000, 2000), (purged.Processed, purged.Failed));
        Assert.Equal(2000L, await ScalarAsync<long>(db, $"SELECT count(*) FROM outbox.{state}"));
        foreach (var table in OutboxLayoutSql.For(layout).Tables)
            Assert.Equal(2000L, await ScalarAsync<long>(db, $"SELECT count(*) FROM outbox.{table} WHERE id IN (SELECT id FROM outbox.{state} WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL)"));
    }

    [Fact]
    public async Task DeleteState_DeletesTheStateRow_KeepsTheRecordAsHistory_UntilRetention()
    {
        await using var db = await CreateDatabaseAsync(OutboxStorageLayout.Split, migrate: true);
        var sql = OutboxLayoutSql.Split;
        var ids = Enumerable.Range(0, 3).Select(i => OutboxMessageIds.New(DateTimeOffset.UtcNow.AddMinutes(-10 + i))).ToArray();
        foreach (var id in ids)
            await using (var insert = db.CreateCommand(sql.Insert))
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = id });
                insert.Parameters.Add(new NpgsqlParameter { Value = TestDataFactory.ProductAddedEventTypeId });
                insert.Parameters.Add(new NpgsqlParameter { Value = (short)OutboxContentFormat.Json });
                insert.Parameters.Add(new NpgsqlParameter { Value = (short)OutboxContentEncoding.None });
                insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = DBNull.Value });
                insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = DBNull.Value });
                insert.Parameters.Add(new NpgsqlParameter { Value = "{}"u8.ToArray() });
                await insert.ExecuteNonQueryAsync();
            }
        using var store = new NpgsqlPooledOutboxStore(db) { Layout = OutboxStorageLayout.Split, Completion = OutboxCompletion.DeleteState };
        await using (var batch = await store.ReadBatchAsync(2))
            await batch.SaveAsync(ids[..2], default);
        Assert.Equal([ids[2]], await StateIdsAsync());
        Assert.Equal(3L, await ScalarAsync<long>(db, "SELECT count(*) FROM outbox.outbox_message_records"));
        // The completed messages are not claimed again.
        await using (var batch = await store.ReadBatchAsync(5))
            Assert.Equal([ids[2]], batch.Messages.Select(m => m.Id));
        Assert.Equal(OutboxMessageIds.GetTimestamp(ids[2]).UtcDateTime, (await store.GetBacklogAsync()).OldestPending);

        // History is kept until its id time passes the cutoff; the pending message's record stays.
        var early = await store.PurgeAsync(OutboxMessageIds.GetTimestamp(ids[0]).UtcDateTime, DateTime.UtcNow, DateTime.UtcNow.AddDays(-30), 1);
        Assert.Equal(0, early.Processed);
        var purged = await store.PurgeAsync(DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow.AddDays(-30), 1);
        Assert.Equal(2, purged.Processed);
        Assert.Equal(1L, await ScalarAsync<long>(db, "SELECT count(*) FROM outbox.outbox_message_records"));
        Assert.Equal([ids[2]], await StateIdsAsync());

        async Task<List<Guid>> StateIdsAsync()
        {
            var found = new List<Guid>();
            await using var command = db.CreateCommand("SELECT id FROM outbox.outbox_message_state");
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) found.Add(reader.GetGuid(0));
            return found;
        }
    }
}
