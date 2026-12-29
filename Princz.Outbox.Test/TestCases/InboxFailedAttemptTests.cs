using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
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
/// What a failed inbox attempt leaves behind. A session whose transaction PostgreSQL aborted must not report success, because
/// PostgreSQL answers its COMMIT with a rollback and no error. And the events of a rolled-back EF attempt must not be stored by
/// the next save on the same context. Runs on the layout OUTBOX_TEST_LAYOUT selects.
/// </summary>
public sealed class InboxFailedAttemptTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private const int ConsumerId = 7_803;

    public static TheoryData<bool, bool> Sessions => new() { { true, false }, { true, true }, { false, false }, { false, true } };

    // The handler catches the error and returns, as it does for a duplicate key it means to ignore.
    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task HandlerSwallowsAnSqlError_TheDeliveryFails_AndTheRedeliveryStoresItsWork(bool directNpgsql, bool group)
    {
        await using var lease = Open(directNpgsql);
        // The second round runs on a connection that has the commit's statements prepared; in the first, preparing them fails.
        for (var round = 0; round < 2; round++)
        {
            var (id, name) = (OutboxMessageIds.New(), Name());

            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await ProcessAsync(lease.Repository, group, id, async session =>
            {
                await InsertAsync(session, name);
                await SwallowAnSqlErrorAsync(session);
            }));

            Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(error.InnerException).SqlState);
            Assert.Equal((0, 0), await CountAsync(id, name));

            // The aborted transaction must not stay on the pooled connection or on the context.
            await ProcessAsync(lease.Repository, group, id, session => InsertAsync(session, name));
            Assert.Equal((1, 1), await CountAsync(id, name));
        }
    }

    // The commit's batch is pooled for the whole process. The second connection has a statement of its own first, so the names
    // that the batch was given on one connection name something else on the other.
    [Fact]
    public async Task DeliveriesOnTwoConnectionsInTurn_AllCommit()
    {
        await using var first = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        await using var second = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        await using (var connection = await second.OpenConnectionAsync())
        {
            await using var other = new NpgsqlCommand("SELECT 42", connection);
            await other.PrepareAsync();
        }

        for (var i = 0; i < 6; i++)
        {
            var (id, name) = (OutboxMessageIds.New(), Name());
            await ProcessAsync(new NpgsqlInboxRepository(i % 2 == 0 ? first : second, schema: TestSchema.Current), group: false, id, session => InsertAsync(session, name));
            Assert.Equal((1, 1), await CountAsync(id, name));
        }
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task HandlerRollsBackToASavepointAfterAnSqlError_TheDeliveryCommits(bool directNpgsql, bool group)
    {
        await using var lease = Open(directNpgsql);
        var (id, name) = (OutboxMessageIds.New(), Name());

        await ProcessAsync(lease.Repository, group, id, async session =>
        {
            await InsertAsync(session, name);
            await session.Transaction.SaveAsync("attempt");
            await SwallowAnSqlErrorAsync(session);
            await session.Transaction.RollbackAsync("attempt");
        });

        Assert.Equal((1, 1), await CountAsync(id, name));
    }

    // Outside a transaction the check and the COMMIT would both succeed, so the Npgsql session must refuse before it sends them.
    // The EF session would also fail in EF's own commit.
    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task HandlerEndsTheTransactionItself_TheDeliveryFails(bool directNpgsql, bool group)
    {
        await using var lease = Open(directNpgsql);
        var (id, name) = (OutboxMessageIds.New(), Name());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ProcessAsync(lease.Repository, group, id, async session =>
        {
            await InsertAsync(session, name);
            await session.Transaction.RollbackAsync();
        }));

        Assert.Equal((0, 0), await CountAsync(id, name));
    }

    // The handler saved by itself, so the session's own save sends nothing that would fail on the aborted transaction.
    [Fact]
    public async Task EfHandlerSavesAndThenSwallowsAnSqlError_TheDeliveryFails()
    {
        await using var context = Context();
        await using var repository = Repository(context);
        var (id, name) = (OutboxMessageIds.New(), Name());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ProcessAsync(repository, group: false, id, async session =>
        {
            context.Products.Add(new Product { Name = name });
            await context.SaveChangesAsync();
            await SwallowAnSqlErrorAsync(session);
        }));

        Assert.Equal((0, 0), await CountAsync(id, name));
    }

    // The session's save has written the rows when this callback runs, so neither its count nor the change tracker tells that the
    // transaction was aborted afterwards. The callback fails only once; the same context takes the redelivery.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallbackAfterTheSaveIgnoresAnSqlError_TheDeliveryFails_AndTheRedeliveryStoresItsWorkOnce(bool group)
    {
        await using var context = Context();
        await using var repository = Repository(context);
        Guid[] ids = group ? [OutboxMessageIds.New(), OutboxMessageIds.New()] : [OutboxMessageIds.New()];
        var (name, message, runs, failures) = (Name(), Event(), 0, 0);
        context.SavedChanges += (_, _) =>
        {
            if (failures++ == 0) Assert.Throws<PostgresException>(() => context.Database.ExecuteSqlRaw("SELECT 1 / 0"));
        };
        Task Handle(IInboxProcessingSession _)
        {
            runs++;
            context.Products.Add(new Product { Name = name });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, message);
            return Task.CompletedTask;
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await DeliverAsync());
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        foreach (var id in ids) Assert.Equal((0, 0), await CountAsync(id, name));
        Assert.Empty(await StoredEventsAsync([message.OutboxMessageId]));

        await DeliverAsync();
        await DeliverAsync();
        Assert.Equal(2, runs);
        foreach (var id in ids) Assert.Equal((1, 1), await CountAsync(id, name));
        Assert.Single(await StoredEventsAsync([message.OutboxMessageId]));

        ValueTask DeliverAsync() => group
            ? InboxProcessor.ProcessBatchAsync(repository, ids, ConsumerId, static (run, session, _) => new ValueTask(run(session)), (Func<IInboxProcessingSession, Task>)Handle)
            : ProcessAsync(repository, group: false, ids[0], Handle);
    }

    // The documented limit: EF is already committing, so the check is on its way with the interceptor's own statement. When this
    // test fails, the limit is gone and the guide can say so.
    [Fact]
    public async Task ATransactionInterceptorIgnoresAnSqlErrorDuringTheCommit_IsNotDetected()
    {
        await using var context = Context(new FailsWhileCommitting());
        await using var repository = Repository(context);
        var (id, name) = (OutboxMessageIds.New(), Name());

        await ProcessAsync(repository, group: false, id, session => InsertAsync(session, name));

        Assert.Equal((0, 0), await CountAsync(id, name));
    }

    private sealed class FailsWhileCommitting : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await Assert.ThrowsAsync<PostgresException>(() => eventData.Context!.Database.ExecuteSqlRawAsync("SELECT 1 / 0", cancellationToken));
            return result;
        }
    }

    // The claim and what the handler or the save sends are counted. EF's COMMIT is not a command, and neither is the savepoint that
    // checks the transaction: Npgsql sends both together.
    [Theory]
    [InlineData("nothing", 1)]
    [InlineData("raw SQL", 2)]
    [InlineData("tracked row", 2)]
    [InlineData("event", 2)]
    [InlineData("tracked row and event", 2)]
    public async Task EfSession_ChecksTheTransactionWithoutACommandOfItsOwn(string handlerWrites, int commands)
    {
        await using var context = Context();
        await using var repository = Repository(context);
        await ExistingProductAsync(); // so that the pool has a connection: Npgsql traces a new one too

        Assert.Equal(commands, await NpgsqlOutboxWriterTests.CountCommandsAsync(() =>
            ProcessAsync(repository, group: false, OutboxMessageIds.New(), async session =>
            {
                if (handlerWrites == "raw SQL") await InsertAsync(session, Name());
                if (handlerWrites.StartsWith("tracked row", StringComparison.Ordinal)) context.Products.Add(new Product { Name = Name() });
                if (handlerWrites.EndsWith("event", StringComparison.Ordinal)) OutboxSaveChangesInterceptor.AddPendingMessage(context, Event());
            }).AsTask()));
    }

    public static TheoryData<bool, bool, bool, int, bool> AnsweredSaves
    {
        get
        {
            var data = new TheoryData<bool, bool, bool, int, bool>();
            foreach (var (row, @event) in new[] { (true, true), (true, false), (false, true) })
            foreach (var first in new[] { true, false })
            foreach (var count in new[] { 0, 1 })
            foreach (var group in new[] { false, true })
                data.Add(row, @event, first, count, group);
            return data;
        }
    }

    // EF then writes nothing and returns the interceptor's number, whatever it is. The same context takes the redelivery.
    [Theory]
    [MemberData(nameof(AnsweredSaves))]
    public async Task InterceptorAnswersTheSessionsSave_TheDeliveryFails_AndTheRedeliveryStoresItsWorkOnce(
        bool row, bool withEvent, bool beforeTheOutbox, int answer, bool group)
    {
        var answering = new AnsweringInterceptor { Answer = answer };
        await using var context = Context(answering, beforeTheOutbox);
        await using var repository = Repository(context);
        var (id, name, message, runs) = (OutboxMessageIds.New(), Name(), Event(), 0);
        Task Handle(IInboxProcessingSession _)
        {
            runs++;
            if (row) context.Products.Add(new Product { Name = name });
            if (withEvent) OutboxSaveChangesInterceptor.AddPendingMessage(context, message);
            return Task.CompletedTask;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ProcessAsync(repository, group, id, Handle));
        Assert.Equal((0, 0), await CountAsync(id, name));
        Assert.Empty(await StoredEventsAsync([message.OutboxMessageId]));

        answering.Answer = null;
        await ProcessAsync(repository, group, id, Handle);
        await ProcessAsync(repository, group, id, Handle);
        Assert.Equal(2, runs);
        Assert.Equal((1, row ? 1 : 0), await CountAsync(id, name));
        Assert.Equal(withEvent ? 1 : 0, (await StoredEventsAsync([message.OutboxMessageId])).Count);
    }

    // The number of an answered save is no proof that the transaction still works.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterceptorAnswersTheSave_RawSqlOnly_FailsOnlyInAnAbortedTransaction(bool aborted)
    {
        await using var context = Context(new AnsweringInterceptor { Answer = 1 }, first: true);
        await using var repository = Repository(context);
        var (id, name) = (OutboxMessageIds.New(), Name());
        async Task Handle(IInboxProcessingSession session)
        {
            await InsertAsync(session, name);
            if (aborted) await SwallowAnSqlErrorAsync(session);
        }

        if (aborted) await Assert.ThrowsAsync<InvalidOperationException>(async () => await ProcessAsync(repository, group: false, id, Handle));
        else await ProcessAsync(repository, group: false, id, Handle);

        Assert.Equal(aborted ? (0, 0) : (1, 1), await CountAsync(id, name));
    }

    // An interceptor may write the rows itself. It says so by accepting the changes.
    [Fact]
    public async Task InterceptorWritesTheRowsItself_TheDeliveryCommits()
    {
        await using var context = Context(new AnsweringInterceptor { Answer = 1, WritesProducts = true }, first: true);
        await using var repository = Repository(context);
        var (id, name) = (OutboxMessageIds.New(), Name());

        await ProcessAsync(repository, group: false, id, _ =>
        {
            context.Products.Add(new Product { Name = name });
            return Task.CompletedTask;
        });

        Assert.Equal((1, 1), await CountAsync(id, name));
    }

    // The session looks for changes before its save. An error there must leave the shared context as it was.
    [Fact]
    public async Task ChangeDetectionThrows_TheContextKeepsItsSavepoints_AndTheRedeliveryCommits()
    {
        await using var context = Context();
        await using var repository = Repository(context);
        var (id, name, fail) = (OutboxMessageIds.New(), Name(), false);
        context.ChangeTracker.DetectingAllChanges += (_, _) => { if (fail) throw new TimeoutException("the search for changes fails"); };
        Task Handle(IInboxProcessingSession _)
        {
            context.Products.Add(new Product { Name = name });
            return Task.CompletedTask;
        }

        await Assert.ThrowsAsync<TimeoutException>(async () => await ProcessAsync(repository, group: false, id, session =>
        {
            fail = true;
            return Handle(session);
        }));
        fail = false;

        Assert.True(context.Database.AutoSavepointsEnabled);
        await ProcessAsync(repository, group: false, id, Handle);
        Assert.Equal((1, 1), await CountAsync(id, name));
    }

    // EF sets a savepoint before a handler's own save, so a failed one leaves the transaction usable.
    [Fact]
    public async Task EfHandlerCatchesAFailedSave_TheDeliveryCommits()
    {
        await using var context = Context();
        await using var repository = Repository(context);
        var (id, name) = (OutboxMessageIds.New(), Name());
        var taken = await ExistingProductAsync();

        await ProcessAsync(repository, group: false, id, async session =>
        {
            await InsertAsync(session, name);
            context.Products.Add(new Product { Id = taken, Name = name });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context.ChangeTracker.Clear();
        });

        Assert.Equal((1, 1), await CountAsync(id, name));
    }

    // With AddInboxServices() the inbox uses the scope's context, so a redelivery or another message can follow on it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SharedContext_TheNextDeliveryDoesNotStoreTheEventOfAFailedOne(bool anotherMessage, bool group)
    {
        await using var context = Context();
        await using var repository = Repository(context);
        var (failed, next, name) = (OutboxMessageIds.New(), OutboxMessageIds.New(), Name());
        var (abandoned, stored) = (Event(), Event());

        await Assert.ThrowsAsync<TimeoutException>(async () => await ProcessAsync(repository, group, failed, _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, abandoned);
            throw new TimeoutException("the handler gives up");
        }));
        await ProcessAsync(repository, group, anotherMessage ? next : failed, _ =>
        {
            context.Products.Add(new Product { Name = name });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, stored);
            return Task.CompletedTask;
        });

        Assert.Equal([stored.OutboxMessageId], await StoredEventsAsync([abandoned.OutboxMessageId, stored.OutboxMessageId]));
        Assert.Equal((1, 1), await CountAsync(anotherMessage ? next : failed, name));
    }

    // The session's own save fails: on a duplicate key, or in the transaction that the handler left aborted.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitFails_TheNextSaveOnTheContextDoesNotStoreTheEvent(bool swallowedError)
    {
        await using var context = Context();
        await using var repository = Repository(context);
        var (name, abandoned) = (Name(), Event());
        var taken = await ExistingProductAsync();

        var error = await Assert.ThrowsAsync<DbUpdateException>(async () => await ProcessAsync(repository, group: false, OutboxMessageIds.New(), async session =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, abandoned);
            if (swallowedError) await SwallowAnSqlErrorAsync(session);
            else context.Products.Add(new Product { Id = taken, Name = name });
        }));
        Assert.Equal(swallowedError ? PostgresErrorCodes.InFailedSqlTransaction : PostgresErrorCodes.UniqueViolation,
            Assert.IsType<PostgresException>(error.InnerException).SqlState);
        context.Products.Add(new Product { Name = name });
        await context.SaveChangesAsync();

        Assert.Empty(await StoredEventsAsync([abandoned.OutboxMessageId]));
        Assert.Equal(1, (await CountAsync(Guid.Empty, name)).Rows);
    }

    // EF Core rolls back to its savepoint with the token of the save, so after a cancellation in the middle of a statement it
    // does not: the transaction stays aborted, unlike after any other failed save.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerSwallowsItsCanceledSave_TheDeliveryFails(bool group)
    {
        await using var context = Context();
        await using var repository = Repository(context);
        var (id, name, contested) = (OutboxMessageIds.New(), Name(), await ExistingProductAsync());
        await using var other = TestDbContextFactory.CreateDbContext();
        await using var rowLock = await other.Database.BeginTransactionAsync();
        await other.Products.Where(x => x.Id == contested).ExecuteUpdateAsync(set => set.SetProperty(x => x.Name, "locked"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ProcessAsync(repository, group, id, async session =>
        {
            await InsertAsync(session, name);
            context.Products.Update(new Product { Id = contested, Name = name });
            using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(limit.Token));
            context.ChangeTracker.Clear();
        }));

        Assert.Equal((0, 0), await CountAsync(id, name));
    }

    // The events of a delivery that committed must survive the end of its session, and later saves must work as before.
    [Fact]
    public async Task CommittedDelivery_KeepsItsEvents_AndTheContextStaysUsable()
    {
        await using var context = Context();
        await using var repository = Repository(context);
        var (first, second) = (Event(), Event());

        await ProcessAsync(repository, group: false, OutboxMessageIds.New(), _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, first);
            return Task.CompletedTask;
        });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, second);
        await context.SaveChangesAsync();

        Assert.Equal(2, (await StoredEventsAsync([first.OutboxMessageId, second.OutboxMessageId])).Count);
    }

    private FirstMicroserviceDbContext Context(IInterceptor? other = null, bool first = false)
    {
        var outbox = new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        IInterceptor[] interceptors = other is null ? [outbox] : first ? [other, outbox] : [outbox, other];
        return new(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString).AddInterceptors(interceptors).Options);
    }

    /// <summary>Answers every save with a number while <see cref="Answer"/> is set, so EF writes nothing.</summary>
    private sealed class AnsweringInterceptor : SaveChangesInterceptor
    {
        public int? Answer { get; set; }
        public bool WritesProducts { get; init; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Answer is not { } answer) return result;
            if (WritesProducts)
            {
                var context = eventData.Context!;
                foreach (var product in context.ChangeTracker.Entries<Product>().Select(static entry => entry.Entity).ToList())
                    await context.Database.ExecuteSqlAsync($"INSERT INTO data.products (name) VALUES ({product.Name})", cancellationToken);
                context.ChangeTracker.AcceptAllChanges();
            }
            return InterceptionResult<int>.SuppressWithResult(answer);
        }
    }

    // As AddInboxServices() registers it: the repository does not own the scope's context.
    private static EFCoreInboxRepository<FirstMicroserviceDbContext> Repository(FirstMicroserviceDbContext context) => new(context, ownsContext: false);

    private Lease Open(bool directNpgsql)
    {
        if (directNpgsql)
        {
            // One physical connection: a delivery then meets what the failed one left on it.
            var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
            return new Lease(new NpgsqlInboxRepository(source, schema: TestSchema.Current), source);
        }

        var context = Context();
        return new Lease(Repository(context), context);
    }

    private sealed record Lease(IInboxRepository Repository, IAsyncDisposable Owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Owner.DisposeAsync();
    }

    private static ValueTask ProcessAsync(IInboxRepository repository, bool group, Guid id, Func<IInboxProcessingSession, Task> handler) => group
        ? InboxProcessor.ProcessBatchAsync(repository, [id], ConsumerId,
            static (run, session, _) => new ValueTask(run(session)), handler)
        : InboxProcessor.ProcessAsync(repository, id, ConsumerId,
            static (run, session, _) => new ValueTask(run(session)), handler, NullLogger.Instance);

    private static async Task InsertAsync(IInboxProcessingSession session, string name)
    {
        await using var command = (NpgsqlCommand)session.Transaction.Connection!.CreateCommand();
        command.CommandText = "INSERT INTO data.products (name) VALUES ($1)";
        command.Parameters.Add(new() { Value = name });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SwallowAnSqlErrorAsync(IInboxProcessingSession session)
    {
        await using var command = session.Transaction.Connection!.CreateCommand();
        command.CommandText = "SELECT 1 / 0";
        await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
    }

    private async Task<int> ExistingProductAsync()
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        var product = new Product { Name = Name() };
        context.Products.Add(product);
        await context.SaveChangesAsync();
        return product.Id;
    }

    private async Task<(int Markers, int Rows)> CountAsync(Guid messageId, string name)
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        return (await context.InboxMessages.CountAsync(x => x.MessageId == messageId && x.ConsumerId == ConsumerId),
            await context.Products.CountAsync(x => x.Name == name));
    }

    private async Task<List<Guid>> StoredEventsAsync(IReadOnlyCollection<Guid> ids)
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        return await context.OutboxMessages.Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync();
    }

    private static string Name() => $"failed-attempt-{Guid.NewGuid()}";
    private static ProductAddedEvent Event() => new()
    {
        Id = 1, Name = "failed-attempt", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New()
    };
}
