using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestContainers;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The inbox claim on a transaction the caller owns (EFCoreInbox, NpgsqlInbox): the marker commits with the business row,
/// a duplicate is refused, and a rollback releases the marker. Runs on the layout OUTBOX_TEST_LAYOUT selects.
/// </summary>
public class InboxCallerTransactionTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private const int ConsumerId = 7_001;

    [Fact]
    public async Task EF_NewMessage_CommitsMarkerWithBusinessRow_AndDuplicateIsRefused()
    {
        var messageId = Guid.CreateVersion7();
        var product = TestDataFactory.CreateRandomTestEntity();

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.True(await db.TryClaimInboxAsync(messageId, ConsumerId));
            db.Products.Add(product);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.False(await db.TryClaimInboxAsync(messageId, ConsumerId));
        }

        Assert.Equal((1, 1), await CountAsync(messageId, product.Name));
    }

    [Fact]
    public async Task EF_Rollback_ReleasesTheMarker_SoRedeliveryProcessesIt()
    {
        var messageId = Guid.CreateVersion7();
        var product = TestDataFactory.CreateRandomTestEntity();

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.True(await db.TryClaimInboxAsync(messageId, ConsumerId));
            db.Products.Add(product);
            await db.SaveChangesAsync();
            await transaction.RollbackAsync(); // the handler failed
        }

        Assert.Equal((0, 0), await CountAsync(messageId, product.Name));

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.True(await db.TryClaimInboxAsync(messageId, ConsumerId));
        }
    }

    [Fact]
    public async Task EF_EnlistedTransactionRollsBackTheClaimAndBusinessRow()
    {
        var messageId = Guid.CreateVersion7();
        var product = TestDataFactory.CreateRandomTestEntity();
        await using var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            db.Database.SetDbConnection(connection);
            await db.Database.UseTransactionAsync(transaction);
            Assert.True(await db.TryClaimInboxAsync(messageId, ConsumerId));
            db.Products.Add(product);
            await db.SaveChangesAsync();
        }

        await transaction.RollbackAsync();
        Assert.Equal((0, 0), await CountAsync(messageId, product.Name));
    }

    [Fact]
    public async Task Npgsql_ClaimCommitsWithBusinessRow_DuplicateRefused_RollbackReleases()
    {
        var committed = Guid.CreateVersion7();
        var rolledBack = Guid.CreateVersion7();
        var name = TestDataFactory.CreateRandomTestEntity().Name;
        await using var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, committed, ConsumerId));
            await InsertProductAsync(connection, transaction, name);
            await transaction.CommitAsync();
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.False(await NpgsqlInbox.TryClaimAsync(connection, transaction, committed, ConsumerId));
            Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, rolledBack, ConsumerId));
            await transaction.RollbackAsync();
        }

        Assert.Equal((1, 1), await CountAsync(committed, name));
        Assert.Equal(0, (await CountAsync(rolledBack, name)).Markers);
    }

    [Fact]
    public async Task Npgsql_RejectsATransactionFromAnotherConnectionWithoutClaiming()
    {
        var messageId = Guid.CreateVersion7();
        await using var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var owner = await dataSource.OpenConnectionAsync();
        await using var other = await dataSource.OpenConnectionAsync();
        await using var transaction = await owner.BeginTransactionAsync();

        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await NpgsqlInbox.TryClaimAsync(other, transaction, messageId, ConsumerId));
        Assert.Equal("transaction", error.ParamName);
        await transaction.RollbackAsync();

        await using var retry = await other.BeginTransactionAsync();
        Assert.True(await NpgsqlInbox.TryClaimAsync(other, retry, messageId, ConsumerId));
    }

    [Fact]
    public async Task Claim_RejectsEmptyId_AndAContextWithoutATransaction()
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await db.TryClaimInboxAsync(Guid.CreateVersion7(), ConsumerId));

        await using var transaction = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<ArgumentException>(async () => await db.TryClaimInboxAsync(Guid.Empty, ConsumerId));
    }

    private async Task InsertProductAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        var entity = db.Model.FindEntityType(typeof(Product))!;
        var column = entity.FindProperty(nameof(Product.Name))!.GetColumnName();
        var table = entity.GetSchema() is { } schema ? $"\"{schema}\".\"{entity.GetTableName()}\"" : $"\"{entity.GetTableName()}\"";
        await using var insert = new NpgsqlCommand($"INSERT INTO {table} (\"{column}\") VALUES ($1)", connection, transaction)
            { Parameters = { new() { Value = name } } };
        await insert.ExecuteNonQueryAsync();
    }

    private async Task<(int Markers, int Products)> CountAsync(Guid messageId, string productName)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        return (await db.InboxMessages.CountAsync(x => x.MessageId == messageId && x.ConsumerId == ConsumerId),
            await db.Products.CountAsync(x => x.Name == productName));
    }
}
