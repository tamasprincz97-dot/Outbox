using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

public readonly record struct WakeStruct(int N);

public class WakeCorrelated : IOutboxCorrelated
{
    public Guid? CorrelationId { get; set; }
}

/// <summary>Not registered itself; its base type is.</summary>
public sealed class WakeCorrelatedChild : WakeCorrelated;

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

    // An interceptor registered after the outbox one stages while the save runs, after the check at the save's start. Each batch
    // would commit by itself, so a failed event insert would leave the product stored without its event.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Stage_InsideASaveUnderAutoTransactionNever_IsRefused_AndNothingIsStored(OutboxStorageLayout layout)
    {
        foreach (var known in new[] { false, true })
        foreach (var isAsync in new[] { false, true })
        {
            var name = Guid.NewGuid().ToString();
            var id = Guid.Empty;
            var hook = new WakeHook(saving: context => id = Outbox.For(context).Stage(new WakeEvent(1)));
            await using var db = Db(layout, more: o => o.AddInterceptors(hook)
                .UseNpgsql(Cs(layout), n => n.MaxBatchSize(1)));
            db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
            if (known) Outbox.For(db);
            db.Products.Add(new Product { Name = name });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = isAsync ? await db.SaveChangesAsync() : db.SaveChanges());

            Assert.Contains("AutoTransactionBehavior", ex.Message, StringComparison.Ordinal);
            Assert.False(await db.Products.AsNoTracking().AnyAsync(p => p.Name == name));
            // In a transaction the same save works, and stores both.
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            Assert.True(await db.Products.AsNoTracking().AnyAsync(p => p.Name == name));
            Assert.Single(await StoredContentAsync(layout, id));
        }
    }

    // A refused save has ended: staging goes on without a transaction, also after a save without events.
    [Fact]
    public async Task Stage_BetweenSavesUnderAutoTransactionNever_Works()
    {
        await using var db = Db(OutboxStorageLayout.SingleTable);
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
        db.Products.Add(new Product { Name = "between" });
        await db.SaveChangesAsync();
        Outbox.For(db).Stage(new WakeEvent(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        Outbox.For(db).Stage(new WakeEvent(2));
        Assert.Equal(2, db.ChangeTracker.Entries<OutboxMessageEntity>().Count());
    }

    // A blocking wait in a scope without async flow ends the save on a thread without the scope's transaction. A nested save
    // that ended before must leave the outer one its own transaction: no signal before the commit, none after a rollback.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void BlockingSave_InAScopeWithoutAsyncFlow_WithANestedSave_SignalsAfterTheCommitOnly(bool nested, bool commit)
    {
        var notifier = new CountingNotifier();
        var hook = new WakeHook(saving: context =>
        {
            if (!nested) return;
            using var other = new TransactionScope(TransactionScopeOption.Suppress);
            Assert.ThrowsAny<Exception>(() => context.SaveChanges());
        });
        using var db = Db(OutboxStorageLayout.SingleTable, notifier, o => o.AddInterceptors(hook, new FailFirstCommand(nested)));
        using (var scope = new TransactionScope())
        {
            db.Products.Add(new Product { Name = Guid.NewGuid().ToString() });
            Outbox.For(db).Stage(new WakeEvent(1));
#pragma warning disable xUnit1031 // The blocking wait is the case.
            db.SaveChangesAsync().GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            Assert.Equal(0, Volatile.Read(ref notifier.Signals));
            if (commit) scope.Complete();
        }
        Assert.Equal(commit ? 1 : 0, Volatile.Read(ref notifier.Signals));
    }

    /// <summary>Fails the first insert, so that a nested save ends without writing; later ones yield the thread.</summary>
    private sealed class FailFirstCommand(bool on) : DbCommandInterceptor
    {
        private bool _on = on;
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            if (!_on) return result;
            _on = false;
            throw new InvalidOperationException("The nested save fails.");
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            return result;
        }
    }

    // One value and one count per message for a save that EF commits itself, also beside AddPendingMessage; no value inside a
    // transaction.
    [Fact]
    public async Task Metrics_CountStagedEvents_AndTimeOnlyASaveThatEFCommits()
    {
        await using var db = Db(OutboxStorageLayout.SingleTable);
        var mine = new AsyncLocal<bool> { Value = true };
        int commits = 0, enqueued = 0;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is "outbox.commit_duration" or "outbox.messages_enqueued") l.EnableMeasurementEvents(instrument);
        };
        // Other tests run beside this one: only this flow counts.
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => { if (mine.Value) Interlocked.Increment(ref commits); });
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => { if (mine.Value) Interlocked.Add(ref enqueued, (int)value); });
        listener.Start();

        Outbox.For(db).Stage(new WakeEvent(1));
        Outbox.For(db).Stage(new WakeEvent(2));
        await db.SaveChangesAsync();
        Assert.Equal((1, 2), (commits, enqueued));

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            Outbox.For(db).Stage(new WakeEvent(3));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        Assert.Equal((1, 3), (commits, enqueued));

        Outbox.For(db).Stage(new WakeEvent(4));
        AddProductEvent(db);
        await db.SaveChangesAsync();
        Assert.Equal((2, 5), (commits, enqueued));
    }

    private static void AddProductEvent(DbContext db) => OutboxSaveChangesInterceptor.AddPendingMessage(db,
        new ProductAddedEvent { Id = 1, Name = "a", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() });

    [Fact]
    public void Stage_ReadsTheCorrelationIdAtTheCall_AndRefusesAnOldId_AndADerivedType()
    {
        MessageTypeHelper.Add(9952, typeof(WakeStruct));
        MessageTypeHelper.Add(9953, typeof(WakeCorrelated));
        using var db = Db(OutboxStorageLayout.SingleTable);
        var handle = Outbox.For(db);
        var before = Guid.NewGuid();
        var message = new WakeCorrelated { CorrelationId = before };
        handle.Stage(message);
        message.CorrelationId = Guid.NewGuid();
        Assert.Equal(before, Assert.Single(db.ChangeTracker.Entries<OutboxMessageEntity>()).Entity.CorrelationId);

        Assert.ThrowsAny<Exception>(() => handle.Stage(new WakeEvent(1), Guid.CreateVersion7(new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero))));
        Assert.Throws<InvalidOperationException>(() => handle.Stage(new WakeCorrelatedChild()));
        Assert.Single(db.ChangeTracker.Entries<OutboxMessageEntity>());
        handle.Stage(new WakeStruct(7));
        Assert.Contains(db.ChangeTracker.Entries<OutboxMessageEntity>(), e => Encoding.UTF8.GetString(e.Entity.Content).Contains('7'));
    }

    // A save canceled before it began changes nothing, also under Never, where it would be refused.
    [Fact]
    public async Task CanceledSave_WithStagedEvents_ThrowsCanceled()
    {
        await using var db = Db(OutboxStorageLayout.SingleTable);
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
        Outbox.For(db).Stage(new WakeEvent(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(new CancellationToken(canceled: true)));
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
            if (npgsqlFirst) services.AddTestSchema().AddNpgsqlOutboxServices(dataSource);
            services.AddOutboxWriter(o => o.AddType<WakeEvent>(WakeEnv.TypeId));
            if (!npgsqlFirst) services.AddTestSchema().AddNpgsqlOutboxServices(dataSource);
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
