using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Testcontainers.PostgreSql;

namespace Princz.Outbox.Test.TestUtils.PostgreSql;

/// <summary>The single-table test context of the Tier 1 layout suites, whatever <see cref="TestLayout.Current"/> says.</summary>
public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : FirstMicroserviceDbContext(options)
{
    protected override OutboxStorageLayout StorageLayout => OutboxStorageLayout.SingleTable;
}

/// <summary>The split test context of the Tier 1 layout suites.</summary>
public sealed class SplitTestDbContext(DbContextOptions<SplitTestDbContext> options) : FirstMicroserviceDbContext(options)
{
    protected override OutboxStorageLayout StorageLayout => OutboxStorageLayout.Split;
}

/// <summary>
/// Tier 1: one PostgreSQL container with one database per layout, each made by EnsureCreated (plus
/// <see cref="OutboxSchema.PostCreateSql"/>) and seeded with the test message type. Shared, as a collection fixture, by the
/// per-layout subclasses of one suite; each subclass uses only its own layout's database.
/// </summary>
public class LayoutDatabases : IAsyncLifetime
{
    private sealed class Container(Func<PostgreSqlBuilder, PostgreSqlBuilder> configure) : DbInDocker(configure);

    private Container _container = null!;
    private readonly Dictionary<OutboxStorageLayout, TestDbContextFactory<FirstMicroserviceDbContext>> _factories = new();

    public TestDbContextFactory<FirstMicroserviceDbContext> Factory(OutboxStorageLayout layout) => _factories[layout];

    /// <summary>Server settings a derived fixture needs.</summary>
    protected virtual PostgreSqlBuilder Configure(PostgreSqlBuilder builder) => builder;

    public async Task InitializeAsync()
    {
        await ParallelTestHelper.ConcurrentDockerContainersSemaphore.WaitAsync();
        _container = new(Configure);
        await _container.InitializeAsync();
        await using var administrator = new NpgsqlConnection(_container.ConnectionString);
        await administrator.OpenAsync();
        foreach (var layout in new[] { OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split })
        {
            var name = "layout_" + layout.ToString().ToLowerInvariant();
            await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", administrator))
                await create.ExecuteNonQueryAsync();
            var connectionString = new NpgsqlConnectionStringBuilder(_container.ConnectionString) { Database = name }.ConnectionString;
            var factory = new TestDbContextFactory<FirstMicroserviceDbContext>(connectionString,
                implementation: layout == OutboxStorageLayout.Split ? typeof(SplitTestDbContext) : typeof(TestDbContext));
            await using (var context = factory.CreateDbContext())
            {
                await context.Database.EnsureCreatedAsync();
                await context.Database.ExecuteSqlRawAsync(OutboxSchema.PostCreateSql(Princz.Outbox.Persistence.EFCore.OutboxModelLayout.Of(context.Model), TestSchema.Current));
            }
            await TestDataFactory.SeedOutboxMessageTypesAsync(factory);
            _factories[layout] = factory;
        }
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await _container.DisposeAsync();
        ParallelTestHelper.ConcurrentDockerContainersSemaphore.Release();
    }
}

/// <summary>Base of a Tier 1 suite run once per layout: the members of <see cref="TestDbTestBase"/>, for one layout.</summary>
public abstract class LayoutDbTestBase(LayoutDatabases databases, OutboxStorageLayout layout)
{
    protected OutboxStorageLayout Layout { get; } = layout;

    protected TestDbContextFactory<FirstMicroserviceDbContext> TestDbContextFactory { get; } = databases.Factory(layout);

    protected OutboxTestTables Tables { get; } = OutboxTestTables.For(layout);

    /// <summary>The layout's built-in store over <paramref name="source"/>.</summary>
    protected NpgsqlPooledOutboxStore PooledStore(NpgsqlDataSource source, OutboxCompletion completion = OutboxCompletion.MarkProcessed) =>
        new(source) { Schema = TestSchema.Current, Layout = Layout, Completion = completion };
}
