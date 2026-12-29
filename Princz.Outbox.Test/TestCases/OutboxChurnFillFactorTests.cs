using Princz.Outbox.Test.TestUtils;
using Microsoft.EntityFrameworkCore;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The opt-in churn-table fillfactor statement (<see cref="OutboxSchema.ChurnFillFactorSql"/>), run against a real schema.</summary>
public abstract class OutboxChurnFillFactorTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
{
    [Fact]
    public async Task ChurnFillFactorSql_SetsTheFillFactorOfTheTableDispatchUpdates()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        try
        {
            await db.Database.ExecuteSqlRawAsync(OutboxSchema.ChurnFillFactorSql(Layout, 60, schema: TestSchema.Current));
            var options = await db.Database
                .SqlQueryRaw<string>($"SELECT array_to_string(reloptions, ',') AS \"Value\" FROM pg_class WHERE oid = '{Tables.State}'::regclass")
                .SingleAsync();
            Assert.Contains("fillfactor=60", options);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE {Tables.State} RESET (fillfactor)");
        }
    }

    [Theory]
    [InlineData(9)]
    [InlineData(101)]
    public void ChurnFillFactorSql_RejectsAValuePostgreSqlDoesNotAccept(int fillFactor) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => OutboxSchema.ChurnFillFactorSql(Layout, fillFactor, schema: TestSchema.Current));
}

[Collection(SingleTableOutboxChainedReadTests.Name)]
public sealed class SingleTableOutboxChurnFillFactorTests(LayoutDatabases databases) : OutboxChurnFillFactorTests(databases, OutboxStorageLayout.SingleTable);

[Collection(SingleTableOutboxChainedReadTests.Name)]
public sealed class SplitOutboxChurnFillFactorTests(LayoutDatabases databases) : OutboxChurnFillFactorTests(databases, OutboxStorageLayout.Split);
