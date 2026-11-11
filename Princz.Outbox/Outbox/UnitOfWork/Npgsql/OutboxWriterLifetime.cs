using CommunityToolkit.Diagnostics;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Telemetry;

namespace Princz.Outbox.Outbox.UnitOfWork;

internal sealed class OutboxWriterLifetime
{
    private int _state; // 0: active, 1: committing, 2: committed, 3: failed, 4: disposed
    internal SemaphoreSlim Operation { get; } = new(1, 1);

    internal void EnsureActive()
    {
        var state = Volatile.Read(ref _state);
        ObjectDisposedException.ThrowIf(state == 4, this);
        if (state != 0)
            ThrowHelper.ThrowInvalidOperationException("The outbox unit of work is no longer accepting changes.");
    }

    internal void BeginCommit() { EnsureActive(); Volatile.Write(ref _state, 1); }
    internal void CommitFailed() => Volatile.Write(ref _state, 3);
    internal bool BeginDispose() => Interlocked.Exchange(ref _state, 4) != 4;

    /// <summary>Marks the unit committed, counts its <paramref name="messages"/> as enqueued and wakes the dispatcher.</summary>
    internal void Committed(IOutboxNotifier? notifier, int messages)
    {
        Volatile.Write(ref _state, 2);
        if (messages == 0)
            return;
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
}
