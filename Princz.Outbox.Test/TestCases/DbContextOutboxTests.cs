using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>Marks <see cref="WakeEvent"/>, so that it can be staged as an interface.</summary>
public interface IWakeMessage;

// outbox.For(db).Stage beside the 251 cases of StageWakeRuleTests: the mistakes it notices, what it reads at the call, the
// refusal of a save that could commit in pieces, failed saves in an outer transaction, a group session.
public sealed class DbContextOutboxTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    private static readonly IOutbox Outbox = new OutboxService();

    static DbContextOutboxTests() => MessageTypeHelper.Add(WakeEnv.TypeId, typeof(WakeEvent));

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    private string Cs(OutboxStorageLayout layout) => databases.Factory(layout).ConnectionString;

    private FirstMicroserviceDbContext Db(OutboxStorageLayout layout, IOutboxNotifier? notifier = null,
        Action<DbContextOptionsBuilder>? more = null) =>
        databases.Factory(layout).CreateDbContext(o => { o.AddInterceptors(EFCoreRetryTests.Interceptor(notifier)); more?.Invoke(o); });

    private async Task<string[]> StoredContentAsync(OutboxStorageLayout layout, Guid id)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        var row = await db.OutboxMessages.AsNoTracking().Where(m => m.Id == id).ToListAsync();
        return [.. row.Select(r => Encoding.UTF8.GetString(r.Content) + "|" + r.TypeId + "|" + r.TraceParent)];
    }

    [Fact]
    public void For_ContextWithoutTheInterceptor_Throws()
    {
        using var db = databases.Factory(OutboxStorageLayout.SingleTable).CreateDbContext();
        var ex = Assert.Throws<InvalidOperationException>(() => Outbox.For(db));
        Assert.Contains("UseOutbox", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Stage_OnAnEmptyHandle_Throws() =>
        Assert.Throws<InvalidOperationException>(() => default(DbContextOutbox).Stage(new WakeEvent(1)));

    [Fact]
    public void Stage_ATypeThatIsNotRegistered_OrAList_Throws_AndStagesNothing()
    {
        using var db = Db(OutboxStorageLayout.SingleTable);
        var handle = Outbox.For(db);
        var unknown = Assert.Throws<InvalidOperationException>(() => handle.Stage(new Product { Name = "x" }));
        Assert.Contains("not registered", unknown.Message, StringComparison.Ordinal);
        var list = Assert.Throws<InvalidOperationException>(() => handle.Stage(new List<WakeEvent> { new(1) }));
        Assert.Contains("Call Stage once for each message", list.Message, StringComparison.Ordinal);
        Assert.Empty(db.ChangeTracker.Entries<OutboxMessageEntity>());
    }

    [Fact]
    public void Stage_IdChecks_AnEventKeepsItsOwnId()
    {
        using var db = Db(OutboxStorageLayout.SingleTable);
        var handle = Outbox.For(db);
        var own = new ProductAddedEvent { Id = 1, Name = "a", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() };
        Assert.Throws<ArgumentException>(() => handle.Stage(new WakeEvent(1), Guid.Empty));
        Assert.Throws<ArgumentException>(() => handle.Stage(own, OutboxMessageIds.New()));
        Assert.Equal(own.OutboxMessageId, handle.Stage(own));
        Assert.Throws<InvalidOperationException>(() => handle.Stage(own, own.OutboxMessageId));
        Assert.Single(db.ChangeTracker.Entries<OutboxMessageEntity>());
    }

    // Code moved from AddPendingMessage to Stage may do both for one event: Stage refuses it, and the save stores it once.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Stage_OfAnEventTheContextHoldsThroughAddPendingMessage_IsRefused_AndTheContextStaysUsable(OutboxStorageLayout layout)
    {
        await using var db = Db(layout);
        var own = new ProductAddedEvent { Id = 1, Name = "a", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() };
        OutboxSaveChangesInterceptor.AddPendingMessage(db, own);
        var refused = Assert.Throws<InvalidOperationException>(() => Outbox.For(db).Stage(own));
        Assert.Contains("already holds an event with the id", refused.Message, StringComparison.Ordinal);
        Assert.Empty(db.ChangeTracker.Entries<OutboxMessageEntity>());
        db.Products.Add(new Product { Name = "pending" });
        await db.SaveChangesAsync();
        Assert.Single(await StoredContentAsync(layout, own.OutboxMessageId));
    }

    [Fact]
    public void Stage_AfterThePooledContextWentBack_Throws()
    {
        var factory = new PooledDbContextFactory<TestDbContext>(new DbContextOptionsBuilder<TestDbContext>()
            .UseNpgsql(Cs(OutboxStorageLayout.SingleTable)).AddInterceptors(EFCoreRetryTests.Interceptor()).Options, 1);
        var first = factory.CreateDbContext();
        var handle = Outbox.For(first);
        first.Dispose();
        using var second = factory.CreateDbContext();
        Assert.Same(first, second);
        Assert.Throws<InvalidOperationException>(() => handle.Stage(new WakeEvent(1)));
        Outbox.For(second).Stage(new WakeEvent(2));
        Assert.Single(second.ChangeTracker.Entries<OutboxMessageEntity>());
    }

    [Fact]
    public void For_AfterTheFirstCall_AllocatesNothing()
    {
        using var db = Db(OutboxStorageLayout.SingleTable);
        Outbox.For(db);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) Outbox.For(db);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // The runtime type counts: a message held as an interface keeps all its fields. Content and trace are read at the call.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Stage_ReadsTheRuntimeType_ContentAndTraceAtTheCall(OutboxStorageLayout layout)
    {
        await using var db = Db(layout);
        IWakeMessage held = new WakeEvent(41);
        using var activity = new Activity("stage") { ActivityTraceFlags = ActivityTraceFlags.Recorded }.SetIdFormat(ActivityIdFormat.W3C).Start();
        var traceParent = activity.Id;
        var first = Outbox.For(db).Stage(held);
        activity.Stop();
        var changed = new WakeEvent(7) { Note = "before" };
        var second = Outbox.For(db).Stage(changed);
        changed.Note = "after";
        await db.SaveChangesAsync();

        var stored = Assert.Single(await StoredContentAsync(layout, first));
        Assert.Contains("41", stored, StringComparison.Ordinal);
        Assert.EndsWith($"|{WakeEnv.TypeId}|{traceParent}", stored, StringComparison.Ordinal);
        Assert.Contains("before", Assert.Single(await StoredContentAsync(layout, second)), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Save_WithStagedEvents_UnderAutoTransactionNever_IsRefusedWithoutATransaction(OutboxStorageLayout layout)
    {
        await using var db = Db(layout);
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
        db.Products.Add(new Product { Name = "never" });
        Assert.Equal(1, await db.SaveChangesAsync());   // no staged event: as before

        var id = Outbox.For(db).Stage(new WakeEvent(1));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        Assert.Contains("AutoTransactionBehavior", ex.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        Assert.Empty(await StoredContentAsync(layout, id));

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        Assert.Single(await StoredContentAsync(layout, id));
    }

    // Many threads that call For(db).Stage on contexts that were never used: the first look at each is made under the lock.
    [Fact]
    public void ForAndStage_OnNewContexts_FromEightThreads_LoseNothing()
    {
        for (var round = 0; round < 50; round++)
        {
            using var db = Db(OutboxStorageLayout.SingleTable);
            using var start = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() => { start.SignalAndWait(); Outbox.For(db).Stage(new WakeEvent(1)); })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            Assert.Equal(8, db.ChangeTracker.Entries<OutboxMessageEntity>().Count());
        }
    }

    // EF Core undoes a failed save only with a savepoint, and there is none in a TransactionScope, an enlisted transaction, or
    // an EF Core transaction with AutoSavepointsEnabled = false. A conflict, and an error between two batches: the error leaves
    // the transaction, and after the rollback nothing is stored.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task FailedSave_WithoutASavepoint_StoresNothingAfterTheRollback(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        foreach (var mode in new[] { "scope", "enlisted", "no savepoints" })
        foreach (var betweenBatches in new[] { false, true })
        {
            Guid id = default;
            await using (var existing = databases.Factory(layout).CreateDbContext())
                await existing.Database.ExecuteSqlRawAsync("insert into data.products (id, name) values (2147483647, 'existing') on conflict do nothing");
            await using var db = Db(layout, notifier, o => o.UseNpgsql(Cs(layout), n => n.MaxBatchSize(1)));
            var error = await Record.ExceptionAsync(async () =>
            {
                using var scope = mode == "scope" ? new TransactionScope(TransactionScopeAsyncFlowOption.Enabled) : null;
                using var transaction = mode == "enlisted" ? new CommittableTransaction() : null;
                if (transaction is not null) { db.Database.OpenConnection(); db.Database.EnlistTransaction(transaction); }
                db.Database.AutoSavepointsEnabled = mode != "no savepoints";
                // Disposed without a commit after the error: a rollback.
                await using var efTransaction = mode == "no savepoints" ? await db.Database.BeginTransactionAsync() : null;
                id = Outbox.For(db).Stage(new WakeEvent(1));
                if (betweenBatches)
                    db.Products.AddRange(new Product { Name = "first" }, new Product { Id = int.MaxValue, Name = "duplicate" });
                else
                    db.Products.Attach(new Product { Id = int.MaxValue - 2, Name = "missing" }).State = EntityState.Modified;
                await db.SaveChangesAsync();
                scope?.Complete();
                transaction?.Commit();
            });
            Assert.IsAssignableFrom<DbUpdateException>(error);
            Assert.Empty(await StoredContentAsync(layout, id));
        }
        Assert.Equal(0, notifier.Signals);
    }

    // A group of deliveries: the session is an IInboxProcessingSession, and its commit stores and signals the staged event.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task GroupSession_StagesOnItsContext_AndItsCommitStoresAndSignals(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(Db(layout, notifier));
        var staged = new List<Guid>();
        await InboxProcessor.ProcessBatchAsync(repository, [OutboxMessageIds.New(), OutboxMessageIds.New()], 31,
            static (staged, session, _) =>
            {
                var db = session.GetDbContext<FirstMicroserviceDbContext>();
                foreach (var unused in session.NewMessageIds) staged.Add(Outbox.For(db).Stage(new WakeEvent(staged.Count)));
                return ValueTask.CompletedTask;
            }, staged);

        Assert.Equal(2, staged.Count);
        foreach (var id in staged) Assert.Single(await StoredContentAsync(layout, id));
        Assert.Equal(1, notifier.Signals);
    }

    [Fact]
    public async Task GetDbContext_NamesWhatIsWrong()
    {
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(Db(OutboxStorageLayout.SingleTable));
        await InboxProcessor.ProcessBatchAsync(repository, [OutboxMessageIds.New()], 32, static (_, session, _) =>
        {
            Assert.IsAssignableFrom<FirstMicroserviceDbContext>(session.GetDbContext<DbContext>());
            Assert.Throws<InvalidOperationException>(() => session.GetDbContext<SplitTestDbContext>());
            return ValueTask.CompletedTask;
        }, 0);
        var npgsql = Assert.Throws<InvalidOperationException>(() => new NotEFCoreSession().GetDbContext<DbContext>());
        Assert.Contains("not an EF Core one", npgsql.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BothRegistrations_AddOneIOutbox_InEitherOrder_AndAddTypeTakesAnOrdinaryType()
    {
        using var dataSource = NpgsqlDataSource.Create("Host=localhost");
        foreach (var npgsqlFirst in new[] { false, true })
        {
            var services = new ServiceCollection();
            services.AddSingleton<IOutboxSerializer>(TestDataFactory.JsonOutboxSerializer);
            if (npgsqlFirst) services.AddNpgsqlOutboxServices(dataSource);
            services.AddOutboxWriter(o => o.AddType<WakeEvent>(WakeEnv.TypeId));
            if (!npgsqlFirst) services.AddNpgsqlOutboxServices(dataSource);
            Assert.Single(services, d => d.ServiceType == typeof(IOutbox));
            using var provider = services.BuildServiceProvider();
            Assert.IsType<OutboxService>(provider.GetRequiredService<IOutbox>());
        }
    }

    private sealed class CountingNotifier : IOutboxNotifier
    {
        public int Signals;
        public void SignalNewMessages() => Interlocked.Increment(ref Signals);
        public ValueTask WaitAsync(CancellationToken ct) => ValueTask.CompletedTask;
    }

    private sealed class NotEFCoreSession : IInboxProcessingSession
    {
        public DbTransaction Transaction => throw new NotSupportedException();
        public ValueTask CommitAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
