using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The EF Core writer claims its commit with a compare-exchange (N20), as the Npgsql writers do: a second concurrent commit
/// throws at once instead of waiting for the first, and a dispose during the commit waits for its end. No database: the unit
/// adds no message, so SaveChanges has nothing to send, and the transaction is a stub that blocks its commit.
/// </summary>
public sealed class EFCoreOutboxUnitOfWorkLifetimeTests
{
    private static OutboxDbContext Context() => new(new DbContextOptionsBuilder<OutboxDbContext>()
        .UseNpgsql("Host=unused.invalid;Database=unused").Options);

    [Fact]
    public async Task SecondConcurrentCommit_ThrowsAtOnce_AndDisposeWaitsForTheFirst()
    {
        var transaction = new BlockingTransaction();
        var unit = new EFCoreOutboxUnitOfWork<OutboxDbContext>(Context(), transaction, TestDataFactory.JsonOutboxSerializer, TimeProvider.System);

        var first = unit.CommitAsync().AsTask();
        await transaction.CommitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = unit.CommitAsync().AsTask();
        Assert.True(second.IsCompleted, "The second commit waited for the first.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);

        var dispose = unit.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(dispose.IsCompleted);
        Assert.Equal(0, transaction.Disposals);

        transaction.ReleaseCommit.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        await unit.DisposeAsync();
        Assert.Equal(1, transaction.Disposals);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => unit.CommitAsync().AsTask());
    }

    [Fact]
    public async Task CommitCanceledBeforeItStarts_LeavesTheUnitOpen()
    {
        var transaction = new BlockingTransaction();
        transaction.ReleaseCommit.SetResult();
        await using var unit = new EFCoreOutboxUnitOfWork<OutboxDbContext>(Context(), transaction, TestDataFactory.JsonOutboxSerializer, TimeProvider.System);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unit.CommitAsync(new CancellationToken(canceled: true)).AsTask());

        await unit.CommitAsync();
        Assert.Equal(1, transaction.Commits);
    }

    private sealed class BlockingTransaction : IDbContextTransaction
    {
        public TaskCompletionSource CommitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Commits;
        public int Disposals;

        public Guid TransactionId { get; } = Guid.NewGuid();

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitStarted.TrySetResult();
            await ReleaseCommit.Task.WaitAsync(cancellationToken);
            Interlocked.Increment(ref Commits);
        }

        public void Commit() => throw new NotSupportedException();
        public void Rollback() => throw new NotSupportedException();
        public Task RollbackAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Increment(ref Disposals);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return ValueTask.CompletedTask;
        }
    }
}
