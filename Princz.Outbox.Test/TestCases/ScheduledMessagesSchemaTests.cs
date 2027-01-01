using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The table of the scheduled messages in a database of the version before it, and what the start says without it.</summary>
public sealed class ScheduledMessagesSchemaTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    public enum Upgrade { Migration, Script, TableOnly }

    private readonly Dictionary<NpgsqlDataSource, string> _created = [];

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    public static TheoryData<OutboxStorageLayout, Upgrade> Upgrades()
    {
        var data = new TheoryData<OutboxStorageLayout, Upgrade>();
        foreach (var layout in Enum.GetValues<OutboxStorageLayout>())
            foreach (var upgrade in Enum.GetValues<Upgrade>()) data.Add(layout, upgrade);
        return data;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await using var administrator = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        foreach (var (source, connectionString) in _created)
        {
            var name = new NpgsqlConnectionStringBuilder(connectionString).Database;
            await source.DisposeAsync();
            await ExecuteAsync(administrator, $"DROP DATABASE {name} WITH (FORCE)");
        }
    }

    private static string Before(OutboxStorageLayout layout) =>
        layout == OutboxStorageLayout.Split ? "20261229000001_OutboxSplitMetadataColumn" : "20261229000000_OutboxMetadataColumn";

    private static string First(OutboxStorageLayout layout) => TestSchema.In("outbox.") + OutboxLayoutSql.For(layout).Tables[0];

    private async Task<NpgsqlDataSource> CreateAsync(OutboxStorageLayout layout, string? migration = null)
    {
        var name = "scheduled_" + Guid.NewGuid().ToString("N");
        await using (var administrator = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString))
            await ExecuteAsync(administrator, $"CREATE DATABASE {name}");
        var connectionString = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { Database = name }.ConnectionString;
        var source = NpgsqlDataSource.Create(connectionString);
        _created.Add(source, connectionString);
        await MigrateAsync(source, layout, migration);
        return source;
    }

    /// <summary>A database as the version before left it, with one waiting message.</summary>
    private async Task<NpgsqlDataSource> CreateEarlierAsync(OutboxStorageLayout layout)
    {
        var source = await CreateAsync(layout, Before(layout));
        await ExecuteAsync(source, $"INSERT INTO {First(layout)} (id, type_id, content_format, content_encoding, content) VALUES ('{OutboxMessageIds.New()}', 1, 1, 0, '{{}}')");
        return source;
    }

    private async Task MigrateAsync(NpgsqlDataSource source, OutboxStorageLayout layout, string? migration = null)
    {
        await using var context = OutboxContentColumnsTests.CreateContext(layout, _created[source]);
        await context.GetService<IMigrator>().MigrateAsync(migration);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> ListAsync(NpgsqlDataSource source, string sql)
    {
        var rows = new List<string>();
        await using var command = source.CreateCommand(TestSchema.In(sql));
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    /// <summary>Columns, constraints, indexes and storage settings of every table.</summary>
    private static Task<List<string>> CatalogAsync(NpgsqlDataSource source) => ListAsync(source, """
        SELECT x FROM (
          SELECT c.relname || '.' || a.attname || ' ' || a.attnum || ' ' || format_type(a.atttypid, a.atttypmod) || ' ' || a.attnotnull || ' ' || a.attcompression::text AS x
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid WHERE c.relnamespace = 'outbox'::regnamespace AND c.relkind IN ('r', 'p') AND a.attnum > 0
          UNION ALL SELECT conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint WHERE connamespace = 'outbox'::regnamespace
          UNION ALL SELECT indexdef FROM pg_indexes WHERE schemaname = 'outbox'
          UNION ALL SELECT relname || ' ' || array_to_string(reloptions, ',') FROM pg_class WHERE relnamespace = 'outbox'::regnamespace AND reloptions IS NOT NULL) rows
        ORDER BY x COLLATE "C"
        """);

    private static Task<List<string>> TableAsync(NpgsqlDataSource source) =>
        ListAsync(source, "SELECT tablename::text FROM pg_tables WHERE schemaname = 'outbox' AND tablename = 'scheduled_messages'");

    [Theory]
    [MemberData(nameof(Upgrades))]
    public async Task AnUpgrade_EndsInTheTablesOfANewDatabase_AndKeepsTheMessages(OutboxStorageLayout layout, Upgrade upgrade)
    {
        var fresh = await CreateAsync(layout);
        var source = await CreateEarlierAsync(layout);
        Assert.Empty(await TableAsync(source));

        // Twice: each way can run again.
        for (var i = 0; i < 2; i++)
        {
            if (upgrade == Upgrade.Migration) await MigrateAsync(source, layout);
            else await ExecuteAsync(source, upgrade == Upgrade.Script
                ? OutboxSchema.CreateSql(layout, TestSchema.Current) : OutboxSchema.ScheduledMessagesSql(TestSchema.Current));
        }

        Assert.Equal(["scheduled_messages"], await TableAsync(source));
        Assert.Equal(await CatalogAsync(fresh), await CatalogAsync(source));
        Assert.Equal(["1"], await ListAsync(source, $"SELECT count(*)::text FROM {First(layout)}"));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheMigrationDown_KeepsTheMessagesThatWait(OutboxStorageLayout layout)
    {
        var source = await CreateAsync(layout);
        await ExecuteAsync(source, TestSchema.In("INSERT INTO outbox.scheduled_messages (id, due_at, type_id, content_format, content_encoding, content) VALUES (gen_random_uuid(), now(), 1, 1, 0, '{}')"));
        await MigrateAsync(source, layout, Before(layout));
        Assert.Equal(["1"], await ListAsync(source, "SELECT count(*)::text FROM outbox.scheduled_messages"));
        await MigrateAsync(source, layout);
        Assert.Equal(["1"], await ListAsync(source, "SELECT count(*)::text FROM outbox.scheduled_messages"));
    }

    // ExecuteSqlRaw reads curly brackets as placeholders.
    [Fact]
    public void TheSql_ContainsNoCurlyBrackets() => Assert.DoesNotContain(OutboxSchema.ScheduledMessagesSql(), static c => c is '{' or '}');

    /// <summary>Only a host that moves scheduled messages needs the table, so the new version alone stops no host.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheStart_NamesTheMissingTable_ButOnlyWhereScheduledMessagesAreMoved(OutboxStorageLayout layout)
    {
        var source = await CreateEarlierAsync(layout);
        await StartAsync(source, layout, moves: false);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(source, layout, moves: true));
        Assert.Contains(TestSchema.In("AddOutboxScheduleService needs the table outbox.scheduled_messages"), error.Message, StringComparison.Ordinal);
        Assert.Contains(TestSchema.Script(layout == OutboxStorageLayout.Split ? "outbox-split.sql" : "outbox.sql"), error.Message, StringComparison.Ordinal);
        Assert.Contains("OutboxSchema.ScheduledMessagesSql", error.Message, StringComparison.Ordinal);

        await MigrateAsync(source, layout);
        await StartAsync(source, layout, moves: true);
    }

    private static async Task StartAsync(NpgsqlDataSource source, OutboxStorageLayout layout, bool moves)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTestSchema().AddOutboxStorageLayout(layout).AddNpgsqlOutboxServices(source);
        if (moves) services.AddOutboxScheduleService();
        await using var provider = services.BuildServiceProvider();
        await provider.GetServices<IHostedService>().OfType<OutboxSchemaCheck>().Single().StartAsync(default);
    }
}
