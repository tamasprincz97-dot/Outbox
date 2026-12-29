using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
// attempt. Each SavesOnce case must end with exactly one business row and one event row, and no exception. The Wakes cases
// check the signal to the dispatcher after a rolled-back save, also without a strategy.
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

    // The save of the second attempt has no pending event left: EF inserts the row of the first one again. The commit that
    // stores it must still wake the dispatcher, and only that one.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Interceptor_AttemptsLostBeforeTheirCommit_WakesOnceWhenTheEventIsStored(int lost)
    {
        var (messageId, attempts) = (OutboxMessageIds.New(), 0);
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        await using var db = Retrying(Interceptor(notifier), new KillBeforeCommit(KillAsync, lost));
        db.Products.Add(new Product { Name = $"wake-{Guid.NewGuid()}" });
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));

        await db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(db,
            (context, ct) =>
            {
                attempts++;
                return context.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            },
            (context, ct) => context.OutboxMessages.AsNoTracking().AnyAsync(m => m.Id == messageId, ct));
        db.ChangeTracker.AcceptAllChanges();

        Assert.Equal(lost + 1, attempts);
        Assert.Equal([1L], notifier.StoredAtSignal);
    }

    public enum Repeat
    {
        OwnTransaction, EFTransaction, OnlyTheEvent, CommitWithInsert, AcceptingTheChanges, AfterAnotherCommit, RowsMadeAddedAgain,
        AfterASecondSave, AfterAnAnsweredSave, WithANewEvent,
    }

    public static TheoryData<Repeat, bool> Repeats()
    {
        var data = new TheoryData<Repeat, bool>();
        foreach (var repeat in Enum.GetValues<Repeat>()) { data.Add(repeat, false); data.Add(repeat, true); }
        return data;
    }

    // The same without a strategy: the caller rolls back and repeats the save, in one of the ways that EF allows. EF begins no
    // transaction of its own for one single insert, nor for inserts under UseCommitWithInsert.
    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task Interceptor_SaveRepeatedAfterARollback_WakesOnceWhenTheEventIsStored(Repeat repeat, bool sync)
    {
        var messageId = OutboxMessageIds.New();
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        var answering = new AnsweringInterceptor();
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o =>
        {
            o.UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString).AddInterceptors(Interceptor(notifier), answering);
            if (repeat == Repeat.CommitWithInsert) o.UseCommitWithInsert();
        });
        if (repeat != Repeat.OnlyTheEvent) db.Products.Add(new Product { Name = $"wake-{Guid.NewGuid()}" });
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));

        var accepted = repeat is Repeat.RowsMadeAddedAgain or Repeat.AfterASecondSave;
        await using (var first = await db.Database.BeginTransactionAsync())
        {
            await SaveAsync(accepted);
            if (repeat == Repeat.AfterASecondSave)
            {
                db.Products.Add(new Product { Name = $"second-{Guid.NewGuid()}" });
                await SaveAsync(accepted);
            }
            await first.RollbackAsync();
        }
        if (accepted)
        {
            foreach (var entry in db.ChangeTracker.Entries().ToList()) entry.State = EntityState.Added;
        }
        if (repeat == Repeat.AfterAnotherCommit)
        {
            await using var other = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SELECT 1");
            await other.CommitAsync();
        }
        if (repeat == Repeat.AfterAnAnsweredSave)
        {
            // Another interceptor answers this save, so it writes nothing.
            answering.Answers = true;
            Assert.Equal(0, await SaveAsync(accept: false));
            answering.Answers = false;
        }
        if (repeat == Repeat.WithANewEvent) OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(OutboxMessageIds.New()));
        Assert.Empty(notifier.StoredAtSignal);

        var own = repeat is not (Repeat.EFTransaction or Repeat.OnlyTheEvent or Repeat.CommitWithInsert or Repeat.WithANewEvent);
        await using (var second = own ? await db.Database.BeginTransactionAsync() : null)
        {
            await SaveAsync(accept: repeat == Repeat.AcceptingTheChanges);
            if (second is not null)
            {
                Assert.Empty(notifier.StoredAtSignal);
                if (sync) second.Commit(); else await second.CommitAsync();
            }
        }
        Assert.Equal([1L], notifier.StoredAtSignal);

        // Accepted or not, the row is not inserted by a later save, so that one wakes nobody.
        db.ChangeTracker.AcceptAllChanges();
        db.Products.Add(new Product { Name = $"later-{Guid.NewGuid()}" });
        await db.SaveChangesAsync();
        Assert.Equal([1L], notifier.StoredAtSignal);

        Task<int> SaveAsync(bool accept) => sync ? Task.FromResult(db.SaveChanges(accept)) : db.SaveChangesAsync(accept);
    }

    // An interceptor registered after the library's one can answer the repeat with any number. After a save that keeps the rows
    // Added on purpose EF gives no sign of who produced the number, so a number above 0 may wake the dispatcher for nothing. The
    // save that then writes the event must wake it in any case.
    [Theory]
    [CombinatorialAnswers]
    public async Task Interceptor_RepeatThatAnotherInterceptorAnswered_TheSaveThatWritesTheEventWakes(int answer, bool accept, bool inTransaction, bool firstSave)
    {
        var messageId = OutboxMessageIds.New();
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        var answering = new AnsweringInterceptor { Answer = answer };
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString).AddInterceptors(Interceptor(notifier), answering));
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
        if (!firstSave)
        {
            await using var first = await db.Database.BeginTransactionAsync();
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
            await first.RollbackAsync();
        }

        answering.Answers = true;
        await using (var second = inTransaction ? await db.Database.BeginTransactionAsync() : null)
        {
            Assert.Equal(answer, await db.SaveChangesAsync(accept));
            if (second is not null) await second.CommitAsync();
        }
        answering.Answers = false;
        if (answer == 0) Assert.Empty(notifier.StoredAtSignal);
        notifier.StoredAtSignal.Clear();

        await db.SaveChangesAsync();
        Assert.Equal([1L], notifier.StoredAtSignal);

        db.Products.Add(new Product { Name = $"later-{Guid.NewGuid()}" });
        await db.SaveChangesAsync();
        Assert.Equal([1L], notifier.StoredAtSignal);
    }

    private sealed class CombinatorialAnswersAttribute : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
            from answer in new[] { 0, 1 }
            from accept in new[] { true, false }
            from inTransaction in new[] { true, false }
            from firstSave in new[] { true, false }
            select new object[] { answer, accept, inTransaction, firstSave };
    }

    // A rolled-back save that the caller gives up is no reason to wake the dispatcher, whatever the context commits later, also
    // when a repeat of it failed first.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task Interceptor_RolledBackSaveGivenUp_WakesNobody(bool accept, bool afterAFailedRepeat, bool byAccepting)
    {
        var messageId = OutboxMessageIds.New();
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString).AddInterceptors(Interceptor(notifier)));
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
        await using (var first = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync(accept);
            await first.RollbackAsync();
        }
        if (afterAFailedRepeat)
        {
            await using var second = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("SELECT 1/0"));
            await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync(accept));
        }
        if (byAccepting) db.ChangeTracker.AcceptAllChanges(); else db.ChangeTracker.Clear();

        for (var i = 0; i < 2; i++)
        {
            await using var later = await db.Database.BeginTransactionAsync();
            db.Products.Add(new Product { Name = $"later-{Guid.NewGuid()}" });
            await db.SaveChangesAsync();
            await later.CommitAsync();
        }

        Assert.Empty(notifier.StoredAtSignal);
    }

    // The caller may repeat a part of a rolled-back save, whichever events it leaves out.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Interceptor_RepeatWithoutOneOfTheEvents_WakesForTheOthers(int leftOut)
    {
        Guid[] ids = [OutboxMessageIds.New(), OutboxMessageIds.New(), OutboxMessageIds.New()];
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, ids[(leftOut + 1) % 3]);
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString).AddInterceptors(Interceptor(notifier)));
        foreach (var id in ids) OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(id));
        await using (var first = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
            await first.RollbackAsync();
        }

        db.ChangeTracker.Entries<OutboxMessageEntity>().Single(entry => entry.Entity.Id == ids[leftOut]).State = EntityState.Detached;
        await db.SaveChangesAsync();

        await using var read = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        Assert.Equal(2, await read.OutboxMessages.CountAsync(x => ids.Contains(x.Id)));
        Assert.Equal([1L], notifier.StoredAtSignal);
    }

    // EF does not end an ambient transaction, so nothing tells the interceptor that it was rolled back.
    [Fact]
    public async Task Interceptor_SaveRepeatedAfterAnAmbientRollback_WakesWhenTheEventIsStored()
    {
        var messageId = OutboxMessageIds.New();
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString).AddInterceptors(Interceptor(notifier)));
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
        Assert.Empty(notifier.StoredAtSignal);

        await db.SaveChangesAsync();

        Assert.Equal([1L], notifier.StoredAtSignal);
    }

    // A System.Transactions transaction wakes the dispatcher once, after its commit, for any number of saves and contexts.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Interceptor_InASystemTransaction_SignalsOnceAfterItsCommit(bool enlisted, bool commit)
    {
        var messageId = OutboxMessageIds.New();
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        var interceptor = Interceptor(notifier);
        using var transaction = new System.Transactions.CommittableTransaction();
        foreach (var id in new[] { messageId, OutboxMessageIds.New() })
        {
            // A clone for each context: the same transaction, another object.
            using var clone = transaction.DependentClone(System.Transactions.DependentCloneOption.BlockCommitUntilComplete);
            using (var scope = enlisted ? null : new System.Transactions.TransactionScope(clone, System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
                    .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString).AddInterceptors(interceptor));
                if (enlisted)
                {
                    await db.Database.OpenConnectionAsync();
                    System.Transactions.TransactionsDatabaseFacadeExtensions.EnlistTransaction(db.Database, clone);
                }
                OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(id));
                await db.SaveChangesAsync();
                OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(OutboxMessageIds.New()));
                await db.SaveChangesAsync();
                scope?.Complete();
            }
            clone.Complete();
            // Two enlisted contexts would need two connections, so a prepared transaction.
            if (enlisted) break;
        }
        Assert.Empty(notifier.StoredAtSignal);

        if (commit) transaction.Commit(); else transaction.Rollback();

        Assert.Equal(commit ? [1L] : [], notifier.StoredAtSignal);
    }

    // One signal for the transaction also with two interceptors on one notifier. Another notifier, as of a second host in the
    // process, gets its own.
    [Fact]
    public async Task Interceptor_TwoInterceptorsInATransactionScope_SignalEachNotifierOnce()
    {
        var (first, second) = (OutboxMessageIds.New(), OutboxMessageIds.New());
        var shared = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, first);
        var other = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, second);
        using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            foreach (var (interceptor, id) in new[] { (Interceptor(shared), first), (Interceptor(shared), OutboxMessageIds.New()), (Interceptor(other), second) })
            {
                await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
                    .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString).AddInterceptors(interceptor));
                OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(id));
                await db.SaveChangesAsync();
            }
            scope.Complete();
        }

        Assert.Equal([1L], shared.StoredAtSignal);
        Assert.Equal([1L], other.StoredAtSignal);
    }

    // After an inner RequiresNew scope the outer one is current when the inner one completes. A connection that the notifier
    // opens there must not join it: with the outer scope's own connection that makes two, and its commit fails.
    [Fact]
    public async Task Interceptor_InAnInnerRequiresNewScope_SignalsOutsideTheOuterOne()
    {
        var messageId = OutboxMessageIds.New();
        var connectionString = fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var notifier = new StoredNotifier(connectionString, messageId);
        using (var outer = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var held = new NpgsqlConnection(connectionString);
            await held.OpenAsync();
            using (var inner = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.RequiresNew,
                System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
                    .UseNpgsql(connectionString).AddInterceptors(Interceptor(notifier)));
                OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
                await db.SaveChangesAsync();
                inner.Complete();
            }
            Assert.Equal([1L], notifier.StoredAtSignal);
            outer.Complete();
        }
    }

    // A connection with Enlist=false does not join the scope, so its save is stored at once and signals at once.
    [Fact]
    public async Task Interceptor_NotEnlistedInAnOpenScope_SignalsAtTheSave()
    {
        var messageId = OutboxMessageIds.New();
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        var notEnlisted = new NpgsqlConnectionStringBuilder(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString) { Enlist = false };
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
                .UseNpgsql(notEnlisted.ConnectionString).AddInterceptors(Interceptor(notifier)));
            OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
            await db.SaveChangesAsync();
            Assert.Equal([1L], notifier.StoredAtSignal);
        }

        Assert.Equal([1L], notifier.StoredAtSignal);
    }

    // Transaction.Current throws after scope.Complete() while the scope is still open, and the interceptor reads no transaction
    // there. A save with nothing to store, such as the last save of a unit of work, works. A save that does store an event
    // there throws when its connection enlists, from EF's own connection: the scope cannot take more work, and the event stays
    // pending for the context's next save. A connection with Enlist=false does not join the scope, so that save works.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Interceptor_SaveAfterTheScopeIsComplete_ThrowsOnlyWithAnEnlistedEvent(bool withNotifier, bool enlist)
    {
        var messageId = OutboxMessageIds.New();
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString)
            { Enlist = enlist }.ConnectionString;
        // The test notifier opens a connection; with Enlist=false it can do that in the completed scope too.
        var notifier = new StoredNotifier(connectionString, messageId);
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(connectionString).AddInterceptors(Interceptor(withNotifier ? notifier : null)));
        var late = OutboxMessageIds.New();
        using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
            await db.SaveChangesAsync();
            scope.Complete();

            Assert.Equal(0, await db.SaveChangesAsync());

            OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(late));
            if (enlist)
                Assert.Contains("TransactionScope", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync())).Message,
                    StringComparison.Ordinal);
            else
                await db.SaveChangesAsync();
        }
        // Without enlistment both saves signal at once; the notifier counts the first event only.
        Assert.Equal(withNotifier ? enlist ? [1L] : [1L, 1L] : [], notifier.StoredAtSignal);

        await db.SaveChangesAsync();

        await using var check = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        Assert.Equal(2, await check.OutboxMessages.CountAsync(x => x.Id == messageId || x.Id == late));
    }

    // An interceptor after the outbox one saves the same context inside a completed scope and swallows the error. The nested
    // save reads no transaction there, so it fails on EF's own connection inside EF's failure path, which keeps the rows of the
    // outer save: that save still stores its row and its event.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interceptor_NestedSaveInACompletedScope_LeavesTheOuterSaveWhole(bool withNotifier)
    {
        var messageId = OutboxMessageIds.New();
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        var nested = new NestedSaveInACompletedScope();
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString)
            .AddInterceptors(Interceptor(withNotifier ? notifier : null), nested));
        var name = $"outer-{Guid.NewGuid()}";
        db.Products.Add(new Product { Name = name });
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));

        await db.SaveChangesAsync();

        Assert.IsType<InvalidOperationException>(nested.Error);
        Assert.Equal(withNotifier ? [1L] : [], notifier.StoredAtSignal);
        await using var check = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        Assert.Equal(1, await check.OutboxMessages.CountAsync(x => x.Id == messageId));
        Assert.Equal(1, await check.Products.CountAsync(x => x.Name == name));
    }

    // Nested saves of the same context, at one or two levels, each in its own scope, with their errors swallowed. Each save
    // that can still write the rows keeps its own transaction: when a nested save ends without writing, the save around it
    // signals for its own transaction, at once when it has none, and never after a rollback. A case names the outer save
    // ("scope" commits, "rollback" does not, "none" has no scope) and then each level (see NestedSaves.Parse). Before and
    // after: what the notifier read at each signal before the outer scope ends and after it.
    public static TheoryData<string, bool, bool> NestedSaveCases()
    {
        var data = new TheoryData<string, bool, bool>();
        foreach (var (name, sync, withNotifier) in
            from name in NestedSaveExpectations.Keys from sync in new[] { false, true } from withNotifier in new[] { true, false }
            select (name, sync, withNotifier))
        {
            data.Add(name, sync, withNotifier);
        }
        return data;
    }

    private static readonly Dictionary<string, (long[] Before, long[] After, int Rows)> NestedSaveExpectations = new()
    {
        ["scope/completed"] = ([], [1], 1),
        ["rollback/completed"] = ([], [], 0),
        ["none/completed"] = ([1], [1], 1),
        ["none/fail"] = ([1], [1], 1),
        ["scope/new-fail"] = ([], [1], 1),
        ["scope/new-ok"] = ([1], [1], 1),
        ["scope/new-answered"] = ([], [1], 1),
        ["scope/new-fail/completed"] = ([], [1], 1),
        ["rollback/new-fail/completed"] = ([], [], 0),
        ["scope/new-ok/completed"] = ([1], [1], 1),
        ["none/new-fail/completed"] = ([1], [1], 1),
        ["scope/new-throw"] = ([], [1], 1),
        ["scope/suppress-throw"] = ([], [1], 1),
        ["scope/completed-throw"] = ([], [1], 1),
        ["rollback/new-throw"] = ([], [], 0),
        ["rollback/suppress-throw"] = ([], [], 0),
        ["rollback/completed-throw"] = ([], [], 0),
        ["none/new-throw"] = ([1], [1], 1),
        ["none/suppress-throw"] = ([1], [1], 1),
        ["scope/new-fail/suppress-throw"] = ([], [1], 1),
        ["scope/new-ok/new-throw"] = ([1], [1], 1),
    };

    [Theory]
    [MemberData(nameof(NestedSaveCases))]
    public async Task Interceptor_NestedSaveThatEndsWithoutWriting_TheSaveAroundItSignalsForItsOwnTransaction(string name, bool sync,
        bool withNotifier)
    {
        var (before, after, rows) = NestedSaveExpectations[name];
        var messageId = OutboxMessageIds.New();
        var connectionString = fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;
        // Not enlisted, so it reads what is committed, whichever scope is current at the signal.
        var notifier = new StoredNotifier(new NpgsqlConnectionStringBuilder(connectionString) { Enlist = false }.ConnectionString, messageId);
        var answering = new AnsweringInterceptor();
        var nested = new NestedSaves(name, answering);
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(connectionString).AddInterceptors(answering, Interceptor(withNotifier ? notifier : null), nested));
        var outer = name.Split('/')[0];
        var productName = $"nested-{Guid.NewGuid()}";
        using (var scope = outer == "none" ? null
            : new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            db.Products.Add(new Product { Name = productName });
            OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
            if (sync) db.SaveChanges(); else await db.SaveChangesAsync();
            nested.AssertEachLevelEnded();
            Assert.Equal(withNotifier ? before : [], notifier.StoredAtSignal);
            if (outer == "scope") scope!.Complete();
        }
        Assert.Equal(withNotifier ? after : [], notifier.StoredAtSignal);
        await using var check = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        Assert.Equal(rows, await check.OutboxMessages.CountAsync(x => x.Id == messageId));
        Assert.Equal(rows, await check.Products.CountAsync(x => x.Name == productName));
    }

    // A nested save that throws before EF's try, in an enlisted System.Transactions transaction or in a scope without async
    // flow that the whole save runs in synchronously: the save around it signals once, after its own transaction committed,
    // and not at all after a rollback. Its row and its event are both stored, or neither.
    [Theory]
    [InlineData("enlisted", "new-throw", true)]
    [InlineData("enlisted", "suppress-throw", true)]
    [InlineData("enlisted", "suppress-throw", false)]
    [InlineData("noflow", "new-throw", true)]
    [InlineData("noflow", "suppress-throw", true)]
    [InlineData("noflow", "completed-throw", true)]
    [InlineData("noflow", "suppress-throw", false)]
    public async Task Interceptor_NestedSaveThatThrowsBeforeEFsTry_TheSaveAroundItSignalsAfterItsOwnCommit(string outer, string level,
        bool commit)
    {
        var messageId = OutboxMessageIds.New();
        var connectionString = fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var notifier = new StoredNotifier(new NpgsqlConnectionStringBuilder(connectionString) { Enlist = false }.ConnectionString, messageId);
        var nested = new NestedSaves($"x/{level}");
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(connectionString).AddInterceptors(Interceptor(notifier), nested));
        var productName = $"nested-{Guid.NewGuid()}";
        if (outer == "enlisted")
        {
            using var transaction = new System.Transactions.CommittableTransaction();
            db.Database.OpenConnection();
            System.Transactions.TransactionsDatabaseFacadeExtensions.EnlistTransaction(db.Database, transaction);
            db.Products.Add(new Product { Name = productName });
            OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
            await db.SaveChangesAsync();
            nested.AssertEachLevelEnded();
            Assert.Empty(notifier.StoredAtSignal);
            if (commit) transaction.Commit(); else transaction.Rollback();
        }
        else
        {
            await Task.Run(() =>
            {
                using var scope = new System.Transactions.TransactionScope();
                db.Products.Add(new Product { Name = productName });
                OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
                db.SaveChanges();
                nested.AssertEachLevelEnded();
                Assert.Empty(notifier.StoredAtSignal);
                if (commit) scope.Complete();
            });
        }
        Assert.Equal(commit ? [1L] : [], notifier.StoredAtSignal);
        var rows = commit ? 1 : 0;
        await using var check = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        Assert.Equal(rows, await check.OutboxMessages.CountAsync(x => x.Id == messageId));
        Assert.Equal(rows, await check.Products.CountAsync(x => x.Name == productName));
    }

    // A transaction that the context was enlisted in and that is disposed before the save ends cannot take the handler. The
    // save still succeeds, and it signals at once: its rows may be committed, and a needless wake costs one empty poll.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interceptor_EnlistedTransactionDisposedBeforeTheSaveEnds_SignalsAndTheSaveSucceeds(bool sync)
    {
        var messageId = OutboxMessageIds.New();
        var connectionString = fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var notifier = new StoredNotifier(connectionString, messageId);
        var enlisted = new System.Transactions.CommittableTransaction();
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(connectionString).AddInterceptors(new CommitAndDisposeWhenSaved(enlisted), Interceptor(notifier)));
        await db.Database.OpenConnectionAsync();
        System.Transactions.TransactionsDatabaseFacadeExtensions.EnlistTransaction(db.Database, enlisted);
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));

        if (sync) db.SaveChanges(); else await db.SaveChangesAsync();

        Assert.Equal([1L], notifier.StoredAtSignal);
    }

    // Registered before the outbox interceptor, so its SavedChanges runs first: the transaction has ended and is disposed then.
    private sealed class CommitAndDisposeWhenSaved(System.Transactions.CommittableTransaction transaction) : SaveChangesInterceptor
    {
        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            transaction.Commit();
            transaction.Dispose();
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(SavedChanges(eventData, result));
    }

    /// <summary>
    /// Saves the same context again from SavingChanges, one level per part of the case name after the first, each in its own
    /// scope, and keeps each level's error. "completed": a Required scope completed before the save, which then cannot enlist.
    /// "fail": a Required scope, and the save's first command throws. "new-fail", "new-ok", "new-answered": a RequiresNew
    /// scope whose save fails in its first command, writes, or is answered by the earlier <see cref="AnsweringInterceptor"/>.
    /// "new-throw", "suppress-throw", "completed-throw": a RequiresNew, Suppress or completed Required scope whose save throws in
    /// this interceptor's SavingChanges, after the outbox interceptor's and before EF's try, so EF calls nothing back.
    /// A level whose save ends without an error completes its scope. <paramref name="pause"/> passes before the first nested
    /// save, inside the outer one.
    /// </summary>
    internal sealed class NestedSaves(string name, SaveChangesInterceptor? answering = null, TimeSpan pause = default)
        : SaveChangesInterceptor, IDbCommandInterceptor
    {
        private readonly (System.Transactions.TransactionScopeOption Scope, bool CompleteFirst, bool Fail, bool Answer, bool Throw)[] _levels =
            [.. name.Split('/').Skip(1).Select(Parse)];
        private readonly Exception?[] _errors = new Exception?[name.Split('/').Length - 1];
        private readonly bool[] _ended = new bool[name.Split('/').Length - 1];
        private int _depth;

        private static (System.Transactions.TransactionScopeOption, bool, bool, bool, bool) Parse(string level) => level switch
        {
            "completed" => (System.Transactions.TransactionScopeOption.Required, true, false, false, false),
            "fail" => (System.Transactions.TransactionScopeOption.Required, false, true, false, false),
            "new-fail" => (System.Transactions.TransactionScopeOption.RequiresNew, false, true, false, false),
            "new-ok" => (System.Transactions.TransactionScopeOption.RequiresNew, false, false, false, false),
            "new-answered" => (System.Transactions.TransactionScopeOption.RequiresNew, false, false, true, false),
            "new-throw" => (System.Transactions.TransactionScopeOption.RequiresNew, false, false, false, true),
            "suppress-throw" => (System.Transactions.TransactionScopeOption.Suppress, false, false, false, true),
            "completed-throw" => (System.Transactions.TransactionScopeOption.Required, true, false, false, true),
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, null),
        };

        /// <summary>Every level ran, and failed exactly where the case says.</summary>
        public void AssertEachLevelEnded()
        {
            for (var i = 0; i < _levels.Length; i++)
            {
                Assert.True(_ended[i], $"Level {i} did not run.");
                Assert.Equal(_levels[i].CompleteFirst || _levels[i].Fail || _levels[i].Throw, _errors[i] is not null);
            }
        }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            ThrowIfThisLevelThrows();
            if (_depth < _levels.Length) Run(eventData.Context!, async: false).GetAwaiter().GetResult();
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ThrowIfThisLevelThrows();
            if (_depth < _levels.Length) await Run(eventData.Context!, async: true);
            return result;
        }

        // A level's own save runs while the depth is that level's plus one.
        private void ThrowIfThisLevelThrows()
        {
            if (_depth > 0 && _levels[_depth - 1].Throw) throw new InvalidOperationException("Injected throw before EF's try.");
        }

        // Synchronous throughout when async is false.
        private async Task Run(DbContext context, bool async)
        {
            var level = _depth;
            var (option, completeFirst, _, answer, _) = _levels[level];
            if (level == 0 && pause > TimeSpan.Zero)
            {
                if (async) await Task.Delay(pause); else Thread.Sleep(pause);
            }
            _depth++;
            try
            {
                using var scope = new System.Transactions.TransactionScope(option, System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
                if (completeFirst) scope.Complete();
                if (answer) ((AnsweringInterceptor)answering!).Answers = true;
                try
                {
                    if (async) await context.SaveChangesAsync(); else context.SaveChanges();
                }
                catch (Exception e)
                {
                    _errors[level] = e;
                }
                finally
                {
                    if (answer) ((AnsweringInterceptor)answering!).Answers = false;
                }
                if (_errors[level] is null && !completeFirst) scope.Complete();
                _ended[level] = true;
            }
            finally
            {
                _depth--;
            }
        }

        // The commands of a level's own save run while the depth is that level's plus one.
        public InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result) =>
            _depth > 0 && _levels[_depth - 1].Fail ? throw new InvalidOperationException("Injected failure of a nested save's command.") : result;

        public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(ReaderExecuting(command, eventData, result));
    }

    // Once per outer save: completes a scope, saves the same context in it and keeps the error.
    private sealed class NestedSaveInACompletedScope : SaveChangesInterceptor
    {
        private bool _inside;
        public Exception? Error { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_inside) return result;
            _inside = true;
            try
            {
                using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
                scope.Complete();
                await eventData.Context!.SaveChangesAsync(cancellationToken);
            }
            catch (InvalidOperationException e)
            {
                Error = e;
            }
            finally
            {
                _inside = false;
            }
            return result;
        }
    }

    // A scope without async flow is current only on its thread, and a blocking wait on SaveChangesAsync ends the save on
    // another one. The save still signals after the scope, and the same context saved later outside it signals at once.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interceptor_BlockingAsyncSaveInADefaultScope_SignalsOnlyAfterItsEnd(bool commit)
    {
        var messageId = OutboxMessageIds.New();
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, messageId);
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString)
            .AddInterceptors(Interceptor(notifier), new YieldAfterCommand()));
        await Task.Run(() =>
        {
            using var scope = new System.Transactions.TransactionScope();
            OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(messageId));
            db.SaveChangesAsync().GetAwaiter().GetResult();
            Assert.Empty(notifier.StoredAtSignal);
            if (commit) scope.Complete();
        });
        Assert.Equal(commit ? [1L] : [], notifier.StoredAtSignal);

        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(OutboxMessageIds.New()));
        await db.SaveChangesAsync();

        Assert.Equal(commit ? [1L, 1L] : [0L], notifier.StoredAtSignal);
    }

    // Lets the rest of the save run on another thread: the blocked caller cannot take the continuation.
    internal sealed class YieldAfterCommand : DbCommandInterceptor
    {
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return result;
        }
    }

    // A long-lived context must not hold the content of rows that the application no longer tracks, committed or rolled back.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Interceptor_SavedRowThatIsNoLongerTracked_IsNotKeptByTheNextSave(bool clear, bool rolledBack)
    {
        using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(o => o
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString)
            .AddInterceptors(Interceptor(new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, Guid.Empty))));
        var row = SaveAnEventAndForgetItsRow(db, clear, rolledBack);
        db.Products.Add(new Product { Name = $"later-{Guid.NewGuid()}" });
        db.SaveChanges();
        for (var i = 0; i < 3 && row.IsAlive; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        GC.KeepAlive(db);
        Assert.False(row.IsAlive, "The next save keeps the outbox row alive.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference SaveAnEventAndForgetItsRow(FirstMicroserviceDbContext db, bool clear, bool rolledBack)
    {
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(OutboxMessageIds.New()));
        using (var transaction = rolledBack ? db.Database.BeginTransaction() : null)
        {
            db.SaveChanges();
            transaction?.Rollback();
        }
        var entry = Assert.Single(db.ChangeTracker.Entries<OutboxMessageEntity>());
        if (clear) db.ChangeTracker.Clear(); else entry.State = EntityState.Detached;
        return new WeakReference(entry.Entity);
    }

    // A pooled context forgets it with its lease, also when the next lease commits without a save.
    [Fact]
    public async Task Interceptor_RolledBackSave_DoesNotWakeForTheNextLease()
    {
        var notifier = new StoredNotifier(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString, OutboxMessageIds.New());
        var pool = new PooledDbContextFactory<FirstMicroserviceDbContext>(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(fixture.TestDbInDocker.TestDbContextFactory.ConnectionString).AddInterceptors(Interceptor(notifier)).Options, poolSize: 1);
        var first = pool.CreateDbContext();
        await using (var transaction = await first.Database.BeginTransactionAsync())
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(first, Event(OutboxMessageIds.New()));
            await first.SaveChangesAsync();
            await transaction.RollbackAsync();
        }
        await first.DisposeAsync();

        await using var second = pool.CreateDbContext();
        Assert.Same(first, second);
        await using (var transaction = await second.Database.BeginTransactionAsync())
        {
            await second.Database.ExecuteSqlRawAsync("SELECT 1");
            await transaction.CommitAsync();
        }

        Assert.Empty(notifier.StoredAtSignal);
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

    internal static OutboxSaveChangesInterceptor Interceptor(IOutboxNotifier? notifier = null) =>
        new(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier: notifier);

    internal static ProductAddedEvent Event(Guid id) =>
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

    // Reads at each signal, from another connection, how many rows of the event are stored.
    private sealed class AnsweringInterceptor : SaveChangesInterceptor
    {
        public bool Answers { get; set; }
        public int Answer { get; init; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
            Answers ? InterceptionResult<int>.SuppressWithResult(Answer) : result;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(SavingChanges(eventData, result));
    }

    internal sealed class StoredNotifier(string connectionString, Guid id) : IOutboxNotifier
    {
        public List<long> StoredAtSignal { get; } = [];

        public void SignalNewMessages()
        {
            using var connection = new NpgsqlConnection(connectionString);
            connection.Open();
            using var command = new NpgsqlCommand($"SELECT count(*) FROM {TestLayout.Tables.FirstInsert} WHERE id = $1", connection);
            command.Parameters.Add(new() { Value = id });
            StoredAtSignal.Add((long)command.ExecuteScalar()!);
        }

        public ValueTask WaitAsync(CancellationToken ct) => ValueTask.CompletedTask;
    }

    // Ends the connection of the first attempts just before their COMMIT, so the transaction is rolled back.
    private sealed class KillBeforeCommit(Func<NpgsqlConnection, CancellationToken, Task> kill, int times = 1) : DbTransactionInterceptor
    {
        private int _done;

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
        {
            if (_done++ >= times) return result;
            await kill((NpgsqlConnection)transaction.Connection!, ct);
            return result;
        }
    }

    /// <summary>
    /// A save outside any transaction leaves its frame behind when a later interceptor's SavingChanges throws, or is still
    /// open around a nested save. A blocking save in a scope without async flow then ends on a thread with no current
    /// transaction: it must still signal for its scope, after the commit and not after a rollback.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Interceptor_BlockingSaveInAScopeWithoutAsyncFlow_BesideASaveWithoutTransaction_SignalsAfterTheCommitOnly(
        bool nested, bool commit)
    {
        var id = OutboxMessageIds.New();
        var connectionString = fixture.TestDbInDocker.TestDbContextFactory.ConnectionString;
        var notifier = new StoredNotifier(connectionString, id);
        var inside = -1;
        void SaveInAScope(DbContext context)
        {
            using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.RequiresNew);
            context.SaveChangesAsync().GetAwaiter().GetResult();
            inside = notifier.StoredAtSignal.Count;
            if (commit) scope.Complete();
        }
        await using var db = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext(options => options
            .UseNpgsql(connectionString)
            .AddInterceptors(Interceptor(notifier), new YieldAfterCommand(), new OnceInSavingChanges(context => nested
                ? Task.Run(() => SaveInAScope(context))
                : throw new InvalidOperationException("validation"))));
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(id));

        if (nested) await db.SaveChangesAsync();
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            await Task.Run(() => SaveInAScope(db));
        }

        Assert.Equal(0, inside);
        Assert.Equal(commit ? [1L] : [], notifier.StoredAtSignal);
        await using var check = fixture.TestDbInDocker.TestDbContextFactory.CreateDbContext();
        Assert.Equal(commit ? 1 : 0, await check.OutboxMessages.CountAsync(row => row.Id == id));
    }

    /// <summary>Runs <paramref name="run"/> in the first SavingChanges only.</summary>
    private sealed class OnceInSavingChanges(Func<DbContext, Task> run) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (_done) return result;
            _done = true;
            await run(eventData.Context!);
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
