using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The commit of a unit of work whose transaction PostgreSQL has aborted after an SQL error that the application ignored.
/// PostgreSQL answers its COMMIT with a rollback and no error, so the unit must not report success, with or without an event.
/// </summary>
public sealed class UnitOfWorkAbortedTransactionTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    public static TheoryData<OutboxWriterMode, bool, bool> NpgsqlUnits => new()
    {
        { OutboxWriterMode.Array, false, false }, { OutboxWriterMode.Array, false, true },
        { OutboxWriterMode.Array, true, false }, { OutboxWriterMode.Array, true, true },
        { OutboxWriterMode.Batch, false, false }, { OutboxWriterMode.Batch, false, true },
        { OutboxWriterMode.Batch, true, false }, { OutboxWriterMode.Batch, true, true },
        { OutboxWriterMode.Copy, false, false }, { OutboxWriterMode.Copy, false, true },
    };

    [Theory]
    [MemberData(nameof(NpgsqlUnits))]
    public async Task NpgsqlUnit_AfterAnIgnoredSqlError_TheCommitFails_AndTheNextUnitCommits(OutboxWriterMode mode, bool commitWithInsert, bool withEvent)
    {
        // One physical connection: the next unit meets what the failed one left on it.
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System,
            writerMode: mode, commitWithInsert: commitWithInsert, layout: TestLayout.Current, schema: TestSchema.Current);
        for (var round = 0; round < 2; round++)
        {
            var (failed, stored) = (Name(), Name());

            await using (var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
            {
                await InsertAsync(unit.Connection, unit.Transaction, failed);
                await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(unit.Connection, unit.Transaction, "SELECT 1 / 0"));
                if (withEvent) unit.AddOutboxMessage(Event());
                var error = await Assert.ThrowsAnyAsync<Exception>(async () => await unit.CommitAsync());
                Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, ((error as PostgresException) ?? Assert.IsType<PostgresException>(error.InnerException)).SqlState);
            }
            await using (var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
            {
                await InsertAsync(unit.Connection, unit.Transaction, stored);
                if (withEvent) unit.AddOutboxMessage(Event());
                await unit.CommitAsync();
            }

            Assert.Equal((0, 1), (await CountAsync(failed), await CountAsync(stored)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EfUnit_AfterAnIgnoredSqlError_TheCommitFails(bool withEvent)
    {
        var name = Name();
        var context = TestDbContextFactory.CreateDbContext();
        var transaction = await context.Database.BeginTransactionAsync();
        await using var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(context, transaction, TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        await context.Database.ExecuteSqlAsync($"INSERT INTO data.products (name) VALUES ({name})");
        await Assert.ThrowsAsync<PostgresException>(() => context.Database.ExecuteSqlRawAsync("SELECT 1 / 0"));
        if (withEvent) unit.AddOutboxMessage(Event());

        var error = await Assert.ThrowsAnyAsync<Exception>(async () => await unit.CommitAsync());

        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.Equal(0, await CountAsync(name));
    }

    // The unit's save has written the row and the event when the callback runs.
    [Fact]
    public async Task EfUnit_ACallbackAfterTheSaveIgnoresAnSqlError_TheCommitFails()
    {
        var (name, message) = (Name(), Event());
        var context = TestDbContextFactory.CreateDbContext();
        var transaction = await context.Database.BeginTransactionAsync();
        await using var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(context, transaction, TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        context.Products.Add(new Product { Name = name });
        unit.AddOutboxMessage(message);
        context.SavedChanges += (_, _) => Assert.Throws<PostgresException>(() => context.Database.ExecuteSqlRaw("SELECT 1 / 0"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await unit.CommitAsync());

        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.Equal(0, await CountAsync(name));
        await using var read = TestDbContextFactory.CreateDbContext();
        Assert.False(await read.OutboxMessages.AnyAsync(x => x.Id == message.OutboxMessageId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EfUnit_WithoutAnSqlError_Commits(bool trackedRow)
    {
        var name = Name();
        var context = TestDbContextFactory.CreateDbContext();
        var transaction = await context.Database.BeginTransactionAsync();
        await using var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(context, transaction, TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        if (trackedRow) context.Products.Add(new Product { Name = name });
        else await context.Database.ExecuteSqlAsync($"INSERT INTO data.products (name) VALUES ({name})");

        await unit.CommitAsync();

        Assert.Equal(1, await CountAsync(name));
    }

    /// <summary>EF writes nothing when an interceptor answers the save, whatever number it reports.</summary>
    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 2)]
    public async Task EfUnit_AnInterceptorAnswersTheSave_TheCommitFails(bool trackedRow, bool withEvent, int answer)
    {
        foreach (var first in new[] { true, false })
        {
            var (name, message) = (Name(), Event());
            var context = Context(new AnswersTheSave(answer), first);
            var transaction = await context.Database.BeginTransactionAsync();
            await using (var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(context, transaction, TestDataFactory.JsonOutboxSerializer, TimeProvider.System))
            {
                if (trackedRow) context.Products.Add(new Product { Name = name });
                if (withEvent) unit.AddOutboxMessage(message);

                await Assert.ThrowsAsync<InvalidOperationException>(async () => await unit.CommitAsync());
            }

            Assert.Equal(0, await CountAsync(name));
            await using var read = TestDbContextFactory.CreateDbContext();
            Assert.False(await read.OutboxMessages.AnyAsync(x => x.Id == message.OutboxMessageId));
        }
    }

    /// <summary>
    /// The check waits for the COMMIT when the interceptor throws, so it goes out with the ROLLBACK, which an aborted transaction
    /// then refuses. The caller must still see the interceptor's error, and the pool a usable connection.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EfUnit_AnInterceptorThrowsBeforeTheCommit_ItsErrorReachesTheCaller(bool aborted)
    {
        var name = Name();
        var connectionString = TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Application Name=" + name;
        for (var round = 0; round < 2; round++)
        {
            var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            {
                var context = Context(new ThrowsBeforeTheCommit(aborted), first: false, connectionString);
                var transaction = await context.Database.BeginTransactionAsync();
                await using var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(context, transaction, TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
                context.Products.Add(new Product { Name = name });
                await unit.CommitAsync();
            });
            Assert.Equal("the interceptor's own error", error.Message);
        }
        Assert.Equal(0, await CountAsync(name));
    }

    private FirstMicroserviceDbContext Context(IInterceptor other, bool first, string? connectionString = null)
    {
        var outbox = new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        IInterceptor[] interceptors = first ? [other, outbox] : [outbox, other];
        return TestDbContextFactory.CreateDbContext(o => o.UseNpgsql(connectionString ?? TestDbContextFactory.ConnectionString).AddInterceptors(interceptors));
    }

    private sealed class AnswersTheSave(int answer) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(answer));
    }

    // The transaction is aborted before the check is written, so by a handler of the save, or not at all.
    private sealed class ThrowsBeforeTheCommit(bool aborted) : DbTransactionInterceptor, ISaveChangesInterceptor
    {
        async ValueTask<int> ISaveChangesInterceptor.SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken)
        {
            if (aborted) await Assert.ThrowsAsync<PostgresException>(() => eventData.Context!.Database.ExecuteSqlRawAsync("SELECT 1 / 0", cancellationToken));
            return result;
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => throw new NotSupportedException("the interceptor's own error");
    }

    private static Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name) =>
        ExecuteAsync(connection, transaction, "INSERT INTO data.products (name) VALUES ($1)", name);

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, string? value = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        if (value is not null) command.Parameters.Add(new() { Value = value });
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> CountAsync(string name)
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        return await context.Products.CountAsync(x => x.Name == name);
    }

    private static string Name() => $"unit-aborted-{Guid.NewGuid()}";
    private static ProductAddedEvent Event() => new()
    {
        Id = 1, Name = "unit-aborted", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New()
    };
}
