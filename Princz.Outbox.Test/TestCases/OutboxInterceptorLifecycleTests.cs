using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxInterceptorLifecycleTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private DbContextOptions<FirstMicroserviceDbContext> CreateOptions(params IInterceptor[] additionalInterceptors)
    {
        var interceptor = new OutboxSaveChangesInterceptor(
            TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        return new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(interceptor)
            .AddInterceptors(additionalInterceptors)
            .Options;
    }

    private FirstMicroserviceDbContext CreateContext(params IInterceptor[] additionalInterceptors) => new(CreateOptions(additionalInterceptors));

    private async Task ResetAsync()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate + ", data.products CASCADE");
    }

    private static ProductAddedEvent Message(string name) => new()
    {
        Id = 1,
        Name = name,
        CreationDate = new DateTime(2026, 10, 31, 0, 0, 0, DateTimeKind.Utc),
        OutboxMessageId = OutboxMessageIds.New(),
    };

    private async Task<string[]> ReadNamesAsync()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        var rows = await context.OutboxMessages.ToListAsync();
        return rows.Select(row => ((ProductAddedEvent)TestDataFactory.JsonOutboxSerializer
                .Deserialize(row.Content, typeof(ProductAddedEvent), row.ContentFormat, row.ContentEncoding)!).Name)
            .Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task AmbientMessage_RepeatedAsyncSave_IsWrittenOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("first"));

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "first" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_NewMessageBetweenAsyncSaves_DoesNotReplayPreviousMessage()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("first"));
        await context.SaveChangesAsync();

        OutboxSaveChangesInterceptor.AddPendingMessage(Message("second"));
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "first", "second" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_AddedInInheritedChildFlow_DoesNotEnterParentBuffer()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("parent"));

        await Task.Run(() => OutboxSaveChangesInterceptor.AddPendingMessage(Message("child")));
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "parent" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_FailedSaveThenRetryOnSameContext_IsWrittenOnce()
    {
        await ResetAsync();
        using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Id = 17, Name = "existing" });
            await seed.SaveChangesAsync();
        }

        using var context = CreateContext();
        var duplicate = new Product { Id = 17, Name = "duplicate" };
        context.Products.Add(duplicate);
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("retry"));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.Entry(duplicate).State = EntityState.Detached;

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "retry" }, await ReadNamesAsync());
    }

    // EF reports a concurrency failure through ThrowingConcurrencyException, not SaveChangesFailed.
    [Fact]
    public async Task AmbientMessage_ConcurrencyFailureThenRetryOnSameContext_IsWrittenOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        var missing = new Product { Id = 404, Name = "missing" };
        context.Products.Remove(missing);
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("retry"));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
        context.Entry(missing).State = EntityState.Detached;

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "retry" }, await ReadNamesAsync());
    }

    [Fact]
    public void AmbientMessage_SyncConcurrencyFailure_ReleasesItForAnotherContext()
    {
        ResetAsync().GetAwaiter().GetResult();
        using (var failed = CreateContext())
        {
            failed.Products.Remove(new Product { Id = 404, Name = "missing" });
            OutboxSaveChangesInterceptor.AddPendingMessage(Message("released"));
            Assert.Throws<DbUpdateConcurrencyException>(() => failed.SaveChanges());
        }

        using var other = CreateContext();
        other.SaveChanges();

        Assert.Equal(new[] { "released" }, ReadNamesAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public async Task ContextBoundMessage_ConcurrencyFailureThenRetry_IsWrittenOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        var missing = new Product { Id = 404, Name = "missing" };
        context.Products.Remove(missing);
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
        context.Entry(missing).State = EntityState.Detached;

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "bound" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_ConcurrencyFailureSuppressedByLaterInterceptor_IsWrittenOnce()
    {
        await ResetAsync();
        using var context = CreateContext(new SuppressConcurrency());
        context.Products.Remove(new Product { Id = 404, Name = "missing" });
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("kept"));

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "kept" }, await ReadNamesAsync());
    }

    [Fact]
    public void SyncConcurrencyFailure_SuppressedByLaterInterceptor_WritesTheMessageOnce()
    {
        ResetAsync().GetAwaiter().GetResult();
        using var context = CreateContext(new SuppressConcurrency());
        context.Products.Remove(new Product { Id = 404, Name = "missing" });
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("kept"));

        context.SaveChanges();
        context.SaveChanges();

        Assert.Equal(new[] { "kept" }, ReadNamesAsync().GetAwaiter().GetResult());
    }

    // Pins pooled reuse after a concurrency failure: the next lease saves its own message once. It cannot see a leaked
    // SaveChangesFailed handler, because EF clears the context's events when it returns the context to the pool.
    [Fact]
    public async Task ConcurrencyFailure_OnPooledContext_NextLeaseWritesItsMessageOnce()
    {
        await ResetAsync();
        var factory = new PooledDbContextFactory<FirstMicroserviceDbContext>(CreateOptions(), poolSize: 1);
        var firstLease = factory.CreateDbContext();
        firstLease.Products.Remove(new Product { Id = 404, Name = "missing" });
        OutboxSaveChangesInterceptor.AddPendingMessage(firstLease, Message("abandoned"));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => firstLease.SaveChangesAsync());
        await firstLease.DisposeAsync();

        await using var secondLease = factory.CreateDbContext();
        Assert.Same(firstLease, secondLease);
        OutboxSaveChangesInterceptor.AddPendingMessage(secondLease, Message("next"));
        await secondLease.SaveChangesAsync();

        Assert.Equal(new[] { "next" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ConcurrencyFailure_InsideUserTransaction_ThenRetry_WritesTheMessageOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        var missing = new Product { Id = 404, Name = "missing" };
        context.Products.Remove(missing);
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("retry"));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
        context.Entry(missing).State = EntityState.Detached;

        await context.SaveChangesAsync();
        await transaction.CommitAsync();

        Assert.Equal(new[] { "retry" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ConcurrencyFailure_DetachesTheOutboxEntitiesAtOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        context.Products.Remove(new Product { Id = 404, Name = "missing" });
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        AssertAtMostTheBlockingRowIsTracked(context);
    }

    /// <summary>
    /// A save that ends without its rows written leaves at most one outbox row tracked: the one that blocks its attempt,
    /// <c>Added</c> without content. The context's next save removes it, or that save would fail on the database.
    /// </summary>
    private static void AssertAtMostTheBlockingRowIsTracked(DbContext context)
    {
        var tracked = context.ChangeTracker.Entries<OutboxMessageEntity>().Where(entry => entry.State != EntityState.Detached).ToArray();
        Assert.True(tracked.Length <= 1, $"{tracked.Length} outbox rows stay tracked.");
        Assert.All(tracked, entry => Assert.True(entry is { State: EntityState.Added, Entity.Content: null }, "A tracked row is not the blocking one."));
    }

    private sealed class SuppressConcurrency : SaveChangesInterceptor
    {
        public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData,
            InterceptionResult result) => InterceptionResult.Suppress();

        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(ConcurrencyExceptionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    [Fact]
    public async Task ConcurrencyFailure_ThenSaveAnsweredByEarlierInterceptor_KeepsAmbientAndBoundMessages()
    {
        await ResetAsync();
        var suppressor = new SuppressSave();
        using var context = new FirstMicroserviceDbContext(
            new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
                .UseNpgsql(TestDbContextFactory.ConnectionString)
                .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System))
                .Options);
        var missing = new Product { Id = 404, Name = "missing" };
        context.Products.Remove(missing);
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
        context.Entry(missing).State = EntityState.Detached;

        suppressor.Suppress = true;
        Assert.Equal(0, await context.SaveChangesAsync());
        Assert.Empty(await ReadNamesAsync());

        context.ChangeTracker.Clear();
        suppressor.Suppress = false;
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
    }

    // The id is the primary key: a second context that claims a released message waits on the first save's uncommitted row.
    [Fact]
    public async Task ConcurrencyFailure_SuppressedAfterAnotherContextSavedInTheFlow_WritesTheMessageOnce()
    {
        await ResetAsync();
        var suppressor = new SuppressConcurrencyAfter(async ct =>
        {
            using var other = CreateContext();
            await using var transaction = await other.Database.BeginTransactionAsync(ct);
            await other.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '750ms'", ct);
            await other.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        });
        using var context = CreateContext(suppressor);
        context.Products.Remove(new Product { Id = 404, Name = "missing" });
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("outer"));
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "outer" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task SaveAnsweredByLaterInterceptor_KeepsAmbientAndBoundMessages()
    {
        await ResetAsync();
        var suppressor = new SuppressSave { Suppress = true };
        using var context = CreateContext(suppressor); // registered after the outbox interceptor
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        Assert.Equal(0, await context.SaveChangesAsync());
        AssertAtMostTheBlockingRowIsTracked(context);

        suppressor.Suppress = false;
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
    }

    // EF runs SavingChanges before its try, so a later interceptor that throws there leaves the attempt with no callback;
    // the next save ends it as failed (owner decision A-3).
    [Fact]
    public async Task LaterInterceptorThrowsInSavingChanges_ThenRetry_WritesTheMessageOnce()
    {
        await ResetAsync();
        var thrower = new ThrowOnceInSavingChanges();
        using var context = CreateContext(thrower);
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("kept"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        await context.SaveChangesAsync();
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "kept" }, await ReadNamesAsync());
    }

    [Fact]
    public void SyncLaterInterceptorThrowsInSavingChanges_ThenRetry_WritesTheMessageOnce()
    {
        ResetAsync().GetAwaiter().GetResult();
        using var context = CreateContext(new ThrowOnceInSavingChanges());
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        Assert.Throws<InvalidOperationException>(() => context.SaveChanges());
        context.SaveChanges();
        context.SaveChanges();
        Assert.Equal(new[] { "ambient", "bound" }, ReadNamesAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public async Task LaterInterceptorThrowsInSavingChanges_OnPooledContext_NextLeaseWritesOnce()
    {
        await ResetAsync();
        var factory = new PooledDbContextFactory<FirstMicroserviceDbContext>(CreateOptions(new ThrowOnceInSavingChanges()), poolSize: 1);
        var firstLease = factory.CreateDbContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("kept"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => firstLease.SaveChangesAsync());
        await firstLease.DisposeAsync();

        await using var secondLease = factory.CreateDbContext();
        Assert.Same(firstLease, secondLease);
        await secondLease.SaveChangesAsync();
        await secondLease.SaveChangesAsync();

        Assert.Equal(new[] { "kept" }, await ReadNamesAsync());
    }

    // DetectChanges also runs before EF's try: a changed key property makes it throw after the outbox entities were added.
    [Fact]
    public async Task DetectChangesThrows_ThenRetryOnSameContext_WritesTheMessageOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        var product = new Product { Id = 17, Name = "tracked" };
        context.Products.Attach(product);
        product.Id = 18;
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());

        product.Id = 17;
        await context.SaveChangesAsync();
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
    }

    // A stuck context's next save heals it even when it has nothing to write, so the ambient claim goes back to the flow.
    [Fact]
    public async Task StaleAttempt_HealedByAnEmptySave_LetsAnotherContextWriteTheAmbientMessage()
    {
        await ResetAsync();
        using var stuck = CreateContext(new ThrowOnceInSavingChanges());
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("released"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stuck.SaveChangesAsync());

        using (var other = CreateContext())
        {
            await other.SaveChangesAsync();
            Assert.Empty(await ReadNamesAsync());
        }

        // A flow without the ambient message: this save only ends the stale attempt.
        Task<int> heal;
        using (ExecutionContext.SuppressFlow())
            heal = Task.Run(() => stuck.SaveChangesAsync());
        Assert.Equal(0, await heal);
        Assert.Empty(stuck.ChangeTracker.Entries<OutboxMessageEntity>());

        using var fresh = CreateContext();
        await fresh.SaveChangesAsync();
        Assert.Equal(new[] { "released" }, await ReadNamesAsync());
    }

    // An audit interceptor registered before the outbox one saves again from its SavedChanges: EF has written the outer
    // rows, and the outbox SavedChanges has not run yet. The nested save must end that attempt as saved, not as failed.
    [Fact]
    public async Task NestedSaveFromEarlierInterceptorsSavedChanges_WritesEachMessageOnce()
    {
        await ResetAsync();
        var notifier = new CountingNotifier();
        var nested = new SaveAgainInSavedChanges();
        await using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(nested, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier: notifier))
            .Options);
        nested.OnSaved = async ct =>
        {
            context.Products.Add(new Product { Id = 41, Name = "audit" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            await context.SaveChangesAsync(ct);
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "ambient", "bound", "nested" }, await ReadNamesAsync());
        Assert.Equal(2, notifier.Signals);
    }

    [Fact]
    public void SyncNestedSaveFromEarlierInterceptorsSavedChanges_WritesEachMessageOnce()
    {
        ResetAsync().GetAwaiter().GetResult();
        var nested = new SaveAgainInSavedChanges();
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(nested, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System))
            .Options);
        nested.OnSaved = _ =>
        {
            context.Products.Add(new Product { Id = 42, Name = "audit" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            context.SaveChanges();
            return Task.CompletedTask;
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));

        context.SaveChanges();
        context.SaveChanges();

        Assert.Equal(new[] { "ambient", "bound", "nested" }, ReadNamesAsync().GetAwaiter().GetResult());
    }

    /// <summary>Saves the context once more from its first SavedChanges, as an audit interceptor does.</summary>
    private sealed class SaveAgainInSavedChanges : SaveChangesInterceptor
    {
        private bool _done;
        public Func<CancellationToken, Task> OnSaved { get; set; } = _ => Task.CompletedTask;

        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            if (!_done) { _done = true; OnSaved(default).GetAwaiter().GetResult(); }
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (!_done) { _done = true; await OnSaved(cancellationToken); }
            return result;
        }
    }

    private sealed class CountingNotifier : IOutboxNotifier
    {
        private int _signals;
        public int Signals => Volatile.Read(ref _signals);
        public void SignalNewMessages() => Interlocked.Increment(ref _signals);
        public ValueTask WaitAsync(CancellationToken ct) => ValueTask.CompletedTask;
    }

    private sealed class ThrowOnceInSavingChanges : SaveChangesInterceptor
    {
        private bool _throw = true;
        public bool Enabled { get; set; } = true;

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            if (!Enabled || !_throw)
                return result;
            _throw = false;
            throw new InvalidOperationException("probe");
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(SavingChanges(eventData, result));
    }

    private sealed class SuppressSave : SaveChangesInterceptor
    {
        public bool Suppress { get; set; }
        public int SuppressedCount { get; init; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
            Suppress ? InterceptionResult<int>.SuppressWithResult(SuppressedCount) : result;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(SavingChanges(eventData, result));
    }

    [Fact]
    public async Task SuppressedNestedSave_DoesNotDetachTheOuterSavesOutboxRows()
    {
        await ResetAsync();
        var suppressor = new SuppressSave();
        var nested = new SaveInSavingChanges();
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System), nested)
            .Options);
        nested.Run = async ct =>
        {
            suppressor.Suppress = true;
            try { Assert.Equal(0, await context.SaveChangesAsync(ct)); }
            finally { suppressor.Suppress = false; }
        };
        context.Products.Add(new Product { Id = 91, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
        await context.SaveChangesAsync();

        using var check = TestDbContextFactory.CreateDbContext();
        Assert.True(await check.Products.AnyAsync(product => product.Id == 91));
        Assert.Equal(new[] { "outer" }, await ReadNamesAsync());
    }

    [Fact]
    public void SyncSuppressedNestedSave_DoesNotDetachTheOuterSavesOutboxRows()
    {
        ResetAsync().GetAwaiter().GetResult();
        var suppressor = new SuppressSave();
        var nested = new SaveInSavingChanges();
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System), nested)
            .Options);
        nested.Run = _ =>
        {
            suppressor.Suppress = true;
            try { Assert.Equal(0, context.SaveChanges()); }
            finally { suppressor.Suppress = false; }
            return Task.CompletedTask;
        };
        context.Products.Add(new Product { Id = 92, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
        context.SaveChanges();

        using var check = TestDbContextFactory.CreateDbContext();
        Assert.True(check.Products.Any(product => product.Id == 92));
        Assert.Equal(new[] { "outer" }, ReadNamesAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public async Task SuppressedNestedSave_FromSavedChangesOfAnEarlierInterceptor_LeavesTheOuterSaveSaved()
    {
        await ResetAsync();
        var notifier = new CountingNotifier();
        var suppressor = new SuppressSave();
        var audit = new SaveAgainInSavedChanges();
        await using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(suppressor, audit, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier: notifier))
            .Options);
        audit.OnSaved = async ct =>
        {
            suppressor.Suppress = true;
            try { Assert.Equal(0, await context.SaveChangesAsync(ct)); }
            finally { suppressor.Suppress = false; }
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "outer" }, await ReadNamesAsync());
        Assert.Equal(1, notifier.Signals);
    }

    [Fact]
    public async Task SwallowedNestedFailure_KeepsItsMessagesForTheRetry()
    {
        await ResetAsync();
        var audit = new SaveAgainInSavedChanges();
        var thrower = new ThrowOnceInSavingChanges { Enabled = false };
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(audit, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System), thrower)
            .Options);
        var nestedThrew = false;
        audit.OnSaved = async ct =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            thrower.Enabled = true;
            try { await context.SaveChangesAsync(ct); }
            catch (InvalidOperationException e) when (e.Message == "probe") { nestedThrew = true; }
            finally { thrower.Enabled = false; }
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await context.SaveChangesAsync();
        Assert.True(nestedThrew);
        Assert.Equal(new[] { "outer" }, await ReadNamesAsync());
        context.ChangeTracker.Clear();
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "nested", "outer" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task SaveAnsweredWithAPositiveCount_KeepsAmbientAndBoundMessages()
    {
        await ResetAsync();
        var suppressor = new SuppressSave { Suppress = true, SuppressedCount = 2 };
        using var context = CreateContext(suppressor); // registered after the outbox interceptor
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));

        Assert.Equal(2, await context.SaveChangesAsync());
        Assert.Empty(await ReadNamesAsync());
        AssertAtMostTheBlockingRowIsTracked(context);

        suppressor.Suppress = false;
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
    }

    // A throw before EF's try leaves the attempt open, and the flow's chain keeps the claimed ambient node, which points at the
    // attempt. The attempt must not reach the context: a discarded context would stay alive with its tracked graph.
#if DEBUG
    [Fact(Skip = "Collection is checked on Release builds only.")]
#else
    [Fact]
#endif
    public void StuckAttempt_OnADiscardedContext_DoesNotKeepTheContextAlive()
    {
        ResetAsync().GetAwaiter().GetResult();
        var context = SaveWithAThrowAndDiscard();
        for (var i = 0; i < 3 && context.IsAlive; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        Assert.False(context.IsAlive, "The stuck save attempt keeps the discarded DbContext alive.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private WeakReference SaveWithAThrowAndDiscard()
    {
        using var context = CreateContext(new ThrowOnceInSavingChanges());
        context.Products.Add(new Product { Id = 94, Name = "tracked" });
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("stuck"));
        Assert.Throws<InvalidOperationException>(() => context.SaveChanges());
        // The attempt is stuck: its entity is still tracked. Without this the test passes when no attempt was open at the throw.
        Assert.Single(context.ChangeTracker.Entries<OutboxMessageEntity>());
        return new WeakReference(context);
    }

    // EF has written and accepted the rows when the earlier interceptor's SavedChanges throws; the failure event must find
    // that evidence and end the attempt as saved, or the retry writes the same ids again (23505).
    [Fact]
    public async Task EarlierInterceptorThrowsInSavedChanges_TheRetryDoesNotWriteTheMessageAgain()
    {
        await ResetAsync();
        var thrower = new ThrowOnceInSavedChanges();
        var notifier = new CountingNotifier();
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(thrower, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier: notifier))
            .Options);
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
        // EF committed the rows before the throw, so the worker is woken as for any save.
        Assert.Equal(1, notifier.Signals);

        await context.SaveChangesAsync();
        using var other = CreateContext();
        await other.SaveChangesAsync();
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
    }

    // The nested save heals the outer attempt as not written and builds its own from the same messages; when it fails inside
    // EF's try, the outer save still writes, so the rebuilt rows must stay tracked for it.
    // With an ambient message the nested save re-claims the node the heal released; the outer save must still write it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSaveFailsInSavingChangesAndIsSwallowed_TheOuterSaveStillWritesItsOutboxRows(bool withAmbient)
    {
        await ResetAsync();
        using var cancellation = new CancellationTokenSource();
        var nested = new SaveInSavingChanges();
        using var context = CreateContext(nested, new CancelFirstCommand(cancellation));
        var nestedCanceled = false;
        nested.Run = async _ =>
        {
            try { await context.SaveChangesAsync(cancellation.Token); }
            catch (OperationCanceledException) { nestedCanceled = true; }
        };
        context.Products.Add(new Product { Id = 93, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
        if (withAmbient) OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));

        await context.SaveChangesAsync();

        Assert.True(nestedCanceled);
        using var check = TestDbContextFactory.CreateDbContext();
        Assert.True(await check.Products.AnyAsync(product => product.Id == 93));
        Assert.Equal(withAmbient ? new[] { "ambient", "outer" } : new[] { "outer" }, await ReadNamesAsync());
        // Each message is written once: another save, here and on another context, writes nothing again.
        await context.SaveChangesAsync();
        using var other = CreateContext();
        await other.SaveChangesAsync();
        Assert.Equal(withAmbient ? new[] { "ambient", "outer" } : new[] { "outer" }, await ReadNamesAsync());
    }

    // Every nested save runs in the SavingChanges of the one around it, and all of them fail inside EF's try. Each failure
    // must leave the rows tracked while a save around it may still write; two saves in the innermost SavingChanges fail in turn.
    [Theory]
    [MemberData(nameof(FailingNestedSaves))]
    public async Task NestedSavesFailAtEveryLevelAndAreSwallowed_TheOuterSaveStillWritesEachMessageOnce(
        int depth, int innermostSaves, bool sync, bool withAmbient)
    {
        await ResetAsync();
        using var context = CreateContextWithFailingNestedSaves(depth, innermostSaves, outerFails: false, sync);
        var expected = AddProductAndMessages(context, withAmbient);

        await SaveAsync(context, sync);

        await AssertWrittenOnceAsync(context, expected, sync);
    }

    public static TheoryData<int, int, bool, bool> FailingNestedSaves()
    {
        var cases = new TheoryData<int, int, bool, bool>();
        foreach (var (depth, innermostSaves) in new[] { (1, 1), (2, 1), (3, 1), (2, 2) })
        {
            foreach (var sync in new[] { false, true })
            {
                cases.Add(depth, innermostSaves, sync, false);
                cases.Add(depth, innermostSaves, sync, true);
            }
        }
        return cases;
    }

    // The outermost failure blocks the attempt: at most the blocking row stays tracked, and the retry writes each message once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSavesAndTheOuterSaveFail_ThenRetry_WritesEachMessageOnce(bool sync)
    {
        await ResetAsync();
        using var context = CreateContextWithFailingNestedSaves(depth: 2, innermostSaves: 1, outerFails: true, sync);
        var expected = AddProductAndMessages(context, withAmbient: true);

        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));
        AssertAtMostTheBlockingRowIsTracked(context);
        Assert.Empty(await ReadNamesAsync());

        await SaveAsync(context, sync);
        await AssertWrittenOnceAsync(context, expected, sync);
    }

    // Pins a known limit (docs/guide.md). The innermost failure escapes the middle save's SavingChanges, so EF calls nothing
    // back for the middle save, and the outer failure is taken for it: the attempt keeps its ambient claim, another context
    // cannot write the message, and the context's own next save writes everything once.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NestedFailureEscapesTheMiddleSave_AndTheOuterSaveFails_OnlyTheSameContextWritesTheMessages(
        bool anotherContextFirst, bool sync)
    {
        await ResetAsync();
        using var context = CreateContextWithFailingNestedSaves(depth: 2, innermostSaves: 1, outerFails: true, sync, escapeMiddle: true);
        var expected = AddProductAndMessages(context, withAmbient: true);
        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));

        if (anotherContextFirst)
        {
            using var other = CreateContext();
            await SaveAsync(other, sync);
            Assert.Empty(await ReadNamesAsync());
        }

        await SaveAsync(context, sync);
        await AssertWrittenOnceAsync(context, expected, sync);
    }

    /// <summary>
    /// A context whose save starts <paramref name="depth"/> saves, each in the SavingChanges of the one before. Every nested
    /// save fails on its command, and the save around it swallows that; with <paramref name="escapeMiddle"/> only the
    /// outermost one does, and the saves between fail in SavingChanges.
    /// </summary>
    private FirstMicroserviceDbContext CreateContextWithFailingNestedSaves(
        int depth, int innermostSaves, bool outerFails, bool sync, bool escapeMiddle = false)
    {
        // Each runs its callback once, in the first save that reaches it, so one per level nests them.
        var levels = Enumerable.Range(0, depth).Select(_ => new SaveInSavingChanges()).ToArray();
        var failures = (escapeMiddle ? 0 : depth - 1) + innermostSaves + (outerFails ? 1 : 0);
        var context = CreateContext([.. levels, new FailFirstCommands(failures)]);
        for (var i = 0; i < depth; i++)
        {
            var level = i;
            levels[level].Run = async _ =>
            {
                for (var save = level == depth - 1 ? innermostSaves : 1; save > 0; save--)
                {
                    if (escapeMiddle && level > 0) await SaveAsync(context, sync);
                    else await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));
                }
            };
        }
        return context;
    }

    private static Task<int> SaveAsync(DbContext context, bool sync) =>
        sync ? Task.FromResult(context.SaveChanges()) : context.SaveChangesAsync();

    // Not async: an async method would restore the flow's ambient messages when it returns.
    private static string[] AddProductAndMessages(FirstMicroserviceDbContext context, bool withAmbient)
    {
        context.Products.Add(new Product { Id = 97, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
        if (!withAmbient) return ["outer"];
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        return ["ambient", "outer"];
    }

    /// <summary>The product and each message are stored, and another save, here and on another context, writes nothing again.</summary>
    private async Task AssertWrittenOnceAsync(DbContext context, string[] expected, bool sync)
    {
        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.True(await check.Products.AnyAsync(product => product.Id == 97));
        Assert.Equal(expected, await ReadNamesAsync());
        await SaveAsync(context, sync);
        using var other = CreateContext();
        await SaveAsync(other, sync);
        Assert.Equal(expected, await ReadNamesAsync());
    }

    // The nested save's own message fails the id check or the serializer, and the nested save's caller swallows that. The
    // outer save must fail, with the nested error as the cause, instead of writing its business rows without that event's
    // row. The bad message stays pending for its context and fails the next save there too.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task NestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveFails(bool withAmbient, bool serializerRefuses, bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        using var context = CreateContextWithRefusingSerializer(nested);
        Exception? nestedError = null;
        nested.Run = async _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, serializerRefuses ? Message(Refused) : MessageWithAnIdTooOld("bad"));
            try { await SaveAsync(context, sync); }
            catch (Exception ex) { nestedError = ex; }
        };
        context.Products.Add(new Product { Id = 95, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
        if (withAmbient) OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));

        var error = await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 95);

        Assert.IsType(serializerRefuses ? typeof(InvalidOperationException) : typeof(ArgumentException), nestedError);
        Assert.Same(nestedError, error.InnerException);
        await Assert.ThrowsAsync(nestedError!.GetType(), () => SaveAsync(context, sync));
        Assert.Empty(await ReadNamesAsync());
    }

    /// <summary>
    /// The save fails with the error that names an event left without an outbox row, and nothing is stored: neither the
    /// product <paramref name="productId"/> nor an outbox row.
    /// </summary>
    private async Task<InvalidOperationException> AssertFailsForAnEventWithoutARowAsync(Func<Task> save, int productId)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(save);
        Assert.Contains("without an outbox row", error.Message, StringComparison.Ordinal);
        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.False(await check.Products.AnyAsync(product => product.Id == productId));
        Assert.Empty(await ReadNamesAsync());
        return error;
    }

    // Building the nested save's rows needs more than the id check and the serializer: the type id, the correlation getter
    // and an id that nothing else tracks. A failure of any of them, swallowed, must fail the outer save too.
    [Theory]
    [InlineData("unregistered type", false)]
    [InlineData("unregistered type", true)]
    [InlineData("throwing correlation", false)]
    [InlineData("throwing correlation", true)]
    [InlineData("id of the outer message", false)]
    [InlineData("id of the outer message", true)]
    [InlineData("id of an ambient message", false)]
    [InlineData("id of a tracked row", false)]
    [InlineData("id of a tracked row", true)]
    public async Task NestedSaveWhoseRowCannotBeBuilt_IsSwallowed_TheOuterSaveFails(string defect, bool sync)
    {
        await ResetAsync();
        MessageTypeHelper.Add(200_111, typeof(ThrowingCorrelation));
        var nested = new SaveInSavingChanges();
        using var context = CreateContextWithSerializer(AnyTypeSerializer, nested);
        var outer = Message("outer");
        var ambient = Message("ambient");
        var tracked = OutboxMessageIds.New();
        Exception? nestedError = null;
        nested.Run = async _ =>
        {
            switch (defect)
            {
                case "unregistered type":
                    OutboxSaveChangesInterceptor.AddPendingMessage(context, new UnregisteredEvent(OutboxMessageIds.New()));
                    break;
                case "throwing correlation":
                    OutboxSaveChangesInterceptor.AddPendingMessage(context, new ThrowingCorrelation(OutboxMessageIds.New()));
                    break;
                case "id of the outer message":
                    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bad") with { OutboxMessageId = outer.OutboxMessageId });
                    break;
                case "id of an ambient message":
                    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bad") with { OutboxMessageId = ambient.OutboxMessageId });
                    break;
                default:
                    context.OutboxMessages.Add(Row(tracked, "tracked"));
                    OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bad") with { OutboxMessageId = tracked });
                    break;
            }
            try { await SaveAsync(context, sync); }
            catch (Exception ex) { nestedError = ex; }
        };
        context.Products.Add(new Product { Id = 98, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, outer);
        OutboxSaveChangesInterceptor.AddPendingMessage(ambient);

        var error = await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 98);

        Assert.IsType<InvalidOperationException>(nestedError);
        Assert.Same(nestedError, error.InnerException);
    }

    // EF lets a new row take the id of one it is about to delete, so that id is not a duplicate.
    [Fact]
    public async Task NestedSaveWithTheIdOfARowItDeletes_ReplacesTheRow()
    {
        await ResetAsync();
        var id = OutboxMessageIds.New();
        using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.OutboxMessages.Add(Row(id, "deleted"));
            await seed.SaveChangesAsync();
        }
        var nested = new SaveInSavingChanges();
        using var context = CreateContext(nested);
        nested.Run = async _ =>
        {
            context.OutboxMessages.Remove(await context.OutboxMessages.SingleAsync(row => row.Id == id));
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("replacement") with { OutboxMessageId = id });
            await context.SaveChangesAsync();
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await context.SaveChangesAsync();

        Assert.Equal(new[] { "outer", "replacement" }, await ReadNamesAsync());
    }

    // The nested save builds the row of its own message once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSave_SerializesItsOwnMessageOnce(bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        var serialized = 0;
        using var context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (message is ProductAddedEvent { Name: "nested" } && ++serialized > 1)
                throw new InvalidOperationException("Serialized twice.");
        }), nested);
        nested.Run = _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            return SaveAsync(context, sync);
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await SaveAsync(context, sync);

        Assert.Equal(1, serialized);
        Assert.Equal(new[] { "nested", "outer" }, await ReadNamesAsync());
    }

    // While the nested save builds its rows, another context saves in the same flow and a message is added to the nested
    // save's own context. The ambient messages are the nested save's claims, so the other context does not write them; the
    // added message is taken into this save. Each is written once.
    [Fact]
    public async Task MessagesClaimedOrAddedWhileTheNestedSaveBuildsItsRows_AreWrittenOnce()
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        using var other = CreateContext();
        FirstMicroserviceDbContext? context = null;
        var interrupted = false;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (interrupted || message is not ProductAddedEvent { Name: "ambient 1" }) return;
            interrupted = true;
            other.SaveChanges();
            OutboxSaveChangesInterceptor.AddPendingMessage(context!, Message("added"));
        }), nested);
        nested.Run = _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient 1"));
            OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient 2"));
            context.SaveChanges();
            return Task.CompletedTask;
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        context.SaveChanges();

        Assert.True(interrupted);
        Assert.Equal(new[] { "added", "ambient 1", "ambient 2", "outer" }, await ReadNamesAsync());
        context.SaveChanges();
        Assert.Equal(new[] { "added", "ambient 1", "ambient 2", "outer" }, await ReadNamesAsync());
    }

    // P1 of the 2026-12-20 review. Building a row runs application code (the serializer, a correlation getter). An entity it
    // adds is written by this save, so the event it enqueues with it must be too: disposing the context loses a pending one.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task EventAddedWhileRowsAreBuilt_IsWrittenWithItsEntity(bool nestedSave, bool ambient, bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        FirstMicroserviceDbContext? context = null;
        var trigger = nestedSave ? "nested" : "outer";
        var added = false;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (added || message is not ProductAddedEvent { Name: var name } || name != trigger) return;
            added = true;
            context!.Products.Add(new Product { Id = 99, Name = "added" });
            if (ambient) OutboxSaveChangesInterceptor.AddPendingMessage(Message("added"));
            else OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("added"));
        }), nested);
        if (nestedSave)
        {
            nested.Run = _ =>
            {
                OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
                return SaveAsync(context, sync);
            };
        }
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await SaveAsync(context, sync);
        context.Dispose();

        Assert.True(added);
        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.True(await check.Products.AnyAsync(product => product.Id == 99));
        Assert.Equal(nestedSave ? new[] { "added", "nested", "outer" } : new[] { "added", "outer" }, await ReadNamesAsync());
    }

    // A message enqueued while the nested save builds its rows is checked like the others. One that fails the check fails
    // the nested save, and when that failure is swallowed, the outer save fails too.
    [Theory]
    [InlineData("id too old", false)]
    [InlineData("id too old", true)]
    [InlineData("id of the outer message", false)]
    [InlineData("id of the outer message", true)]
    public async Task NestedSave_InvalidMessageAddedWhileItBuildsItsRows_IsSwallowed_TheOuterSaveFails(string defect, bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        FirstMicroserviceDbContext? context = null;
        var outer = Message("outer");
        var added = false;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (added || message is not ProductAddedEvent { Name: "nested" }) return;
            added = true;
            OutboxSaveChangesInterceptor.AddPendingMessage(context!, defect == "id too old"
                ? MessageWithAnIdTooOld("bad")
                : Message("bad") with { OutboxMessageId = outer.OutboxMessageId });
        }), nested);
        Exception? nestedError = null;
        nested.Run = async _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            try { await SaveAsync(context, sync); }
            catch (Exception ex) { nestedError = ex; }
        };
        context.Products.Add(new Product { Id = 99, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, outer);

        var error = await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 99);

        Assert.IsType(defect == "id too old" ? typeof(ArgumentException) : typeof(InvalidOperationException), nestedError);
        Assert.Same(nestedError, error.InnerException);
    }

    // The same on a save that replaces nothing: the save fails, so the entity added with the bad message is not written. A
    // duplicate id is caught by EF's identity check when the row is added.
    [Theory]
    [InlineData("id too old", false)]
    [InlineData("id too old", true)]
    [InlineData("id of the outer message", false)]
    [InlineData("id of the outer message", true)]
    public async Task InvalidMessageAddedWhileRowsAreBuilt_FailsTheSave(string defect, bool sync)
    {
        await ResetAsync();
        FirstMicroserviceDbContext? context = null;
        var outer = Message("outer");
        var added = false;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (added || message is not ProductAddedEvent { Name: "outer" }) return;
            added = true;
            context!.Products.Add(new Product { Id = 99, Name = "added" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, defect == "id too old"
                ? MessageWithAnIdTooOld("bad")
                : Message("bad") with { OutboxMessageId = outer.OutboxMessageId });
        }));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, outer);

        await Assert.ThrowsAsync(defect == "id too old" ? typeof(ArgumentException) : typeof(InvalidOperationException),
            () => SaveAsync(context, sync));

        AssertAtMostTheBlockingRowIsTracked(context);
        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.False(await check.Products.AnyAsync(product => product.Id == 99));
        Assert.Empty(await ReadNamesAsync());
    }

    // An event that a row's serializer enqueues on a later round enqueues another: every round is taken into the save.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EventsAddedWhileTheRowsOfAddedEventsAreBuilt_AreAllWritten(bool sync)
    {
        await ResetAsync();
        FirstMicroserviceDbContext? context = null;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (message is not ProductAddedEvent { Name: var name }) return;
            var (id, next) = name switch { "outer" => (98, "a1"), "a1" => (99, "a2"), _ => (0, null) };
            if (next is null) return;
            context!.Products.Add(new Product { Id = id, Name = next });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(next));
        }));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await SaveAsync(context, sync);
        context.Dispose();

        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.Equal(2, await check.Products.CountAsync(product => product.Id == 98 || product.Id == 99));
        Assert.Equal(new[] { "a1", "a2", "outer" }, await ReadNamesAsync());
    }

    // The outer save has no event of its own. The innermost of one or two nested saves adds an entity and its event and
    // fails, and each save around it swallows that. The outer save must fail instead of storing the entity without its
    // event; once the cause is gone, a save on the same context stores both once. "bad ambient event": the outer save
    // claimed the event and built its row, and the nested save's serializer refuses it.
    [Theory]
    [MemberData(nameof(SwallowedNestedFailures))]
    public async Task NestedSaveFailsAndIsSwallowed_TheOuterSaveWithoutAnEventFails_ThenARetryStoresOnce(string failure, int levels, bool sync)
    {
        await ResetAsync();
        var refuse = false;
        var suppressor = new SuppressSave();
        using var cancellation = new CancellationTokenSource();
        var nested = Enumerable.Range(0, levels).Select(_ => new SaveInSavingChanges()).ToArray();
        using var context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, _ =>
        {
            if (refuse) throw new InvalidOperationException("The serializer refuses this message.");
        }), [.. nested, suppressor, new FailFirstCommands(failure == "database" ? 1 : 0), new CancelFirstCommand(cancellation)]);
        for (var level = 0; level < levels - 1; level++)
            nested[level].Run = async _ => await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));
        Exception? nestedError = null;
        nested[levels - 1].Run = async _ =>
        {
            context.Products.Add(new Product { Id = 97, Name = "nested" });
            if (failure != "bad ambient event") OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            refuse = failure.StartsWith("bad", StringComparison.Ordinal);
            suppressor.Suppress = failure == "answered";
            try
            {
                await (failure switch
                {
                    "canceled" => context.SaveChangesAsync(new CancellationToken(true)),
                    "canceled in EF" => context.SaveChangesAsync(cancellation.Token),
                    _ => SaveAsync(context, sync),
                });
            }
            catch (Exception ex) { nestedError = ex; }
            finally { refuse = false; suppressor.Suppress = false; }
        };
        if (failure == "bad ambient event") OutboxSaveChangesInterceptor.AddPendingMessage(Message("nested"));

        var error = await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 97);

        // An answered save failed nowhere, and EF reports its own cancellation without the exception, so the cause is EF's
        // exception for the refused row.
        if (failure is "answered" or "canceled in EF") Assert.IsType<DbUpdateException>(error.InnerException);
        else Assert.Same(nestedError, error.InnerException);
        await SaveAsync(context, sync);
        await AssertWrittenOnceAsync(context, ["nested"], sync);
    }

    public static TheoryData<string, int, bool> SwallowedNestedFailures()
    {
        var cases = new TheoryData<string, int, bool>();
        foreach (var failure in new[] { "bad event", "bad ambient event", "database", "canceled", "canceled in EF", "answered" })
        {
            foreach (var levels in new[] { 1, 2 })
            {
                cases.Add(failure, levels, false);
                if (!failure.StartsWith("canceled", StringComparison.Ordinal)) cases.Add(failure, levels, true);
            }
        }
        return cases;
    }

    // The defect as first reproduced: the serializer of the nested save's event adds an entity and enqueues an event with a
    // bad id. The nested save fails and is swallowed; the outer save, with no event of its own, must not store the entity.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSaveWhoseSerializerAddsAnEntityAndABadEvent_IsSwallowed_TheOuterSaveFails(bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        FirstMicroserviceDbContext? context = null;
        var added = false;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (added || message is not ProductAddedEvent { Name: "nested" }) return;
            added = true;
            context!.Products.Add(new Product { Id = 97, Name = "added" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, MessageWithAnIdTooOld("bad"));
        }), nested);
        Exception? nestedError = null;
        nested.Run = async _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            try { await SaveAsync(context, sync); }
            catch (Exception ex) { nestedError = ex; }
        };

        var error = await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 97);

        Assert.IsType<ArgumentException>(nestedError);
        Assert.Same(nestedError, error.InnerException);
    }

    // The same inside a transaction that the application commits after the outer save failed: nothing is stored.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NestedSaveFailsAndIsSwallowed_InATransactionThatIsCommitted_NothingIsStored(bool transactionScope, bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        using var context = CreateContextWithRefusingSerializer(nested);
        nested.Run = async _ =>
        {
            context.Products.Add(new Product { Id = 97, Name = "nested" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(Refused));
            await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));
        };

        var aborted = false;
        try
        {
            using (var scope = transactionScope ? new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled) : null)
            {
                await using var transaction = transactionScope ? null : await context.Database.BeginTransactionAsync();
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));
                Assert.Contains("without an outbox row", error.Message, StringComparison.Ordinal);
                if (transaction is not null) await transaction.CommitAsync();
                scope?.Complete();
            }
        }
        // Npgsql 11 reports at the end of the scope that the failed save rolled the transaction back; Npgsql 10 stays silent.
        catch (System.Transactions.TransactionAbortedException)
        {
            aborted = true;
        }
        Assert.Equal(transactionScope && typeof(Npgsql.NpgsqlConnection).Assembly.GetName().Version!.Major >= 11, aborted);

        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.False(await check.Products.AnyAsync(product => product.Id == 97));
        Assert.Empty(await ReadNamesAsync());
    }

    // A nested save that fails leaves a block; a second nested save that succeeds removes it and writes the entity and its
    // event, so the outer save succeeds and stores each once.
    [Theory]
    [InlineData("bad event", false)]
    [InlineData("bad event", true)]
    [InlineData("database", false)]
    [InlineData("database", true)]
    public async Task SecondNestedSaveSucceedsAfterAFailedOne_EverythingIsStoredOnce(string failure, bool sync)
    {
        await ResetAsync();
        var refuse = false;
        var nested = new SaveInSavingChanges();
        using var context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, _ =>
        {
            if (refuse) throw new InvalidOperationException("The serializer refuses this message.");
        }), nested, new FailFirstCommands(failure == "database" ? 1 : 0));
        nested.Run = async _ =>
        {
            context.Products.Add(new Product { Id = 97, Name = "nested" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            refuse = failure == "bad event";
            await Assert.ThrowsAnyAsync<Exception>(() => SaveAsync(context, sync));
            refuse = false;
            await SaveAsync(context, sync);
        };

        await SaveAsync(context, sync);

        await AssertWrittenOnceAsync(context, ["nested"], sync);
    }

    // An application's ChangeTracker handler throws while the nested save replaces the outer save's rows: StateChanged when
    // they are detached, Tracking or Tracked when the new rows are added. The nested save's caller swallows it; the outer
    // save must fail rather than store its entity with an incomplete set of rows.
    [Theory]
    [InlineData("StateChanged", false)]
    [InlineData("StateChanged", true)]
    [InlineData("Tracking", false)]
    [InlineData("Tracking", true)]
    [InlineData("Tracked", false)]
    [InlineData("Tracked", true)]
    public async Task NestedSaveWhoseTrackerHandlerThrows_IsSwallowed_TheOuterSaveFails(string handler, bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        using var context = CreateContext(nested);
        var armed = false;
        var thrown = new InvalidOperationException("The handler throws.");
        void ThrowOnce(object entity)
        {
            if (!armed || entity is not OutboxMessageEntity) return;
            armed = false;
            throw thrown;
        }
        switch (handler)
        {
            case "StateChanged": context.ChangeTracker.StateChanged += (_, e) => ThrowOnce(e.Entry.Entity); break;
            case "Tracking": context.ChangeTracker.Tracking += (_, e) => ThrowOnce(e.Entry.Entity); break;
            default: context.ChangeTracker.Tracked += (_, e) => ThrowOnce(e.Entry.Entity); break;
        }
        Exception? nestedError = null;
        nested.Run = async _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            armed = true;
            try { await SaveAsync(context, sync); }
            catch (Exception ex) { nestedError = ex; }
            armed = false;
        };
        context.Products.Add(new Product { Id = 95, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        var error = await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 95);

        Assert.Same(thrown, nestedError);
        Assert.Same(thrown, error.InnerException);
    }

    // A serializer that enqueues another event each time a row is built would never finish the save: it fails after the
    // round limit, and a nested save that fails so fails the outer save too.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EventEnqueuedEachTimeARowIsBuilt_FailsTheSaveAtTheRoundLimit(bool nestedSave, bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        FirstMicroserviceDbContext? context = null;
        var enqueued = 0;
        // Bounded here, so a save without a round limit ends and fails the test instead of running forever.
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (message is ProductAddedEvent { Name: "loop" } && ++enqueued < 1000)
                OutboxSaveChangesInterceptor.AddPendingMessage(context!, Message("loop"));
        }), nested);
        Exception? nestedError = null;
        void AddEntityAndEvent()
        {
            context!.Products.Add(new Product { Id = 97, Name = "loop" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("loop"));
        }
        if (nestedSave)
        {
            nested.Run = async _ =>
            {
                AddEntityAndEvent();
                try { await SaveAsync(context, sync); }
                catch (Exception ex) { nestedError = ex; }
            };
        }
        else
        {
            AddEntityAndEvent();
        }

        var limit = nestedSave
            ? (await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 97)).InnerException
            : await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));

        Assert.Contains("enqueues another event each time a row is built", Assert.IsType<InvalidOperationException>(limit).Message,
            StringComparison.Ordinal);
        if (nestedSave) Assert.Same(nestedError, limit);
        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.False(await check.Products.AnyAsync(product => product.Id == 97));
        Assert.Empty(await ReadNamesAsync());
    }

    // The token is checked before each round's rows are built: a cancellation while the first round is built stops the
    // save before EF sends a command, and the retry writes each event once.
    [Fact]
    public async Task SaveCanceledBetweenRounds_ThenRetry_WritesEachEventOnce()
    {
        await ResetAsync();
        using var cancellation = new CancellationTokenSource();
        var recorder = new RecordCommands();
        var addedSerialized = 0;
        FirstMicroserviceDbContext? context = null;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (message is ProductAddedEvent { Name: "added" }) addedSerialized++;
            if (cancellation.IsCancellationRequested || message is not ProductAddedEvent { Name: "outer" }) return;
            context!.Products.Add(new Product { Id = 97, Name = "added" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("added"));
            cancellation.Cancel();
        }), recorder);
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));

        Assert.Empty(recorder.Commands);
        Assert.Equal(0, addedSerialized);
        await context.SaveChangesAsync();
        await AssertWrittenOnceAsync(context, ["added", "outer"], sync: false);
    }

    // A blocked save releases its ambient claims at once, so another context writes the ambient event; the blocked context's
    // next save removes the block and writes nothing again.
    [Fact]
    public async Task BlockedSave_ReleasesItsAmbientEvent_AnotherContextWritesIt()
    {
        await ResetAsync();
        var suppressor = new SuppressSave { Suppress = true };
        using var context = CreateContext(suppressor); // registered after the outbox interceptor
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("released"));
        Assert.Equal(0, await context.SaveChangesAsync());

        using (var other = CreateContext())
            await other.SaveChangesAsync();
        Assert.Equal(new[] { "released" }, await ReadNamesAsync());

        suppressor.Suppress = false;
        Assert.Equal(0, await context.SaveChangesAsync());
        Assert.Equal(new[] { "released" }, await ReadNamesAsync());
    }

    // A pooled context returned while its save is blocked comes back clean: the next lease writes only its own event.
    [Fact]
    public async Task BlockedContext_OnPooledContext_NextLeaseIsClean()
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        var factory = new PooledDbContextFactory<FirstMicroserviceDbContext>(CreateOptions(nested), poolSize: 1);
        var firstLease = factory.CreateDbContext();
        nested.Run = async _ =>
        {
            firstLease.Products.Add(new Product { Id = 97, Name = "abandoned" });
            OutboxSaveChangesInterceptor.AddPendingMessage(firstLease, MessageWithAnIdTooOld("abandoned"));
            await Assert.ThrowsAsync<ArgumentException>(() => firstLease.SaveChangesAsync());
        };
        await AssertFailsForAnEventWithoutARowAsync(() => firstLease.SaveChangesAsync(), 97);
        await firstLease.DisposeAsync();

        await using var secondLease = factory.CreateDbContext();
        Assert.Same(firstLease, secondLease);
        Assert.Empty(secondLease.ChangeTracker.Entries<OutboxMessageEntity>());
        OutboxSaveChangesInterceptor.AddPendingMessage(secondLease, Message("next"));
        await secondLease.SaveChangesAsync();

        Assert.Equal(new[] { "next" }, await ReadNamesAsync());
    }

    // The first save throws after the attempt subscribed its handlers. A drop that forgot the one for failures would count the
    // later nested failure twice, and that blocks the rows the save around it still writes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DroppedAttempt_LeavesNoFailureHandlerOnTheContext(bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        // The throw comes before the nested interceptor, so that one runs its callback in the second save.
        using var context = CreateContext(new ThrowOnceInSavingChanges(), nested, new FailFirstCommands(1));
        nested.Run = _ => Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("dropped"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));

        OutboxSaveChangesInterceptor.DropPendingMessages(context);
        context.ChangeTracker.Clear();

        var expected = AddProductAndMessages(context, withAmbient: false);
        await SaveAsync(context, sync);
        await AssertWrittenOnceAsync(context, expected, sync);
    }

    // A drop beside adds on other threads: each event is dropped or stored once, and the context stays usable.
    [Fact]
    public async Task Drop_WhileOtherThreadsAdd_KeepsTheContextUsable()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("first use"));
        var adds = Enumerable.Range(0, 4).Select(thread => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
                OutboxSaveChangesInterceptor.AddPendingMessage(context, Message($"{thread}-{i}"));
        })).ToArray();
        while (!Task.WhenAll(adds).IsCompleted)
            OutboxSaveChangesInterceptor.DropPendingMessages(context);
        await Task.WhenAll(adds);

        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("last"));
        await context.SaveChangesAsync();

        var stored = await ReadNamesAsync();
        Assert.Contains("last", stored);
        Assert.Equal(stored.Distinct(StringComparer.Ordinal).Count(), stored.Length);
    }

    // Every failed EF inbox attempt runs the drop, also on contexts that never publish.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void Drop_OnAContextWithoutEvents_AllocatesNothing()
    {
        using var plain = new DbContext(new DbContextOptionsBuilder().Options); // no provider, no IOutboxDbContext
        using var context = TestDbContextFactory.CreateDbContext(); // no outbox interceptor
        OutboxSaveChangesInterceptor.DropPendingMessages(plain);
        OutboxSaveChangesInterceptor.DropPendingMessages(context);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            OutboxSaveChangesInterceptor.DropPendingMessages(plain);
            OutboxSaveChangesInterceptor.DropPendingMessages(context);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // The first add on each context looks for the interceptor; with a new context per request that is once a message.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void FindInterceptor_AllocatesNothing()
    {
        var find = typeof(OutboxSaveChangesInterceptor)
            .GetMethod("FindInterceptor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<Func<DbContext, OutboxSaveChangesInterceptor?>>();
        using var context = CreateContext();
        using var without = TestDbContextFactory.CreateDbContext(); // no outbox interceptor: both lists are searched
        Assert.NotNull(find(context));
        Assert.Null(find(without));

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) { find(context); find(without); }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // A save on a blocked context that fails for another reason keeps EF's own exception: an error that is not PostgreSQL's,
    // another SQLSTATE, and a NOT NULL violation on a column that is not the outbox content.
    [Theory]
    [InlineData("probe", false)]
    [InlineData("probe", true)]
    [InlineData("23505", false)]
    [InlineData("23505", true)]
    [InlineData("23502", false)]
    [InlineData("23502", true)]
    public async Task UnrelatedDatabaseErrorOnABlockedContext_KeepsEFsException(string failure, bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        Exception own = failure == "probe"
            ? new InvalidOperationException("probe")
            : new Npgsql.PostgresException("own", "ERROR", "ERROR", failure, schemaName: "data", tableName: "products",
                columnName: failure == "23502" ? "name" : null);
        using var context = CreateContextWithRefusingSerializer(nested, new FailFirstCommands(1, own));
        nested.Run = async _ =>
        {
            context.Products.Add(new Product { Id = 97, Name = "nested" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(Refused));
            await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));
        };

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));

        Assert.Same(own, error.InnerException);
        Assert.Empty(await ReadNamesAsync());
    }

    // The application accepts the changes of a save that was answered without a write, which makes the blocking row
    // Unchanged. A blocked attempt never counts as written, so the next save still writes the event.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationAcceptsTheChangesOfABlockedSave_TheNextSaveWritesTheEvent(bool sync)
    {
        await ResetAsync();
        var suppressor = new SuppressSave { Suppress = true };
        using var context = CreateContext(suppressor); // registered after the outbox interceptor
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        await SaveAsync(context, sync);
        context.ChangeTracker.AcceptAllChanges();

        suppressor.Suppress = false;
        await SaveAsync(context, sync);
        Assert.Equal(new[] { "bound" }, await ReadNamesAsync());
    }

    // A swallowed nested failure blocks the context; a later interceptor then answers the outer save with a count and
    // acceptAllChangesOnSuccess false. That count is no evidence for a blocked attempt, so the event stays for the next save.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedSaveAnsweredWithACountWithoutAcceptingChanges_KeepsTheEvent(bool sync)
    {
        await ResetAsync();
        var refuse = true;
        var nested = new SaveInSavingChanges();
        var suppressor = new SuppressSave { SuppressedCount = 5 };
        using var context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, _ =>
        {
            if (refuse) throw new InvalidOperationException("The serializer refuses this message.");
        }), nested, suppressor);
        nested.Run = async _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));
            suppressor.Suppress = true;
        };
        Assert.Equal(5, sync ? context.SaveChanges(false) : await context.SaveChangesAsync(false));

        refuse = false;
        suppressor.Suppress = false;
        await SaveAsync(context, sync);
        Assert.Equal(new[] { "nested" }, await ReadNamesAsync());
    }

    // The token is canceled while the save's last round of rows is built. EF sees it in its own try, so the save is blocked:
    // at most the blocking row stays tracked, another context can write the ambient event at once, and the retry writes the
    // bound one once.
    [Fact]
    public async Task SaveCanceledWhileItsLastRoundIsBuilt_IsBlocked_AnotherContextWritesTheAmbientEvent()
    {
        await ResetAsync();
        using var cancellation = new CancellationTokenSource();
        using var context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, _ => cancellation.Cancel()));
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));
        AssertAtMostTheBlockingRowIsTracked(context);

        using (var other = CreateContext())
            await other.SaveChangesAsync();
        Assert.Equal(new[] { "ambient" }, await ReadNamesAsync());
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task SaveWithoutEvents_WithACanceledToken_StillThrows()
    {
        await ResetAsync();
        using var context = CreateContext();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(new CancellationToken(true)));
    }

    // The save that replaces a blocked attempt fails too, so it blocks again and releases the ambient claim at once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveFailsTwice_AnotherContextWritesTheAmbientEvent(bool sync)
    {
        await ResetAsync();
        using var context = CreateContext(new FailFirstCommands(2));
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));
        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));

        using var other = CreateContext();
        await SaveAsync(other, sync);
        Assert.Equal(new[] { "ambient" }, await ReadNamesAsync());
    }

    // A Tracking handler throws for every outbox row after the first, so the block cannot add a marker row: it must keep
    // the nested save's first row, which is still tracked, as the blocking one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSaveWhoseTrackingHandlerThrowsForEveryLaterRow_IsSwallowed_TheOuterSaveFails(bool sync)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        using var context = CreateContext(nested);
        var rows = 0;
        context.ChangeTracker.Tracking += (_, e) =>
        {
            if (e.Entry.Entity is OutboxMessageEntity && ++rows > 1) throw new InvalidOperationException("The handler throws.");
        };
        nested.Run = async _ =>
        {
            context.Products.Add(new Product { Id = 97, Name = "nested" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("one"));
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("two"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));
        };

        await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 97);
    }

    // A nested save that an earlier interceptor answers writes no row for the event it brought. An outer save with an event
    // of its own writes that row too, as for a nested save that a later interceptor answers. Without one, the outer save
    // must fail instead of storing the entity without that row, and the retry stores each once.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NestedSaveAnsweredByAnEarlierInterceptor_TheOuterSaveFails_ThenARetryStoresOnce(bool outerEvent, bool sync)
    {
        await ResetAsync();
        var suppressor = new SuppressSave();
        var nested = new SaveInSavingChanges();
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System), nested)
            .Options);
        nested.Run = async _ =>
        {
            context.Products.Add(new Product { Id = 97, Name = "nested" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            suppressor.Suppress = true;
            try { Assert.Equal(0, await SaveAsync(context, sync)); }
            finally { suppressor.Suppress = false; }
        };
        if (outerEvent) OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        if (outerEvent)
        {
            await SaveAsync(context, sync);
        }
        else
        {
            var error = await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 97);
            Assert.IsType<DbUpdateException>(error.InnerException);
            await SaveAsync(context, sync);
        }
        await AssertWrittenOnceAsync(context, outerEvent ? ["nested", "outer"] : ["nested"], sync);
    }

    // An ambient event enqueued while the rows are built belongs to that save. The save fails; by the retry the async flow
    // that enqueued the event has ended, and the retry on the same context still writes it with its entity.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmbientEventAddedWhileRowsAreBuilt_SaveFails_TheRetryWritesIt(bool sync)
    {
        await ResetAsync();
        var added = false;
        FirstMicroserviceDbContext? context = null;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (added || message is not ProductAddedEvent { Name: "outer" }) return;
            added = true;
            context!.Products.Add(new Product { Id = 97, Name = "added" });
            OutboxSaveChangesInterceptor.AddPendingMessage(Message("added"));
        }), new FailFirstCommands(1));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));
        await SaveAsync(context, sync);

        await AssertWrittenOnceAsync(context, ["added", "outer"], sync);
    }

    // The serializer of row "first" adds an entity and enqueues its ambient event; row "second" then fails in the same round.
    // The event must stay with the context although its round never completed: an async save, or a nested save in an async
    // hook, restores the flow that holds it. The retry on the same context writes it with its entity.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AmbientEventEnqueuedInARoundThatFails_TheRetryWritesIt(bool nestedSave, bool sync)
    {
        await ResetAsync();
        var refuse = true;
        var added = false;
        var nested = new SaveInSavingChanges();
        FirstMicroserviceDbContext? context = null;
        using var created = context = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (message is ProductAddedEvent { Name: "first" } && !added)
            {
                added = true;
                context!.Products.Add(new Product { Id = 97, Name = "added" });
                OutboxSaveChangesInterceptor.AddPendingMessage(Message("added"));
            }
            if (message is ProductAddedEvent { Name: "second" } && refuse) throw new InvalidOperationException("The serializer refuses this message.");
        }), nested);
        if (nestedSave)
        {
            nested.Run = async _ =>
            {
                OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("first"));
                OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("second"));
                await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));
            };
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
            await AssertFailsForAnEventWithoutARowAsync(() => SaveAsync(context, sync), 97);
        }
        else
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("first"));
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("second"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(context, sync));
        }

        refuse = false;
        await SaveAsync(context, sync);
        await AssertWrittenOnceAsync(context, nestedSave ? ["added", "first", "outer", "second"] : ["added", "first", "second"], sync);
    }

    // A nested save with a token that is already canceled, whose caller swallows the cancellation. When it brought an entity
    // and an event of its own, answered by an earlier interceptor or not, that event would be left without a row: the outer
    // save fails, and the retry stores everything once. Without an event of its own nothing is left without a row, so the
    // outer save writes its event as usual.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task NestedSaveWithACanceledToken_IsSwallowed_TheOuterSaveFailsOnlyForAnEventWithoutARow(bool answered, bool nestedEvent)
    {
        await ResetAsync();
        var suppressor = new SuppressSave();
        var nested = new SaveInSavingChanges();
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System), nested)
            .Options);
        nested.Run = async _ =>
        {
            context.Products.Add(new Product { Id = 97, Name = "nested" });
            if (nestedEvent) OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested"));
            suppressor.Suppress = answered;
            try { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(new CancellationToken(true))); }
            finally { suppressor.Suppress = false; }
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        if (nestedEvent)
            await AssertFailsForAnEventWithoutARowAsync(() => context.SaveChangesAsync(), 97);
        await context.SaveChangesAsync();
        await AssertWrittenOnceAsync(context, nestedEvent ? ["nested", "outer"] : ["outer"], sync: false);
    }

    // An earlier interceptor answers a save with an event, with a count as large as its rows and without accepting the
    // changes. The answer is no evidence of a write: the event is kept, the notifier is not signalled, and after the
    // application accepts the changes the next save writes it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAnsweredByAnEarlierInterceptorWithACountWithoutAcceptingChanges_KeepsTheEvent(bool sync)
    {
        await ResetAsync();
        var notifier = new CountingNotifier();
        var suppressor = new SuppressSave { Suppress = true, SuppressedCount = 1 };
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier: notifier))
            .Options);
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("answered"));

        Assert.Equal(1, sync ? context.SaveChanges(false) : await context.SaveChangesAsync(false));
        Assert.Equal(0, notifier.Signals);
        context.ChangeTracker.AcceptAllChanges();

        suppressor.Suppress = false;
        context.Products.Add(new Product { Id = 97, Name = "later" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("later"));
        await SaveAsync(context, sync);
        Assert.Equal(1, notifier.Signals);
        await AssertWrittenOnceAsync(context, ["answered", "later"], sync);
    }

    // The outer save has an event. A nested save that an earlier interceptor answers has none; inside it, a second nested save
    // with an event of its own fails in the database and is swallowed. The answered save still owes its callback, which must
    // not end the second save's attempt as failed: the outer save can still write both events.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedFailureInsideAnAnsweredNestedSave_IsSwallowed_TheOuterSaveWritesEachEvent(bool sync)
    {
        await ResetAsync();
        var suppressor = new SuppressSave();
        var middle = new SaveInSavingChanges();
        var inner = new SaveInSavingChanges();
        using var context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(suppressor, new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System),
                middle, inner, new FailFirstCommands(1))
            .Options);
        middle.Run = async _ =>
        {
            suppressor.Suppress = true;
            try { Assert.Equal(0, await SaveAsync(context, sync)); }
            finally { suppressor.Suppress = false; }
        };
        inner.Run = async _ =>
        {
            suppressor.Suppress = false;
            context.Products.Add(new Product { Id = 97, Name = "inner" });
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("inner"));
            await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));
            suppressor.Suppress = true;
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        await SaveAsync(context, sync);
        await AssertWrittenOnceAsync(context, ["inner", "outer"], sync);
    }

    // Three contexts share one flow's ambient chain. While context c builds its rows, context b writes the ambient event that
    // was the newest when c started, context a fails and releases an older one, and c's serializer enqueues a new ambient
    // event with c's entity. c takes only the new event; the older one stays free, so a's retry writes it with a's entity.
    [Fact]
    public async Task AmbientEventEnqueuedWhileRowsAreBuilt_LeavesAnOlderEventReleasedMeanwhileToItsContext()
    {
        await ResetAsync();
        using var entered = new SemaphoreSlim(0);
        using var proceed = new SemaphoreSlim(0);
        using var a = CreateContext(new FailFirstCommandAtAGate(entered, proceed));
        a.Products.Add(new Product { Id = 97, Name = "older" });
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("older"));
        var aSave = Task.Run(() => a.SaveChangesAsync());
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30)));

        OutboxSaveChangesInterceptor.AddPendingMessage(Message("seen"));
        using var b = CreateContext(new ThrowOnceInSavingChanges());
        Assert.Throws<InvalidOperationException>(() => b.SaveChanges());

        var gated = false;
        FirstMicroserviceDbContext? c = null;
        using var created = c = CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (gated || message is not ProductAddedEvent { Name: "c" }) return;
            gated = true;
            b.SaveChanges();
            proceed.Release();
            if (!((IAsyncResult)aSave).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("a did not fail.");
            c!.Products.Add(new Product { Id = 98, Name = "newer" });
            OutboxSaveChangesInterceptor.AddPendingMessage(Message("newer"));
        }), new FailFirstCommands(1));
        OutboxSaveChangesInterceptor.AddPendingMessage(c, Message("c"));
        Assert.Throws<DbUpdateException>(() => c.SaveChanges());
        await Assert.ThrowsAsync<DbUpdateException>(() => aSave);

        await a.SaveChangesAsync();
        await AssertWrittenOnceAsync(a, ["older", "seen"], sync: false);
    }

    /// <summary>The first command signals <c>entered</c>, waits until <c>proceed</c> is released, then fails.</summary>
    private sealed class FailFirstCommandAtAGate(SemaphoreSlim entered, SemaphoreSlim proceed) : DbCommandInterceptor
    {
        private int _gate = 1;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _gate, 0) == 0)
                return result;
            entered.Release();
            if (!await proceed.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None))
                throw new TimeoutException("The gate was not opened.");
            throw new InvalidOperationException("probe");
        }
    }

    // Breaks rule 4 (a save from a ChangeTracker handler): the nested save ends the attempt whose row is being tracked. The
    // next attempt must not take that row's entry as its evidence, or its committed save is read as failed and written again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveFromATrackedHandler_LaterSavesWriteEachEventOnce(bool sync)
    {
        await ResetAsync();
        using var context = CreateContext();
        var save = true;
        context.ChangeTracker.Tracked += (_, e) =>
        {
            if (!save || e.Entry.Entity is not OutboxMessageEntity) return;
            save = false;
            context.SaveChanges();
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("first"));
        await SaveAsync(context, sync);
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("second"));
        await SaveAsync(context, sync);
        await SaveAsync(context, sync);

        Assert.Equal(new[] { "first", "second" }, await ReadNamesAsync());
    }

    // The id check of an event enqueued while rows are built reads the clock after it was enqueued: with no skew allowed, an
    // id taken later than the save's first reading still passes.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EventAddedWhileRowsAreBuilt_IsCheckedAgainstTheClockAfterItsEnqueue(bool nestedSave, bool sync)
    {
        await ResetAsync();
        var clock = new SettableClock { Now = DateTimeOffset.UtcNow };
        var nested = new SaveInSavingChanges();
        var trigger = nestedSave ? "nested" : "outer";
        var added = false;
        FirstMicroserviceDbContext? context = null;
        var serializer = new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (added || message is not ProductAddedEvent { Name: var name } || name != trigger) return;
            added = true;
            clock.Now += TimeSpan.FromMinutes(1);
            OutboxSaveChangesInterceptor.AddPendingMessage(context!, Message("added") with { OutboxMessageId = OutboxMessageIds.New(clock.Now) });
        });
        using var created = context = new FirstMicroserviceDbContext(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(new OutboxSaveChangesInterceptor(serializer, clock, maxIdClockSkew: TimeSpan.Zero), nested)
            .Options);
        if (nestedSave)
        {
            nested.Run = _ =>
            {
                OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("nested") with { OutboxMessageId = OutboxMessageIds.New(clock.Now) });
                return SaveAsync(context, sync);
            };
        }
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer") with { OutboxMessageId = OutboxMessageIds.New(clock.Now) });

        await SaveAsync(context, sync);

        Assert.True(added);
        Assert.Equal(nestedSave ? new[] { "added", "nested", "outer" } : new[] { "added", "outer" }, await ReadNamesAsync());
    }

    private sealed class SettableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record UnregisteredEvent(Guid OutboxMessageId) : IOutboxEvent;

    private sealed record ThrowingCorrelation(Guid OutboxMessageId) : IOutboxEvent, IOutboxCorrelated
    {
        Guid? IOutboxCorrelated.CorrelationId => throw new InvalidOperationException("The correlation getter throws.");
    }

    /// <summary>Serializes a type without a registration too, so only the type lookup can refuse it.</summary>
    private static SystemTextJsonOutboxSerializer AnyTypeSerializer => new(new System.Text.Json.JsonSerializerOptions
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    });

    private static OutboxMessageEntity Row(Guid id, string name)
    {
        var (content, encoding) = TestDataFactory.JsonOutboxSerializer.Serialize(Message(name) with { OutboxMessageId = id }, typeof(ProductAddedEvent));
        return new OutboxMessageEntity
        {
            Id = id, TypeId = TestDataFactory.ProductAddedEventTypeId, Content = content,
            ContentFormat = TestDataFactory.JsonOutboxSerializer.Format, ContentEncoding = encoding,
        };
    }

    private FirstMicroserviceDbContext CreateContextWithRefusingSerializer(params IInterceptor[] additionalInterceptors) =>
        CreateContextWithSerializer(new ObservedSerializer(TestDataFactory.JsonOutboxSerializer, message =>
        {
            if (message is ProductAddedEvent { Name: Refused }) throw new InvalidOperationException("The serializer refuses this message.");
        }), additionalInterceptors);

    private FirstMicroserviceDbContext CreateContextWithSerializer(IOutboxSerializer serializer, params IInterceptor[] additionalInterceptors) =>
        new(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString)
            .AddInterceptors(new OutboxSaveChangesInterceptor(serializer, TimeProvider.System))
            .AddInterceptors(additionalInterceptors)
            .Options);

    /// <summary>An id whose time is the Unix epoch, before the 2020-01-01 floor of the id check.</summary>
    private static ProductAddedEvent MessageWithAnIdTooOld(string name) =>
        Message(name) with { OutboxMessageId = new Guid("00000000-0000-7000-8000-000000000001") };

    /// <summary>The name of the message that <see cref="CreateContextWithRefusingSerializer"/>'s serializer refuses.</summary>
    private const string Refused = "unserializable";

    /// <summary>A serializer that shows each message to <paramref name="serializing"/> first, which may throw.</summary>
    private sealed class ObservedSerializer(IOutboxSerializer inner, Action<object> serializing) : IOutboxSerializer
    {
        public OutboxContentFormat Format => inner.Format;
        public OutboxSerializedContent Serialize<T>(T outboxMessagePayload) => Serialize(outboxMessagePayload!, typeof(T));
        public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, System.Buffers.IBufferWriter<byte> bufferWriter) =>
            ((IOutboxSerializer)this).Serialize(outboxMessagePayload!, typeof(T), bufferWriter);
        public OutboxSerializedContent Serialize(object message, Type type)
        {
            serializing(message);
            return inner.Serialize(message, type);
        }
        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
            inner.Deserialize(data, type, format, encoding);
    }

    // SaveChanges(acceptAllChangesOnSuccess: false) is EF's pattern with a retrying execution strategy: the rows stay Added
    // after a real write, so only the saved count says the attempt was written. Read as failed, the bound row is written again
    // by the next save on this context and the released ambient row by another context (23505).
    [Fact]
    public async Task SaveWithoutAcceptingChanges_InATransaction_ThenAcceptAll_WritesEachMessageOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await context.SaveChangesAsync(acceptAllChangesOnSuccess: false);
            await transaction.CommitAsync();
        }
        context.ChangeTracker.AcceptAllChanges();
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());

        await context.SaveChangesAsync();
        using var other = CreateContext();
        await other.SaveChangesAsync();
        Assert.Equal(new[] { "ambient", "bound" }, await ReadNamesAsync());
    }

    [Fact]
    public void SyncSaveWithoutAcceptingChanges_InATransaction_ThenAcceptAll_WritesEachMessageOnce()
    {
        ResetAsync().GetAwaiter().GetResult();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound"));
        using (var transaction = context.Database.BeginTransaction())
        {
            context.SaveChanges(acceptAllChangesOnSuccess: false);
            transaction.Commit();
        }
        context.ChangeTracker.AcceptAllChanges();
        Assert.Equal(new[] { "ambient", "bound" }, ReadNamesAsync().GetAwaiter().GetResult());

        context.SaveChanges();
        using var other = CreateContext();
        other.SaveChanges();
        Assert.Equal(new[] { "ambient", "bound" }, ReadNamesAsync().GetAwaiter().GetResult());
    }

    private sealed class ThrowOnceInSavedChanges : SaveChangesInterceptor
    {
        private bool _throw = true;

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (!_throw)
                return ValueTask.FromResult(result);
            _throw = false;
            throw new InvalidOperationException("probe");
        }
    }

    /// <summary>Runs a callback from its first SavingChanges, after the outbox interceptor has built its attempt.</summary>
    private sealed class SaveInSavingChanges : SaveChangesInterceptor
    {
        private bool _invoked;
        public Func<CancellationToken, Task> Run { get; set; } = _ => Task.CompletedTask;

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            if (!_invoked)
            {
                _invoked = true;
                Run(default).GetAwaiter().GetResult();
            }
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_invoked)
            {
                _invoked = true;
                await Run(cancellationToken);
            }
            return result;
        }
    }

    private sealed class SuppressConcurrencyAfter(Func<CancellationToken, Task> callback) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
            ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await callback(cancellationToken);
            return InterceptionResult.Suppress();
        }
    }

    [Fact]
    public async Task AmbientMessage_CanceledSaveThenRetry_IsWrittenOnce()
    {
        await ResetAsync();
        using var context = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("retry"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();

        Assert.Equal(new[] { "retry" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ContextBoundMessage_AnotherContextCannotConsumeIt()
    {
        await ResetAsync();
        using var owner = CreateContext();
        using var other = CreateContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(owner, Message("owner"));

        await other.SaveChangesAsync();
        Assert.Empty(await ReadNamesAsync());
        await owner.SaveChangesAsync();
        await owner.SaveChangesAsync();

        Assert.Equal(new[] { "owner" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ContextBoundMessage_FailedSaveDoesNotMoveItToAnotherContext()
    {
        await ResetAsync();
        using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Id = 17, Name = "existing" });
            await seed.SaveChangesAsync();
        }

        using var owner = CreateContext();
        using var other = CreateContext();
        var duplicate = new Product { Id = 17, Name = "duplicate" };
        owner.Products.Add(duplicate);
        OutboxSaveChangesInterceptor.AddPendingMessage(owner, typeof(ProductAddedEvent), Message("owner"));
        await Assert.ThrowsAsync<DbUpdateException>(() => owner.SaveChangesAsync());

        await other.SaveChangesAsync();
        Assert.Empty(await ReadNamesAsync());
        owner.Entry(duplicate).State = EntityState.Detached;
        await owner.SaveChangesAsync();
        Assert.Equal(new[] { "owner" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ContextBoundMessage_DisposedPooledContext_DoesNotLeakIntoNextLease()
    {
        await ResetAsync();
        var factory = new PooledDbContextFactory<FirstMicroserviceDbContext>(CreateOptions(), poolSize: 1);
        var firstLease = factory.CreateDbContext();
        OutboxSaveChangesInterceptor.AddPendingMessage(firstLease, Message("abandoned"));
        await firstLease.DisposeAsync();

        await using var secondLease = factory.CreateDbContext();
        Assert.Same(firstLease, secondLease);
        await secondLease.SaveChangesAsync();

        Assert.Empty(await ReadNamesAsync());
    }

    [Fact]
    public async Task AmbientMessage_CanceledAfterMaterialization_DetachesSnapshotForRetry()
    {
        await ResetAsync();
        using var cancellation = new CancellationTokenSource();
        using var context = CreateContext(new CancelFirstCommand(cancellation));
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("retry"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));
        AssertAtMostTheBlockingRowIsTracked(context);

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "retry" }, await ReadNamesAsync());
    }

    // The dispatch state holds its column default on every new row (O-6) and the mapping says EF never generates it, so the
    // INSERT leaves those columns out and reads nothing back. With only HasDefaultValue(0), EF added RETURNING retry_count to
    // every row; before O-6 it sent all five columns.
    [Fact]
    public async Task AmbientMessage_Saved_InsertsTheOutboxRowWithoutReadingItBack()
    {
        await ResetAsync();
        var recorder = new RecordCommands();
        using var context = CreateContext(recorder);
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("first"));

        await context.SaveChangesAsync();

        var inserts = recorder.Commands.Where(sql => sql.Contains(TestSchema.In("INSERT INTO outbox."), StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(inserts);
        Assert.All(inserts, sql => Assert.DoesNotContain("RETURNING", sql, StringComparison.Ordinal));
        foreach (var column in new[] { "processed_on_utc", "error", "retry_count", "next_retry_at", "failed_permanently_on_utc" })
            Assert.All(inserts, sql => Assert.DoesNotContain(column, sql, StringComparison.Ordinal));
        using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, (await verify.OutboxMessages.SingleAsync()).RetryCount);
    }

    // A context-bound message is a value entry in its context's list (M14): no object per message once the list has grown.
    // Before, each was a 72 B node with its claim state. The absolute bound holds for optimized code only.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task ContextBoundMessage_Buffered_AllocatesNoObjectPerMessage()
    {
        await ResetAsync();
        using var context = CreateContext();
        // A first save leaves the context's buffer at its grown capacity, so the measured adds only add.
        foreach (var message in Enumerable.Range(0, 100).Select(i => Message("first " + i)).ToArray())
            OutboxSaveChangesInterceptor.AddPendingMessage(context, message);
        await context.SaveChangesAsync();
        var messages = Enumerable.Range(0, 100).Select(i => Message("second " + i)).ToArray();

        var before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var message in messages)
            OutboxSaveChangesInterceptor.AddPendingMessage(context, message);
        var perMessage = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)messages.Length;

        Assert.True(perMessage < 8, $"Buffering a message allocated {perMessage:F1} B.");
    }

    // M14: the save claims the context's entries by their count, so one added while EF runs the save's commands stays pending
    // for the next save, and a failed save keeps the claimed ones for its retry, in add order.
    [Fact]
    public async Task ContextBoundMessage_AddedDuringSave_StaysForTheNextSave()
    {
        await ResetAsync();
        FirstMicroserviceDbContext? target = null;
        using var context = CreateContext(new AddDuringFirstCommand(() => target!, Message("during")));
        target = context;
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("before"));

        await context.SaveChangesAsync();
        Assert.Equal(new[] { "before" }, await ReadNamesAsync());

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "before", "during" }, await ReadNamesAsync());
    }

    [Fact]
    public async Task ContextBoundMessages_FailedSaveThenRetry_AreWrittenOnceWithTheAmbientOne()
    {
        await ResetAsync();
        using var cancellation = new CancellationTokenSource();
        using var context = CreateContext(new CancelFirstCommand(cancellation));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound 1"));
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("bound 2"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.SaveChangesAsync(cancellation.Token));
        AssertAtMostTheBlockingRowIsTracked(context);

        await context.SaveChangesAsync();
        await context.SaveChangesAsync();
        Assert.Equal(new[] { "ambient", "bound 1", "bound 2" }, await ReadNamesAsync());
    }

    // EF runs every modification batch through ExecuteReader, with or without a RETURNING clause.
    private sealed class RecordCommands : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class AddDuringFirstCommand(Func<DbContext> context, ProductAddedEvent message) : DbCommandInterceptor
    {
        private bool _add = true;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_add)
            {
                _add = false;
                OutboxSaveChangesInterceptor.AddPendingMessage(context(), message);
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailFirstCommands(int count, Exception? error = null) : DbCommandInterceptor
    {
        private int _remaining = count;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) =>
            _remaining-- > 0 ? throw error ?? new InvalidOperationException("probe") : result;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(ReaderExecuting(command, eventData, result));
    }

    private sealed class CancelFirstCommand(CancellationTokenSource cancellation) : DbCommandInterceptor
    {
        private bool _cancel = true;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_cancel)
            {
                _cancel = false;
                cancellation.Cancel();
            }
            return ValueTask.FromResult(result);
        }
    }
}
