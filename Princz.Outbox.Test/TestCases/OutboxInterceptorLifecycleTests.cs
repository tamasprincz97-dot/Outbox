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

        Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());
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
        Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());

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
        Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());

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

    // The outermost failure ends the attempt: nothing stays tracked, and the retry writes each message once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSavesAndTheOuterSaveFail_ThenRetry_WritesEachMessageOnce(bool sync)
    {
        await ResetAsync();
        using var context = CreateContextWithFailingNestedSaves(depth: 2, innermostSaves: 1, outerFails: true, sync);
        var expected = AddProductAndMessages(context, withAmbient: true);

        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(context, sync));
        Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());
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

    // R-4. The nested save's own message fails the id check or the serializer. The nested save must fail before it ends the
    // outer attempt, so the outer save still writes its outbox rows with its business rows. The bad message stays pending
    // for its context and fails the next save there too: today's behaviour for a bound message that fails the check.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task NestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows(bool withAmbient, bool serializerRefuses)
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        using var context = CreateContextWithRefusingSerializer(nested);
        Exception? nestedError = null;
        nested.Run = async _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, serializerRefuses ? Message(Refused) : MessageWithAnIdTooOld("bad"));
            try { await context.SaveChangesAsync(); }
            catch (Exception ex) { nestedError = ex; }
        };
        context.Products.Add(new Product { Id = 95, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
        if (withAmbient) OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));

        await context.SaveChangesAsync();

        Assert.IsType(serializerRefuses ? typeof(InvalidOperationException) : typeof(ArgumentException), nestedError);
        var expected = withAmbient ? new[] { "ambient", "outer" } : new[] { "outer" };
        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.True(await check.Products.AnyAsync(product => product.Id == 95));
        Assert.Equal(expected, await ReadNamesAsync());
        await Assert.ThrowsAsync(nestedError!.GetType(), () => context.SaveChangesAsync());
        Assert.Equal(expected, await ReadNamesAsync());
    }

    [Fact]
    public void SyncNestedSaveWithAnInvalidMessage_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows()
    {
        ResetAsync().GetAwaiter().GetResult();
        var nested = new SaveInSavingChanges();
        using var context = CreateContextWithRefusingSerializer(nested);
        Exception? nestedError = null;
        nested.Run = _ =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, MessageWithAnIdTooOld("bad"));
            try { context.SaveChanges(); }
            catch (Exception ex) { nestedError = ex; }
            return Task.CompletedTask;
        };
        context.Products.Add(new Product { Id = 96, Name = "committed" });
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));
        OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient"));

        context.SaveChanges();

        Assert.IsType<ArgumentException>(nestedError);
        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.True(check.Products.Any(product => product.Id == 96));
        Assert.Equal(new[] { "ambient", "outer" }, ReadNamesAsync().GetAwaiter().GetResult());
    }

    // Building the nested save's rows needs more than the id check and the serializer: the type id, the correlation getter
    // and an id that nothing else tracks. Each of them must also fail the nested save before it ends the outer attempt.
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
    public async Task NestedSaveWhoseRowCannotBeBuilt_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows(string defect, bool sync)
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

        await SaveAsync(context, sync);

        Assert.IsType<InvalidOperationException>(nestedError);
        using (var check = TestDbContextFactory.CreateDbContext())
            Assert.True(await check.Products.AnyAsync(product => product.Id == 98));
        Assert.Equal(defect == "id of a tracked row" ? new[] { "ambient", "outer", "tracked" } : new[] { "ambient", "outer" }, await ReadNamesAsync());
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

    // The rows prepared before the outer attempt ended are the rows the nested save writes: a second serialization that
    // failed there would lose the outer rows.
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

    // While the nested save prepares its rows, another context writes the ambient messages it has prepared and a message is
    // added to its own context. It must write neither: the first are taken, and the second was never prepared.
    [Fact]
    public async Task MessagesTakenOrAddedWhileTheNestedSavePreparesItsRows_AreWrittenOnce()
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
            // The newest ambient message is prepared first, so both are prepared or free when the other context saves.
            OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient 1"));
            OutboxSaveChangesInterceptor.AddPendingMessage(Message("ambient 2"));
            context.SaveChanges();
            return Task.CompletedTask;
        };
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("outer"));

        context.SaveChanges();

        Assert.True(interrupted);
        Assert.Equal(new[] { "ambient 1", "ambient 2", "outer" }, await ReadNamesAsync());
        context.SaveChanges();
        Assert.Equal(new[] { "added", "ambient 1", "ambient 2", "outer" }, await ReadNamesAsync());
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
        Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());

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

        var inserts = recorder.Commands.Where(sql => sql.Contains("INSERT INTO outbox.", StringComparison.Ordinal)).ToArray();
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

    // M14: the save claims the context's entries by their count, so one added while the save runs stays pending for the next
    // save, and a failed save keeps the claimed ones for its retry, in add order.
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
        Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());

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

    private sealed class FailFirstCommands(int count) : DbCommandInterceptor
    {
        private int _remaining = count;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) =>
            _remaining-- > 0 ? throw new InvalidOperationException("probe") : result;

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
