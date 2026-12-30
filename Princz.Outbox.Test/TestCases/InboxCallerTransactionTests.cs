using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
    public async Task EF_CallerOwnedProcessor_LeavesCommitToTheCaller_AndSkipsADuplicate()
    {
        var messageId = Guid.CreateVersion7();
        var product = TestDataFactory.CreateRandomTestEntity();

        await using var db = TestDbContextFactory.CreateDbContext();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'");
            Assert.True(await db.ProcessInboxInTransactionAsync(messageId, ConsumerId,
                static (context, row, _) =>
                {
                    context.Add(row);
                    return ValueTask.CompletedTask;
                }, product, lockWaitTimeout: TimeSpan.FromMilliseconds(100)));
            Assert.Equal(3000, await ReadLockWaitAsync((NpgsqlConnection)db.Database.GetDbConnection()));
            Assert.Equal((0, 0), await CountAsync(messageId, product.Name));

            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal((1, 1), await CountAsync(messageId, product.Name));
        await using var duplicate = await db.Database.BeginTransactionAsync();
        Assert.False(await db.ProcessInboxInTransactionAsync(messageId, ConsumerId,
            static (_, _, _) => throw new InvalidOperationException("The duplicate must skip the handler."), product));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InboxClaimTimeout_ReleasesFailedAttempt_AndRedeliveryCanClaim(bool useEf)
    {
        var messageId = Guid.CreateVersion7();
        await using var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var blocker = await dataSource.OpenConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        Assert.True(await NpgsqlInbox.TryClaimAsync(blocker, transaction, messageId, ConsumerId, TestSchema.Current));

        var services = new ServiceCollection();
        var timeout = TimeSpan.FromMilliseconds(100);
        if (useEf)
        {
            services.AddSingleton<IDbContextFactory<FirstMicroserviceDbContext>>(new RetryingFactory(TestDbContextFactory));
            services.AddInboxServices<FirstMicroserviceDbContext>(timeout);
        }
        else
        {
            services.AddTestSchema().AddNpgsqlInboxServices(dataSource, timeout);
        }

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
        var attempts = 0;
        var error = await Assert.ThrowsAsync<InboxClaimTimeoutException>(async () =>
            await InboxProcessor.ProcessAsync(repository, messageId, ConsumerId,
                (_, _, _) =>
                {
                    attempts++;
                    return ValueTask.CompletedTask;
                }, 0, NullLogger.Instance));
        Assert.Equal(0, attempts);
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, Assert.IsType<PostgresException>(error.InnerException).SqlState);

        await transaction.RollbackAsync();
        await InboxProcessor.ProcessAsync(repository, messageId, ConsumerId,
            (_, _, _) =>
            {
                attempts++;
                return ValueTask.CompletedTask;
            }, 0, NullLogger.Instance);
        Assert.Equal(1, attempts);
    }

    private sealed class RetryingFactory(TestDbContextFactory<FirstMicroserviceDbContext> inner) : IDbContextFactory<FirstMicroserviceDbContext>
    {
        public FirstMicroserviceDbContext CreateDbContext() =>
            inner.CreateDbContext(static options => options.UseNpgsql(static postgres => postgres.EnableRetryOnFailure()));
    }

    private static async Task<int> ReadLockWaitAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SELECT setting::integer FROM pg_settings WHERE name = 'lock_timeout'", connection);
        return Assert.IsType<int>(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task EF_Rollback_ReleasesTheMarker_SoRedeliveryProcessesIt()
    {
        var messageId = Guid.CreateVersion7();
        var product = TestDataFactory.CreateRandomTestEntity();

        await using (var db = TestDbContextFactory.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await db.ProcessInboxInTransactionAsync(messageId, ConsumerId, static async (context, row, ct) =>
                {
                    context.Add(row);
                    await context.SaveChangesAsync(ct);
                    throw new InvalidOperationException("The handler failed after saving.");
                }, product));
            await transaction.RollbackAsync();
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
            Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, committed, ConsumerId, TestSchema.Current));
            await InsertProductAsync(connection, transaction, name);
            await transaction.CommitAsync();
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.False(await NpgsqlInbox.TryClaimAsync(connection, transaction, committed, ConsumerId, TestSchema.Current));
            Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, rolledBack, ConsumerId, TestSchema.Current));
            await transaction.RollbackAsync();
        }

        Assert.Equal((1, 1), await CountAsync(committed, name));
        Assert.Equal(0, (await CountAsync(rolledBack, name)).Markers);
    }

    [Fact]
    public async Task Npgsql_ClaimMany_ReturnsOnlyNewIds_CommitsThemTogether_AndRollbackReleases()
    {
        var known = Guid.CreateVersion7();
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        var rolledBack = Guid.CreateVersion7();
        await using var dataSource = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, known, ConsumerId, TestSchema.Current));
            await transaction.CommitAsync();
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            // Out of id order, with a committed duplicate and an id repeated in the group.
            var claimed = await NpgsqlInbox.TryClaimManyAsync(connection, transaction, [second, known, first, second], ConsumerId, TestSchema.Current);
            Assert.True(claimed.SetEquals([first, second]));
            Assert.Empty(await NpgsqlInbox.TryClaimManyAsync(connection, transaction, [], ConsumerId, TestSchema.Current));
            var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await NpgsqlInbox.TryClaimManyAsync(connection, transaction, [rolledBack, Guid.Empty], ConsumerId, TestSchema.Current));
            Assert.Equal("messageIds", error.ParamName);
            await transaction.CommitAsync();
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var claimed = await NpgsqlInbox.TryClaimManyAsync(connection, transaction, [first, second, rolledBack], ConsumerId, TestSchema.Current);
            Assert.True(claimed.SetEquals([rolledBack]));
            await transaction.RollbackAsync();
        }

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, rolledBack, ConsumerId, TestSchema.Current));
            Assert.False(await NpgsqlInbox.TryClaimAsync(connection, transaction, first, ConsumerId, TestSchema.Current));
        }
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
            await NpgsqlInbox.TryClaimAsync(other, transaction, messageId, ConsumerId, TestSchema.Current));
        Assert.Equal("transaction", error.ParamName);
        await transaction.RollbackAsync();

        await using var retry = await other.BeginTransactionAsync();
        Assert.True(await NpgsqlInbox.TryClaimAsync(other, retry, messageId, ConsumerId, TestSchema.Current));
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
