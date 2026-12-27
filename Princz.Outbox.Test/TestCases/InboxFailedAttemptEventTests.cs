using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// An event staged with AddPendingMessage(context, ...) in an EF Core inbox session shares the fate of the session's rows: a
/// session that ends without a commit drops it, so no later save of the context stores it.
/// </summary>
public sealed class InboxFailedAttemptEventTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private const int Consumer = 77;

    private static OutboxSaveChangesInterceptor NewInterceptor() => new(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);

    private FirstMicroserviceDbContext Create(bool retrying = false, params IInterceptor[] more) =>
        new(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString, npgsql =>
            {
                if (retrying) npgsql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), null);
            })
            .AddInterceptors(NewInterceptor())
            .AddInterceptors(more)
            .Options);

    private async Task ResetAsync()
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate + ", data.products CASCADE");
    }

    private static void Work(FirstMicroserviceDbContext db, string name, Guid? eventId = null)
    {
        db.Products.Add(new Product { Name = name });
        OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(name, eventId));
    }

    private static ProductAddedEvent Event(string name, Guid? id = null) =>
        new() { Id = 1, Name = name, CreationDate = DateTime.UtcNow, OutboxMessageId = id ?? OutboxMessageIds.New() };

    private static Task ProcessAsync(IInboxRepository repository, Guid messageId, Func<FirstMicroserviceDbContext, ValueTask> handler) =>
        InboxProcessor.ProcessAsync(repository, messageId, Consumer,
            static (run, session, _) => run((FirstMicroserviceDbContext)session.DbContext!), handler, NullLogger.Instance).AsTask();

    private async Task AssertStoredAsync(params string[] names)
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        var rows = await context.OutboxMessages.ToListAsync();
        Assert.Equal(names, rows.Select(row => ((ProductAddedEvent)TestDataFactory.JsonOutboxSerializer
            .Deserialize(row.Content, typeof(ProductAddedEvent), row.ContentFormat, row.ContentEncoding)!).Name).Order(StringComparer.Ordinal));
        Assert.Equal(names, (await context.Products.Select(x => x.Name).ToListAsync()).Order(StringComparer.Ordinal));
    }

    // EF wraps a transient error once more when its strategy does not retry.
    private static async Task FailedSaveAsync(FirstMicroserviceDbContext db) =>
        Assert.IsType<DbUpdateException>((await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync())).InnerException);

    private async Task<int> MarkersAsync(Guid messageId)
    {
        await using var context = TestDbContextFactory.CreateDbContext();
        return await context.InboxMessages.CountAsync(x => x.MessageId == messageId);
    }

    /// <summary>Throws one transient error at the step the case names.</summary>
    private sealed class FailOnce(string at) : SaveChangesInterceptor, IDbCommandInterceptor, IDbTransactionInterceptor
    {
        private bool _done;

        public void Reach(string step)
        {
            if (_done || step != at) return;
            _done = true;
            throw new NpgsqlException("transient", new TimeoutException());
        }

        // Registered after the outbox interceptor: the attempt is open, and EF calls nothing back for this throw.
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Reach("saving");
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Reach("insert");
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Reach("commit");
            return ValueTask.FromResult(result);
        }

        // The server has committed; the caller sees a connection error instead of the answer.
        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Reach("answer");
            return Task.CompletedTask;
        }
    }

    // EnableRetryOnFailure runs the handler again on the same context. After a lost answer the retry finds the marker.
    [Theory]
    [InlineData("handler", false, false)]
    [InlineData("handler", false, true)]
    [InlineData("handler", true, false)]
    [InlineData("saving", false, false)]
    [InlineData("saving", true, true)]
    [InlineData("insert", false, false)]
    [InlineData("insert", true, false)]
    [InlineData("insert", true, true)]
    [InlineData("commit", false, false)]
    [InlineData("commit", true, true)]
    [InlineData("answer", false, false)]
    [InlineData("answer", true, true)]
    public async Task RetryingStrategy_StoresOnlyTheEventOfTheAttemptThatCommitted(string failure, bool handlerSaves, bool sameEventId)
    {
        await ResetAsync();
        var (messageId, eventId, calls) = (OutboxMessageIds.New(), OutboxMessageIds.New(), 0);
        var fail = new FailOnce(failure);
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(Create(retrying: true, fail));

        await ProcessAsync(repository, messageId, async db =>
        {
            Work(db, $"attempt {++calls}", sameEventId ? eventId : null);
            if (handlerSaves) await db.SaveChangesAsync();
            fail.Reach("handler");
        });

        var committed = failure == "answer" ? 1 : 2;
        Assert.Equal(committed, calls);
        await AssertStoredAsync($"attempt {committed}");
        Assert.Equal(1, await MarkersAsync(messageId));
    }

    // Two deliveries in one scope share a lease, so the lease check does not separate them; the third gets a new lease.
    [Fact]
    public async Task PooledContext_AFailedDelivery_LeavesNoEventInItsLeaseOrTheNext()
    {
        await ResetAsync();
        var services = new ServiceCollection();
        var connectionString = TestDbContextFactory.ConnectionString;
        services.AddPooledDbContextFactory<FirstMicroserviceDbContext>(
            o => o.UseNpgsql(connectionString).AddInterceptors(NewInterceptor()), poolSize: 1);
        services.AddInboxServices<FirstMicroserviceDbContext>();
        await using var provider = services.BuildServiceProvider();

        await using (var scope = provider.CreateAsyncScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IInboxRepository>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(repository, OutboxMessageIds.New(), db =>
            {
                Work(db, "given up");
                throw new InvalidOperationException("handler failed");
            }));
            await ProcessAsync(repository, OutboxMessageIds.New(), db => { Work(db, "1 same lease"); return ValueTask.CompletedTask; });
        }
        await using (var scope = provider.CreateAsyncScope())
        {
            await ProcessAsync(scope.ServiceProvider.GetRequiredService<IInboxRepository>(), OutboxMessageIds.New(),
                db => { Work(db, "2 next lease"); return ValueTask.CompletedTask; });
        }

        await AssertStoredAsync("1 same lease", "2 next lease");
    }

    // Deliberate, and unchanged: a failed save keeps its event, so repeating the save inside the session stores it once.
    [Fact]
    public async Task HandlerRepeatsAFailedSave_TheEventIsStoredOnce()
    {
        await ResetAsync();
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(Create(more: new FailOnce("insert")));

        await ProcessAsync(repository, OutboxMessageIds.New(), async db =>
        {
            Work(db, "repeated");
            await FailedSaveAsync(db);
        });

        await AssertStoredAsync("repeated");
    }

    // On a shared context a failed session clears what the caller tracked before it, so the events staged before go too.
    // A duplicate opens no session and leaves both.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkStagedBeforeTheSession_IsDroppedByAFailedAttempt_AndKeptByADuplicate(bool duplicate)
    {
        await ResetAsync();
        var messageId = OutboxMessageIds.New();
        await using var shared = Create();
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(shared, ownsContext: false);
        if (duplicate) await ProcessAsync(repository, messageId, _ => ValueTask.CompletedTask);
        Work(shared, "before");

        var error = await Record.ExceptionAsync(() => ProcessAsync(repository, messageId, _ => throw new InvalidOperationException("handler failed")));
        Assert.Equal(duplicate, error is null);
        await shared.SaveChangesAsync();

        await AssertStoredAsync(duplicate ? ["before"] : []);
    }

    // The save ends before EF's try, so the attempt still holds the flow's ambient event when the session is disposed.
    [Fact]
    public async Task FailedSession_ReleasesTheAmbientEventItsSaveClaimed_AnotherContextWritesIt()
    {
        await ResetAsync();
        await using var context = Create(more: new FailOnce("saving"));
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(context, ownsContext: false);
        OutboxSaveChangesInterceptor.AddPendingMessage(Event("ambient"));
        await using (var session = await repository.BeginProcessingAsync(OutboxMessageIds.New(), Consumer))
        {
            Assert.NotNull(session);
            Work(context, "bound");
            await Assert.ThrowsAsync<NpgsqlException>(() => session.CommitAsync().AsTask());
        }

        await using var other = Create();
        other.Products.Add(new Product { Name = "ambient" });
        await other.SaveChangesAsync();
        await context.SaveChangesAsync();
        await AssertStoredAsync("ambient");
    }

    // docs/guide.md, "Change data and publish an event in an EF Core handler": the statement decides, and the answer commits
    // with the marker. Two orders want the last piece at the same time, and each message is delivered twice.
    [Fact]
    public async Task ConditionalUpdate_PublishesOneAnswerPerOrder_AndOnlyOneOrderGetsTheLastPiece()
    {
        await ResetAsync();
        await using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Name = "in stock" });
            await seed.SaveChangesAsync();
        }

        async Task DeliverAsync(Guid messageId)
        {
            await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(Create());
            await ProcessAsync(repository, messageId, async db =>
            {
                var changed = await db.Products.Where(x => x.Name == "in stock")
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Name, "reserved"));
                OutboxSaveChangesInterceptor.AddPendingMessage(db, Event(changed == 1 ? "reserved" : "rejected"));
            });
        }

        Guid first = OutboxMessageIds.New(), second = OutboxMessageIds.New();
        await Task.WhenAll(DeliverAsync(first), DeliverAsync(second));
        await Task.WhenAll(DeliverAsync(first), DeliverAsync(second));

        await using var observer = TestDbContextFactory.CreateDbContext();
        var answers = (await observer.OutboxMessages.ToListAsync()).Select(row => ((ProductAddedEvent)TestDataFactory.JsonOutboxSerializer
            .Deserialize(row.Content, typeof(ProductAddedEvent), row.ContentFormat, row.ContentEncoding)!).Name).Order(StringComparer.Ordinal);
        Assert.Equal(["rejected", "reserved"], answers);
        Assert.Equal((1, 1), (await MarkersAsync(first), await MarkersAsync(second)));
    }

    // Pins a known limit (docs/guide.md): the session commits, so nothing drops the event of the row the handler gave up.
    [Fact]
    public async Task HandlerSwallowsAFailedSaveAndClearsTheTracker_TheEventIsStillStored()
    {
        await ResetAsync();
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(Create(more: new FailOnce("insert")));

        await ProcessAsync(repository, OutboxMessageIds.New(), async db =>
        {
            Work(db, "cleared");
            await FailedSaveAsync(db);
            db.ChangeTracker.Clear();
        });

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal((0, 1), (await observer.Products.CountAsync(), await observer.OutboxMessages.CountAsync()));
    }
}
