// Adapted from ProtoPromise 3.5.2 (Package/Core/Threading/AsyncAutoResetEvent.cs,
// Package/Core/Threading/Internal/AsyncAutoResetEventInternal.cs and AsyncSynchronizationPromisesInternal.cs), MIT,
// Copyright (c) 2019 timcassell. See THIRD-PARTY-NOTICES.md. Changes:
// - ValueTask over a pooled IValueTaskSource (ManualResetValueTaskSourceCore) instead of Promise; BCL CancellationToken
//   instead of CancelationToken, and a canceled wait throws OperationCanceledException instead of resolving false.
// - The signal stays taken from the hand-off until the woken waiter's wait completes (state Delivered): the completion runs
//   as a thread-pool item that resets the event first, so signals before it coalesce into the wake and signals after it,
//   read or not, wake the next wait. ProtoPromise's event resets at the hand-off, so such a signal would make a second wake.
// - Lock-free fast paths: a signal on an event that is already signaled or delivered is a full fence and one volatile read
//   (the fence keeps the signaler's earlier store from passing the read; see Set), a wait on a
//   signaled event one compare-exchange. ProtoPromise takes its spin lock for both.
// - A doubly linked waiter queue, so a canceled waiter leaves it in O(1) (ProtoPromise walks its singly linked queue).
// - System.Threading.Lock for the queue instead of SpinLocker: Set completes nothing under it, but a holder can be preempted.
// - Waiters pooled per event in a bounded LinkedPool instead of an unbounded process-wide pool.
// - No synchronization-context capture option, no synchronous Wait, no debug finalizer or causality tracing.

using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Princz.Outbox.Threading;

/// <summary>
/// An async auto-reset event for wake-ups: <see cref="Set"/> wakes one waiter, or leaves the event signaled for the next wait
/// when nobody waits. A signal stays taken until the woken wait completes, so any number of <see cref="Set"/> calls between
/// the hand-off and the completion coalesce into that one wake, and a <see cref="Set"/> after the completion wakes the next
/// wait, whether or not the completed one has been read.
/// </summary>
/// <remarks>
/// <para>
/// That suits a consumer that re-reads shared state after every wake, such as the outbox worker reading the store: a signal
/// skipped while a wake is pending is covered by the read the woken waiter makes after it resumes, so it costs no second,
/// empty read. It is the pending flag <see cref="OutboxNotifier"/> kept in front of its channel, built into the event, with
/// the same boundary: the channel notifier cleared its flag in the read's continuation on the thread pool, before its wait
/// completed. Here the signal hands the waiter to the thread pool, and that item resets the event with a full fence and
/// then completes the wait, so the consumer's read comes after the reset, and a signal that sees the wait completed sees
/// the event reset too (<see cref="IOutboxNotifier.WaitAsync"/>: "since the previous wait completed").
/// </para>
/// <para>
/// <see cref="WaitAsync(CancellationToken)"/> returns a <see cref="ValueTask"/> over a waiter pooled by this event: await it (or read its
/// result) exactly once. A wait that is never awaited only keeps its waiter out of the pool.
/// Continuations never run inside <see cref="Set"/> or a token's cancellation: the completion is a thread-pool item, and
/// the continuation runs in it (or on the context it captured). The execution context flows across the await.
/// Waiters wake in arrival order. A wait whose token is canceled leaves the queue and throws
/// <see cref="OperationCanceledException"/> carrying that token; the signal it did not take stays for the next wait.
/// </para>
/// <para>
/// Nothing here depends on how the compiler lowers async methods: no async method, no builder. It works the same with
/// runtime async on.
/// </para>
/// </remarks>
internal sealed class AsyncWakeEvent
{
    private const int Idle = 0, Signaled = 1, Delivered = 2;

    /// <summary>Idle waiters kept per event. One is enough for a single consumer; more only after a burst of waits.</summary>
    private const int PoolCapacity = 16;

    private readonly Lock _lock = new();
    private readonly LinkedPool<Waiter> _pool = new(PoolCapacity);
    private int _state;
    private Waiter? _head, _tail; // under _lock

    /// <summary>Signals the event: wakes the oldest waiter, or leaves the signal for the next wait. Does nothing while a
    /// signal is pending or a woken waiter's wait has not completed yet.</summary>
    public void Set()
    {
        // A full fence before the state read (Dekker): the caller's store of the work it signals for must not move below
        // this load. A volatile read only orders later accesses, so without it the store could become visible after the
        // read saw Delivered, while the woken waiter's completion, which resets the state with a full fence before the
        // consumer reads the work, comes before the store: the signal is skipped and the work waits for the next one.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _state) != Idle) return;
        Waiter waiter;
        lock (_lock)
        {
            if (_state != Idle) return;
            var head = _head;
            if (head is null)
            {
                Volatile.Write(ref _state, Signaled);
                return;
            }
            Unlink(head);
            Volatile.Write(ref _state, Delivered);
            waiter = head;
        }
        // Outside the lock: the completion is queued to the thread pool, never run here.
        waiter.Deliver();
    }

    /// <summary>Waits for a signal. Await the result exactly once.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled first.</exception>
    public ValueTask WaitAsync(CancellationToken ct) => WaitAsync(ct, beforeRegistration: null);

    // The test callback can pause the slow path before registration.
    internal ValueTask WaitAsync(CancellationToken ct, Action? beforeRegistration)
    {
        // A canceled token fails even when the event is signaled, as Channel's ReadAsync and SemaphoreSlim's WaitAsync do.
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled(ct);
        if (TryTakeSignal()) return default;

        var waiter = _pool.TryRent() ?? new Waiter(this);
        beforeRegistration?.Invoke();
        // Register before publishing the waiter. If cancellation finishes here, the locked check below observes it.
        // Once published, a cancellation callback must remove the waiter or lose to a signal that already took it.
        if (ct.CanBeCanceled) waiter.Watch(ct);
        bool canceled;
        lock (_lock)
        {
            canceled = ct.IsCancellationRequested;
            if (!canceled && !TryTakeSignal())
            {
                waiter.Queued = true;
                waiter.Prev = _tail;
                if (_tail is null) _head = waiter;
                else _tail.Next = waiter;
                _tail = waiter;
                return new ValueTask(waiter, waiter.Version);
            }
        }
        // A callback may be waiting for the lock, so dispose the registration after releasing it.
        waiter.ReturnToPool();
        return canceled ? ValueTask.FromCanceled(ct) : default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryTakeSignal() => Interlocked.CompareExchange(ref _state, Idle, Signaled) == Signaled;

    /// <summary>Removes a waiter whose token fired; false when a signal already took it off the queue.</summary>
    private bool TryRemove(Waiter waiter)
    {
        lock (_lock)
        {
            if (!waiter.Queued) return false;
            Unlink(waiter);
            return true;
        }
    }

    /// <summary>The woken wait is about to complete: later signals wake again. A full fence.</summary>
    private void OnDelivering() => Interlocked.CompareExchange(ref _state, Idle, Delivered);

    private void Unlink(Waiter waiter)
    {
        if (waiter.Prev is null) _head = waiter.Next;
        else waiter.Prev.Next = waiter.Next;
        if (waiter.Next is null) _tail = waiter.Prev;
        else waiter.Next.Prev = waiter.Prev;
        waiter.Prev = waiter.Next = null;
        waiter.Queued = false;
    }

    private sealed class Waiter(AsyncWakeEvent owner) : LinkedPoolNode<Waiter>, IValueTaskSource, IThreadPoolWorkItem
    {
        // Every completion already runs as a thread-pool item (Execute), so the continuation runs in it, not queued again.
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = false };
        private CancellationTokenRegistration _registration;
        // Set by the cancellation callback that removed the waiter, before it queues the completion.
        private OperationCanceledException? _canceled;

        // Under the owner's lock.
        internal Waiter? Prev, Next;
        internal bool Queued;

        internal short Version => _core.Version;

        // ! The state is this waiter, passed in the same call.
        internal void Watch(CancellationToken ct) =>
            _registration = ct.UnsafeRegister(static (state, token) => ((Waiter)state!).OnCanceled(token), this);

        /// <summary>A signal took this waiter off the queue: complete it on the thread pool. Allocates nothing.</summary>
        internal void Deliver() => ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);

        private void OnCanceled(CancellationToken token)
        {
            if (!owner.TryRemove(this)) return;
            _canceled = new OperationCanceledException(token);
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
        }

        void IThreadPoolWorkItem.Execute()
        {
            var canceled = _canceled;
            if (canceled is not null)
            {
                _canceled = null;
                _core.SetException(canceled);
                return;
            }
            // Reset before the completion, so whoever sees the wait completed and then signals finds the event idle.
            owner.OnDelivering();
            _core.SetResult(true);
        }

        public void GetResult(short token)
        {
            // GetStatus checks the token: a stale or early read throws here, before the waiter is touched.
            if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending) ThrowNotCompleted();
            try
            {
                _core.GetResult(token);
            }
            finally
            {
                ReturnToPool();
            }
        }

        internal void ReturnToPool()
        {
            // Waits for a cancellation callback that is still running; only a queued waiter can be canceled.
            _registration.Dispose();
            _registration = default;
            _core.Reset();
            owner._pool.Return(this);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNotCompleted() =>
            throw new InvalidOperationException("The wait has not completed; await it instead of reading its result.");
    }
}
