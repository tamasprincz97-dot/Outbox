using System.Runtime.CompilerServices;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// A unit of work's state. The writers (Npgsql and EF Core) claim the one commit with a compare-and-swap, and a dispose that arrives during
/// the commit waits for its end, so nothing the commit still uses is released under it.
/// </summary>
internal sealed class OutboxWriterLifetime
{
    private const int Active = 0, Committing = 1, Done = 2, Failed = 3, Disposed = 4;
    private int _state;
    // Created only by a dispose that arrives during the commit; the commit's end completes it.
    private TaskCompletionSource? _commitEnded;
    private SemaphoreSlim? _operation;

    /// <summary>The semaphore the EF Core writer serialised commit and dispose with; kept for the N20 benchmark's control arm
    /// and the producer prototype only. Created on first use.</summary>
    internal SemaphoreSlim Operation => LazyInitializer.EnsureInitialized(ref _operation, static () => new SemaphoreSlim(1, 1));

    internal void EnsureActive()
    {
        var state = Volatile.Read(ref _state);
        ObjectDisposedException.ThrowIf(state == Disposed, this);
        if (state != Active)
            ThrowHelper.ThrowInvalidOperationException("The outbox unit of work is no longer accepting changes.");
    }

    /// <summary>
    /// Claims the commit and returns its start for <see cref="Committed"/> (0 when nobody listens to the commit time). A lost
    /// race throws, because the state never returns to active.
    /// </summary>
    internal long BeginCommit()
    {
        if (Interlocked.CompareExchange(ref _state, Committing, Active) != Active)
            EnsureActive();
        return OutboxInstrumentation.StartCommit();
    }

    internal void CommitFailed() => EndCommit(Failed);

    /// <summary>For a caller that holds <see cref="Operation"/>, so that no commit runs beside it (benchmarks only).</summary>
    internal bool BeginDispose() => Interlocked.Exchange(ref _state, Disposed) != Disposed;

    /// <summary>
    /// Claims the unit for disposal once no commit runs; false when it was already claimed. Allocates nothing unless a commit
    /// is running.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<bool> BeginDisposeAsync()
    {
        while (true)
        {
            var state = Volatile.Read(ref _state);
            if (state == Disposed)
                return false;
            if (state != Committing)
            {
                if (Interlocked.CompareExchange(ref _state, Disposed, state) == state)
                    return true;
                continue;
            }
            var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = Interlocked.CompareExchange(ref _commitEnded, created, null) ?? created;
            // Published with a full fence before the state is read again: either the commit's end sees the waiter, or this
            // read sees the end.
            if (Volatile.Read(ref _state) == Committing)
                await ended.Task;
        }
    }

    /// <summary>
    /// Marks the unit committed, counts its <paramref name="messages"/> as enqueued, records the commit time since
    /// <paramref name="commitStarted"/> (from <see cref="BeginCommit"/>) and wakes the dispatcher.
    /// </summary>
    internal void Committed(IOutboxNotifier? notifier, int messages, long commitStarted)
    {
        EndCommit(Done);
        if (messages == 0)
            return;
        // Before the notifier, so the time ends with COMMIT.
        OutboxInstrumentation.RecordCommit(commitStarted);
        OutboxInstrumentation.MessagesEnqueued.Add(messages);
        if (notifier is null)
            return;
        try { notifier.SignalNewMessages(); }
        catch (Exception)
        {
            // Durability has already succeeded. A notification failure must not invite a duplicate
            // retry; the dispatcher's periodic polling will still discover committed messages.
        }
    }

    // Only from Committing: a failure reported after the commit succeeded cannot reopen a unit that is being disposed.
    private void EndCommit(int state)
    {
        Interlocked.CompareExchange(ref _state, state, Committing);
        Volatile.Read(ref _commitEnded)?.TrySetResult();
    }
}
