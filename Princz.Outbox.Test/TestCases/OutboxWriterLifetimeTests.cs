using Xunit;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The Npgsql writers' commit and dispose without a semaphore: one commit wins, and a dispose during the commit waits for its
/// end, so the payloads and the connection are not released under it.
/// </summary>
public sealed class OutboxWriterLifetimeTests
{
    [Fact]
    public async Task DisposeDuringCommit_WaitsForTheCommitsEnd_AndIsClaimedOnce()
    {
        var lifetime = new OutboxWriterLifetime();
        lifetime.BeginCommit();

        var first = lifetime.BeginDisposeAsync().AsTask();
        var second = lifetime.BeginDisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        lifetime.Committed(notifier: null, messages: 0, commitStarted: 0);

        var claims = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, claims.Count(claimed => claimed));
        Assert.False(await lifetime.BeginDisposeAsync());
        Assert.Throws<ObjectDisposedException>(lifetime.EnsureActive);
    }

    [Fact]
    public void SecondCommit_Throws_AndACommitAfterDisposeReportsTheDispose()
    {
        var committing = new OutboxWriterLifetime();
        committing.BeginCommit();
        Assert.Throws<InvalidOperationException>(() => committing.BeginCommit());

        var disposed = new OutboxWriterLifetime();
        Assert.True(disposed.BeginDisposeAsync().AsTask().Result);
        Assert.Throws<ObjectDisposedException>(() => disposed.BeginCommit());
    }

    [Fact]
    public async Task FailureReportedAfterTheCommitEnded_DoesNotReopenTheUnit()
    {
        var lifetime = new OutboxWriterLifetime();
        lifetime.BeginCommit();
        lifetime.Committed(notifier: null, messages: 0, commitStarted: 0);
        Assert.True(await lifetime.BeginDisposeAsync());

        lifetime.CommitFailed();

        Assert.False(await lifetime.BeginDisposeAsync());
    }

    [Fact]
    public async Task FailedCommit_ReleasesAWaitingDispose()
    {
        var lifetime = new OutboxWriterLifetime();
        lifetime.BeginCommit();
        var dispose = lifetime.BeginDisposeAsync().AsTask();

        lifetime.CommitFailed();

        Assert.True(await dispose.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
