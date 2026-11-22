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

    private sealed class SuppressConcurrency : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(ConcurrencyExceptionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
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
