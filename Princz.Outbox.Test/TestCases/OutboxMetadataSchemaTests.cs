using Princz.Outbox.Test.TestUtils;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="OutboxSchema.MetadataColumnSql"/> and the migrations that run it, on databases of the version before: it reaches
/// every partition, also a detached one, or it fails within its limit with nothing changed.
/// </summary>
public sealed class OutboxMetadataSchemaTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    private readonly List<string> _created = [];

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        foreach (var connectionString in _created)
            await ExecuteAsync(administrator, $"DROP DATABASE {new NpgsqlConnectionStringBuilder(connectionString).Database} WITH (FORCE)");
    }

    private static string Table(OutboxStorageLayout layout) =>
        layout == OutboxStorageLayout.Split ? "outbox_message_records" : "outbox_messages";

    private static string Before(OutboxStorageLayout layout) =>
        layout == OutboxStorageLayout.Split ? "20261224000001_OutboxSplitPayloadCompression" : "20261224000000_OutboxPayloadCompression";

    /// <summary>A database of the version before the column, with one waiting message.</summary>
    private async Task<(NpgsqlDataSource Source, string ConnectionString)> CreateEarlierAsync(OutboxStorageLayout layout, bool partitioned)
    {
        await using var administrator = new NpgsqlConnection(TestDbContextFactory.ConnectionString);
        await administrator.OpenAsync();
        var name = "metadata_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(administrator, $"CREATE DATABASE {name}");
        var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString;
        _created.Add(connectionString);
        await using (var context = OutboxContentColumnsTests.CreateContext(layout, connectionString))
            await context.GetService<IMigrator>().MigrateAsync(Before(layout));
        var source = NpgsqlDataSource.Create(connectionString);
        if (partitioned) await ExecuteAsync(source, OutboxPartitioning.EnableSql(layout, TimeSpan.FromDays(1), 3, schema: TestSchema.Current));
        await using var insert = source.CreateCommand(TestSchema.In($"INSERT INTO outbox.{Table(layout)} (id, type_id, content_format, content_encoding, content) VALUES ($1, 1, 1, 0, '{{}}')"));
        insert.Parameters.AddWithValue(OutboxMessageIds.New());
        await insert.ExecuteNonQueryAsync();
        return (source, connectionString);
    }

    private static async Task MigrateAsync(OutboxStorageLayout layout, string connectionString)
    {
        await using var context = OutboxContentColumnsTests.CreateContext(layout, connectionString);
        await context.Database.MigrateAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> ListAsync(NpgsqlDataSource source, string sql)
    {
        var values = new List<string>();
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) values.Add(reader.GetString(0));
        return values;
    }

    /// <summary>The tables that hold payloads: the table, its partitions and the detached ones.</summary>
    private static Task<List<string>> TablesAsync(NpgsqlDataSource source, OutboxStorageLayout layout, string? schema = null) =>
        ListAsync(source, $"SELECT relname::text FROM pg_class WHERE relnamespace = '{schema ?? TestSchema.Current}'::regnamespace AND relkind IN ('r', 'p') AND relname ~ '^{Table(layout)}(_p[0-9]+)?$' ORDER BY 1");

    // Without the table of the scheduled messages, which a later migration creates with such a column.
    private static Task<List<string>> WithColumnAsync(NpgsqlDataSource source, string? schema = null) =>
        ListAsync(source, "SELECT c.relname::text FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid WHERE c.relkind IN ('r', 'p') " +
            $"AND c.relnamespace = '{schema ?? TestSchema.Current}'::regnamespace AND c.relname <> 'scheduled_messages' AND a.attname = 'metadata' AND a.atttypid = 'text'::regtype AND NOT a.attnotnull ORDER BY 1");

    private static Task<List<string>> PartitionsAsync(NpgsqlDataSource source, OutboxStorageLayout layout) =>
        ListAsync(source, TestSchema.In($"SELECT inhrelid::regclass::text FROM pg_inherits WHERE inhparent = 'outbox.{Table(layout)}'::regclass ORDER BY 1"));

    private static async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> HoldAsync(NpgsqlDataSource source, string sql)
    {
        var connection = await source.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, sql, transaction);
        return (connection, transaction);
    }

    private static string SqlStateOf(Exception e) =>
        e as PostgresException is { } p ? p.SqlState : SqlStateOf(e.InnerException ?? throw new Xunit.Sdk.XunitException("No PostgresException."));

    private static async Task CheckAsync(NpgsqlDataSource source, OutboxStorageLayout layout)
    {
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = layout };
        await store.CheckSchemaAsync(true, NullLogger.Instance, default);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Migration_OfAPlainTable_AddsANullableTextColumn_AndRunsAgainWithoutAChange(OutboxStorageLayout layout)
    {
        var (source, connectionString) = await CreateEarlierAsync(layout, partitioned: false);
        await using var _ = source;
        Assert.Empty(await WithColumnAsync(source));

        await MigrateAsync(layout, connectionString);
        await MigrateAsync(layout, connectionString);
        await ExecuteAsync(source, OutboxSchema.MetadataColumnSql(layout, TestSchema.Current));

        Assert.Equal([Table(layout)], await WithColumnAsync(source));
        Assert.Equal(["1"], await ListAsync(source, TestSchema.In($"SELECT count(*)::text FROM outbox.{Table(layout)} WHERE metadata IS NULL")));
        // Without lz4: the library sets it for the payload only.
        Assert.Equal(["true"], await ListAsync(source, TestSchema.In($"SELECT (attcompression = '')::text FROM pg_attribute WHERE attrelid = 'outbox.{Table(layout)}'::regclass AND attname = 'metadata'")));
    }

    /// <summary>
    /// ADD COLUMN on the table does not reach a detached partition, whose reattach then fails. The block does, and the partition
    /// can be attached again.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Migration_ReachesEveryPartition_AndADetachedOne(OutboxStorageLayout layout)
    {
        var (source, connectionString) = await CreateEarlierAsync(layout, partitioned: true);
        await using var _ = source;
        var detached = (await PartitionsAsync(source, layout))[0];
        var bounds = Assert.Single(await ListAsync(source, $"SELECT pg_get_expr(relpartbound, oid) FROM pg_class WHERE oid = '{detached}'::regclass"));
        await ExecuteAsync(source, TestSchema.In($"ALTER TABLE outbox.{Table(layout)} DETACH PARTITION {detached}"));
        // Not a partition of the outbox: a table with such a name, but without the bounds.
        await ExecuteAsync(source, TestSchema.In($"CREATE TABLE outbox.{Table(layout)}_p20200101000000 (id uuid)"));

        await MigrateAsync(layout, connectionString);
        await ExecuteAsync(source, OutboxSchema.MetadataColumnSql(layout, TestSchema.Current));

        var tables = await TablesAsync(source, layout);
        Assert.True(tables.Remove($"{Table(layout)}_p20200101000000"));
        Assert.Contains(detached[TestSchema.In("outbox.").Length..], tables);
        Assert.Equal(tables, await WithColumnAsync(source));
        await ExecuteAsync(source, TestSchema.In($"ALTER TABLE outbox.{Table(layout)} ATTACH PARTITION {detached} {bounds}"));
    }

    /// <summary>
    /// A detach that was cut off leaves the partition pending: ADD COLUMN skips it, and it can never be finished afterwards on
    /// PostgreSQL 18. The block refuses, changes nothing, and works once the detach is finished.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Migration_WithAnUnfinishedDetach_ChangesNothing_UntilItIsFinished(OutboxStorageLayout layout)
    {
        var (source, connectionString) = await CreateEarlierAsync(layout, partitioned: true);
        await using var _ = source;
        var partitions = await PartitionsAsync(source, layout);
        await ExecuteAsync(source, TestSchema.In($"ALTER TABLE outbox.{Table(layout)} DETACH PARTITION {partitions[1]}"));
        var (blocker, reading) = await HoldAsync(source, TestSchema.In($"SELECT count(*) FROM outbox.{Table(layout)}"));
        await using (blocker)
        {
            await using var detacher = await source.OpenConnectionAsync();
            await ExecuteAsync(detacher, "SET statement_timeout = '1s'");
            var cutOff = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteAsync(detacher, TestSchema.In($"ALTER TABLE outbox.{Table(layout)} DETACH PARTITION {partitions[0]} CONCURRENTLY")));
            Assert.Equal(PostgresErrorCodes.QueryCanceled, cutOff.SqlState);
            await ExecuteAsync(detacher, "RESET statement_timeout");
            await reading.RollbackAsync();
        }

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => MigrateAsync(layout, connectionString));

        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, SqlStateOf(refused));
        Assert.Contains(partitions[0], refused.ToString(), StringComparison.Ordinal);
        Assert.Empty(await WithColumnAsync(source));
        Assert.Equal([Before(layout)], await ListAsync(source, $"SELECT max(\"MigrationId\") FROM {TestSchema.History}"));

        await ExecuteAsync(source, TestSchema.In($"ALTER TABLE outbox.{Table(layout)} DETACH PARTITION {partitions[0]} FINALIZE"));
        await MigrateAsync(layout, connectionString);
        Assert.Equal(await TablesAsync(source, layout), await WithColumnAsync(source));
    }

    // One limit for the table and all partitions: each of the two waits alone is shorter.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Migration_BehindOpenTransactions_FailsAfterOneLimit_ChangesNothing_AndALaterRunSucceeds(OutboxStorageLayout layout)
    {
        var (source, connectionString) = await CreateEarlierAsync(layout, partitioned: true);
        await using var _ = source;
        var partitions = await PartitionsAsync(source, layout);
        var (first, firstRead) = await HoldAsync(source, $"SELECT count(*) FROM {partitions[0]}");
        var (second, secondRead) = await HoldAsync(source, $"SELECT count(*) FROM {partitions[1]}");
        await using (first)
        await using (second)
        {
            var releases = Task.WhenAll(
                Task.Delay(TimeSpan.FromSeconds(4)).ContinueWith(_ => firstRead.RollbackAsync()).Unwrap(),
                Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ => secondRead.RollbackAsync()).Unwrap());
            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => MigrateAsync(layout, connectionString));
            watch.Stop();
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, SqlStateOf(error));
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(7.5));
            Assert.Empty(await WithColumnAsync(source));
            await releases;
        }

        await MigrateAsync(layout, connectionString);
        Assert.Equal(await TablesAsync(source, layout), await WithColumnAsync(source));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Sql_KeepsAShorterLockTimeoutOfTheCaller_AndLeavesTheSessionAsItWas(OutboxStorageLayout layout)
    {
        var (source, _) = await CreateEarlierAsync(layout, partitioned: false);
        await using var __ = source;
        await using var runner = await source.OpenConnectionAsync();
        await ExecuteAsync(runner, "SET lock_timeout = '500ms'");
        var (holder, reading) = await HoldAsync(source, TestSchema.In($"SELECT count(*) FROM outbox.{Table(layout)}"));
        await using (holder)
        {
            var watch = Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(runner, OutboxSchema.MetadataColumnSql(layout, TestSchema.Current)));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(0.4), TimeSpan.FromSeconds(2.5));
            await reading.RollbackAsync();
        }
        await using var transaction = await runner.BeginTransactionAsync();
        await ExecuteAsync(runner, OutboxSchema.MetadataColumnSql(layout, TestSchema.Current), transaction);
        await using var show = new NpgsqlCommand("SHOW lock_timeout", runner, transaction);
        Assert.Equal("500ms", await show.ExecuteScalarAsync());
        await transaction.CommitAsync();
        Assert.Equal([Table(layout)], await WithColumnAsync(source));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Sql_OnATableThatHasTheColumn_TakesNoLock(OutboxStorageLayout layout)
    {
        var (source, connectionString) = await CreateEarlierAsync(layout, partitioned: false);
        await using var _ = source;
        await MigrateAsync(layout, connectionString);
        var (holder, locked) = await HoldAsync(source, TestSchema.In($"LOCK TABLE outbox.{Table(layout)} IN ACCESS EXCLUSIVE MODE"));
        await using (holder)
        {
            await using var runner = await source.OpenConnectionAsync();
            await ExecuteAsync(runner, "SET lock_timeout = '300ms'");
            await ExecuteAsync(runner, OutboxSchema.MetadataColumnSql(layout, TestSchema.Current));
            await locked.RollbackAsync();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Sql_TakesTheNameOfAnotherSchema_AlsoAReservedWord(OutboxStorageLayout layout)
    {
        var (source, _) = await CreateEarlierAsync(layout, partitioned: true);
        await using var __ = source;
        var detached = (await PartitionsAsync(source, layout))[0];
        await ExecuteAsync(source, TestSchema.In($"ALTER TABLE outbox.{Table(layout)} DETACH PARTITION {detached}"));
        await ExecuteAsync(source, TestSchema.In("ALTER SCHEMA outbox RENAME TO \"order\""));

        await ExecuteAsync(source, OutboxSchema.MetadataColumnSql(layout, "order"));

        Assert.Equal(await TablesAsync(source, layout, "\"order\""), await WithColumnAsync(source, "\"order\""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Orders")]
    [InlineData("1orders")]
    [InlineData("pg_orders")]
    [InlineData("a'; DROP TABLE x; --")]
    [InlineData("a_name_of_more_than_sixty_three_characters_that_postgres_would_cut_")]
    public void Sql_RefusesASchemaNameItWouldHaveToEscape(string schema) =>
        Assert.Throws<ArgumentException>(() => OutboxSchema.MetadataColumnSql(OutboxStorageLayout.Split, schema));

    // ExecuteSqlRaw reads curly brackets as placeholders.
    [Theory]
    [MemberData(nameof(Layouts))]
    public void Sql_ContainsNoCurlyBrackets(OutboxStorageLayout layout) =>
        Assert.DoesNotContain(OutboxSchema.MetadataColumnSql(layout), static c => c is '{' or '}');

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheCheckAtTheStart_NamesTheMissingColumn_AndTheWaysToAddIt(OutboxStorageLayout layout)
    {
        var (source, connectionString) = await CreateEarlierAsync(layout, partitioned: false);
        await using var _ = source;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CheckAsync(source, layout));

        Assert.Contains(TestSchema.In($"outbox.{Table(layout)} has no metadata column"), error.Message, StringComparison.Ordinal);
        Assert.Contains(TestSchema.Script(layout == OutboxStorageLayout.Split ? "outbox-split.sql" : "outbox.sql"), error.Message, StringComparison.Ordinal);
        Assert.Contains("OutboxSchema.MetadataColumnSql", error.Message, StringComparison.Ordinal);
        await MigrateAsync(layout, connectionString);
        await CheckAsync(source, layout);
    }
}
