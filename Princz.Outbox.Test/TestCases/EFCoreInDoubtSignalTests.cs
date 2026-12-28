using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>A server that allows prepared transactions, so a System.Transactions transaction can hold a second resource.</summary>
public sealed class PreparedTransactionsDbInDockerFixture : TestDbInDockerFixture
{
    protected override PostgreSqlBuilder Configure(PostgreSqlBuilder builder) => builder.WithCommand("-c", "max_prepared_transactions=10");
}

public sealed class EFCoreInDoubtSignalTests(PreparedTransactionsDbInDockerFixture fixture) : IClassFixture<PreparedTransactionsDbInDockerFixture>
{
    // A commit whose answer was lost may have stored the rows, so it signals like a commit. Only Aborted gives no signal.
    [Fact]
    public async Task Interceptor_InATransactionThatEndsInDoubt_Signals()
    {
        var connectionString = fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var notifier = new EFCoreRetryTests.StoredNotifier(connectionString, OutboxMessageIds.New());
        using var transaction = new CommittableTransaction();
        transaction.EnlistDurable(Guid.NewGuid(), new LosesTheAnswer(), EnlistmentOptions.None);
        using (var scope = new TransactionScope(transaction, TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
                .UseNpgsql(connectionString).AddInterceptors(EFCoreRetryTests.Interceptor(notifier)));
            OutboxSaveChangesInterceptor.AddPendingMessage(db, EFCoreRetryTests.Event(OutboxMessageIds.New()));
            await db.SaveChangesAsync();
            scope.Complete();
        }
        Assert.Empty(notifier.StoredAtSignal);

        try
        {
            Assert.Throws<TransactionInDoubtException>(transaction.Commit);
            Assert.Single(notifier.StoredAtSignal);
        }
        finally
        {
            // The prepared transaction of the connection, if Npgsql left it.
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var prepared = new NpgsqlCommand("SELECT gid FROM pg_prepared_xacts", connection);
            var gids = new List<string>();
            await using (var reader = await prepared.ExecuteReaderAsync())
                while (await reader.ReadAsync()) gids.Add(reader.GetString(0));
            foreach (var gid in gids)
            {
                await using var rollback = new NpgsqlCommand($"ROLLBACK PREPARED '{gid}'", connection);
                await rollback.ExecuteNonQueryAsync();
            }
        }
    }

    // The second resource of the transaction, whose commit loses its answer.
    private sealed class LosesTheAnswer : ISinglePhaseNotification
    {
        public void SinglePhaseCommit(SinglePhaseEnlistment singlePhaseEnlistment) => singlePhaseEnlistment.InDoubt();
        public void Prepare(PreparingEnlistment preparingEnlistment) => preparingEnlistment.Prepared();
        public void Commit(Enlistment enlistment) => enlistment.Done();
        public void Rollback(Enlistment enlistment) => enlistment.Done();
        public void InDoubt(Enlistment enlistment) => enlistment.Done();
    }
}
