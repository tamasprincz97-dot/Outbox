using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// The recipes of "Retrying with EF Core" in docs/guide.md, run under EnableRetryOnFailure with a fault in the first
// attempt. Each case must end with exactly one business row and one event row, and no exception.
public sealed class EFCoreRetryTests(TestDbInDockerFixture fixture) : IClassFixture<TestDbInDockerFixture>
{
    public enum Fault { ConnectionLostBeforeCommit, CommitAnswerLost, CommitAnswerLostAndEventDeleted }

    public static TheoryData<Fault> KeptRowFaults() => [Fault.ConnectionLostBeforeCommit, Fault.CommitAnswerLost];

    // Under a completion mode that deletes published rows, only the transaction status can tell.
    public static TheoryData<Fault> AllFaults() =>
        [Fault.ConnectionLostBeforeCommit, Fault.CommitAnswerLost, Fault.CommitAnswerLostAndEventDeleted];

    [Theory]
    [MemberData(nameof(KeptRowFaults))]
    public async Task Interceptor_WithTheEventRowCheck_SavesOnce(Fault fault)
    {
        var (name, messageId, attempts) = ($"interceptor-row-{Guid.NewGuid()}", OutboxMessageIds.New(), 0);
        await using var db = Retrying(Interceptor(), Inject(fault, messageId));
        db.Products.Add(new Product { Name = name });
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteInTransactionAsync(db,
            (context, ct) =>
            {
                attempts++;
                return context.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            },
            (context, ct) => context.OutboxMessages.AsNoTracking().AnyAsync(m => m.Id == messageId, ct));
        db.ChangeTracker.AcceptAllChanges();

        Assert.Equal(0, await db.SaveChangesAsync());
        await AssertSavedOnceAsync(fault, attempts, name, messageId);
    }

    [Theory]
    [MemberData(nameof(AllFaults))]
    public async Task Interceptor_WithTheTransactionStatusCheck_SavesOnce(Fault fault)
    {
        var (name, messageId, attempts) = ($"interceptor-status-{Guid.NewGuid()}", OutboxMessageIds.New(), 0);
        await using var db = Retrying(Interceptor(), Inject(fault, messageId));
        db.Products.Add(new Product { Name = name });
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));

        string? transactionId = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteInTransactionAsync(db,
            async (context, ct) =>
            {
                attempts++;
                transactionId = null;
                await context.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
                transactionId = await context.Database
                    .SqlQuery<string>($"SELECT pg_current_xact_id()::text AS \"Value\"").SingleAsync(ct);
            },
            (context, ct) => CommittedAsync(context, transactionId, ct));
        db.ChangeTracker.AcceptAllChanges();

        Assert.Equal(0, await db.SaveChangesAsync());
        await AssertSavedOnceAsync(fault, attempts, name, messageId);
    }

    [Theory]
    [MemberData(nameof(KeptRowFaults))]
    public async Task UnitOfWork_WithTheEventRowCheck_SavesOnce(Fault fault)
    {
        var (name, messageId, attempts) = ($"unit-row-{Guid.NewGuid()}", OutboxMessageIds.New(), 0);
        var injected = Inject(fault, messageId);

        await using var strategyContext = Retrying();
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(messageId,
            async (_, messageId, ct) =>
            {
                attempts++;
                var db = Retrying(injected);
                await using var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(db,
                    await db.Database.BeginTransactionAsync(ct), TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
                db.Products.Add(new Product { Name = name });
                unit.AddOutboxMessage(Event(messageId));
                await unit.CommitAsync(ct);
                return true;
            },
            async (_, messageId, ct) => new ExecutionResult<bool>(
                await strategyContext.OutboxMessages.AsNoTracking().AnyAsync(m => m.Id == messageId, ct), true),
            CancellationToken.None);

        await AssertSavedOnceAsync(fault, attempts, name, messageId);
    }

    [Theory]
    [MemberData(nameof(AllFaults))]
    public async Task UnitOfWork_WithTheTransactionStatusCheck_SavesOnce(Fault fault)
    {
        var (name, messageId, attempts) = ($"unit-status-{Guid.NewGuid()}", OutboxMessageIds.New(), 0);
        var injected = Inject(fault, messageId);

        await using var strategyContext = Retrying();
        string? transactionId = null;
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(messageId,
            async (_, messageId, ct) =>
            {
                attempts++;
                transactionId = null;
                var db = Retrying(injected);
                await using var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(db,
                    await db.Database.BeginTransactionAsync(ct), TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
                db.Products.Add(new Product { Name = name });
                unit.AddOutboxMessage(Event(messageId));
                transactionId = await db.Database
                    .SqlQuery<string>($"SELECT pg_current_xact_id()::text AS \"Value\"").SingleAsync(ct);
                await unit.CommitAsync(ct);
                return true;
            },
            async (context, _, ct) => new ExecutionResult<bool>(await CommittedAsync(context, transactionId, ct), true),
            CancellationToken.None);

        await AssertSavedOnceAsync(fault, attempts, name, messageId);
    }

    // The connection is lost before the unit's save, not at its COMMIT: the strategy must see that failure as transient too.
    [Fact]
    public async Task UnitOfWork_ConnectionLostBeforeTheSave_SavesOnce()
    {
        var (name, messageId, attempts) = ($"unit-insert-{Guid.NewGuid()}", OutboxMessageIds.New(), 0);
        await using var strategyContext = Retrying();
        await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            var db = Retrying();
            await using var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(db,
                await db.Database.BeginTransactionAsync(), TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
            db.Products.Add(new Product { Name = name });
            unit.AddOutboxMessage(Event(messageId));
            if (++attempts == 1) await KillAsync((NpgsqlConnection)db.Database.GetDbConnection(), CancellationToken.None);
            await unit.CommitAsync();
        });

        await AssertSavedOnceAsync(Fault.ConnectionLostBeforeCommit, attempts, name, messageId);
    }

    [Fact]
    public async Task UnitOfWorkProvider_CreatedInsideTheStrategy_Commits()
    {
        var id = OutboxMessageIds.New();
        var provider = new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(new Factory(() => Retrying()),
            TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        await using var strategyContext = Retrying();
        await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var unit = await provider.CreateUnitOfWorkAsync();
            unit.AddOutboxMessage(Event(id));
            await unit.CommitAsync();
        });

        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await db.OutboxMessages.CountAsync(x => x.Id == id));
    }

    // The transaction status check of the guide.
    private static async Task<bool> CommittedAsync(DbContext db, string? transactionId, CancellationToken ct)
    {
        if (transactionId is null)
            return false; // The attempt failed before it read the id, so before its COMMIT.
        var status = await db.Database.SqlQuery<string?>($"SELECT pg_xact_status({transactionId}::xid8) AS \"Value\"")
            .SingleAsync(ct);
        return status switch
        {
            "committed" => true,
            "aborted" => false,
            _ => throw new InvalidOperationException($"The outcome of transaction {transactionId} is unknown ({status ?? "NULL"})."),
        };
    }

    private async Task AssertSavedOnceAsync(Fault fault, int attempts, string name, Guid id)
    {
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        var expected = (Attempts: fault == Fault.ConnectionLostBeforeCommit ? 2 : 1, Products: 1,
            Events: fault == Fault.CommitAnswerLostAndEventDeleted ? 0 : 1);
        Assert.Equal(expected, (attempts, await db.Products.CountAsync(x => x.Name == name),
            await db.OutboxMessages.CountAsync(x => x.Id == id)));
    }

    private FirstMicroserviceDbContext Retrying(params IInterceptor[] interceptors) =>
        fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString,
                n => n.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), null))
            .AddInterceptors(interceptors));

    private static OutboxSaveChangesInterceptor Interceptor() => new(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);

    private static ProductAddedEvent Event(Guid id) =>
        new() { Id = 1, Name = "retry", CreationDate = DateTime.UtcNow, OutboxMessageId = id };

    private IInterceptor Inject(Fault fault, Guid id) => fault switch
    {
        Fault.ConnectionLostBeforeCommit => new KillBeforeCommit(KillAsync),
        Fault.CommitAnswerLost => new LoseCommitAnswer(() => Task.CompletedTask),
        // A dispatcher with a deleting completion mode publishes the event before the answer would have arrived.
        _ => new LoseCommitAnswer(async () =>
        {
            await using var other = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
            other.Remove(await other.OutboxMessages.SingleAsync(x => x.Id == id));
            await other.SaveChangesAsync();
        }),
    };

    private async Task KillAsync(NpgsqlConnection victim, CancellationToken ct)
    {
        await using var admin = new NpgsqlConnection(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString);
        await admin.OpenAsync(ct);
        await using var kill = new NpgsqlCommand($"SELECT pg_terminate_backend({victim.ProcessID}, 5000)", admin);
        await kill.ExecuteNonQueryAsync(ct);
    }

    // Ends the first attempt's connection just before its COMMIT, so the transaction is rolled back.
    private sealed class KillBeforeCommit(Func<NpgsqlConnection, CancellationToken, Task> kill) : DbTransactionInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
        {
            if (_done) return result;
            _done = true;
            await kill((NpgsqlConnection)transaction.Connection!, ct);
            return result;
        }
    }

    // The first COMMIT succeeds in the database, but the caller sees a transient connection error instead of its answer.
    private sealed class LoseCommitAnswer(Func<Task> meanwhile) : DbTransactionInterceptor
    {
        private bool _done;

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken ct = default)
        {
            if (_done) return;
            _done = true;
            await meanwhile();
            throw new NpgsqlException("Exception while reading from stream", new IOException("connection reset"));
        }
    }

    private sealed class Factory(Func<FirstMicroserviceDbContext> create) : IDbContextFactory<FirstMicroserviceDbContext>
    {
        public FirstMicroserviceDbContext CreateDbContext() => create();
    }
}
