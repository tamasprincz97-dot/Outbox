// Adapted from ProtoPromise 3.5.2 (Package/Core/Threading/AsyncAutoResetEvent.cs,
// Package/Core/Threading/Internal/AsyncAutoResetEventInternal.cs and AsyncSynchronizationPromisesInternal.cs), MIT,
// Copyright (c) 2019 timcassell. See THIRD-PARTY-NOTICES.md. Changes:
// - ValueTask over a pooled IValueTaskSource (ManualResetValueTaskSourceCore) instead of Promise; BCL CancellationToken
//   instead of CancelationToken, and a canceled wait throws OperationCanceledException instead of resolving false.
// - The signal stays taken until the woken waiter reads its result (state Delivered), so signals between the hand-off and
//   the resume coalesce into it. ProtoPromise's event resets at the hand-off, so such a signal would make a second wake.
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
/// when nobody waits. A signal counts as taken only when the woken waiter resumes (reads its result), so any number of
/// <see cref="Set"/> calls between the hand-off and the resume coalesce into that one wake.
/// </summary>
/// <remarks>
/// <para>
/// That suits a consumer that re-reads shared state after every wake, such as the outbox worker reading the store: a signal
/// skipped while a wake is pending is covered by the read the woken waiter makes after it resumes, so it costs no second,
/// empty read. It is the pending flag <see cref="OutboxNotifier"/> kept in front of its channel, built into the event. The
/// waiter's resume makes a full fence before it returns, so the consumer's read comes after it.
/// </para>
/// <para>
/// <see cref="WaitAsync"/> returns a <see cref="ValueTask"/> over a waiter pooled by this event: await it (or read its
/// result) exactly once. A woken wait that is never awaited keeps the event delivered, so every later signal is skipped.
/// Continuations run asynchronously (never inside <see cref="Set"/>), and the execution context flows across the await.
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
    /// signal is pending or a woken waiter has not resumed yet.</summary>
    public void Set()
    {
        // A full fence before the state read (Dekker): the caller's store of the work it signals for must not move below
        // this load. A volatile read only orders later accesses, so without it the store could become visible after the
        // read saw Delivered, while the woken consumer, which resets the state with a full fence and then reads the work,
        // reads it before the store: the signal is skipped and the work waits for the next one.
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
            head.WasDelivered = true;
            Volatile.Write(ref _state, Delivered);
            waiter = head;
        }
        // Outside the lock: the continuation is queued to the thread pool, never run here.
        waiter.Complete();
    }

    /// <summary>Waits for a signal. Await the result exactly once.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled first.</exception>
    public ValueTask WaitAsync(CancellationToken ct)
    {
        // A canceled token fails even when the event is signaled, as Channel's ReadAsync and SemaphoreSlim's WaitAsync do.
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled(ct);
        if (TryTakeSignal()) return default;

        Waiter waiter;
        lock (_lock)
        {
            if (TryTakeSignal()) return default;
            waiter = _pool.TryRent() ?? new Waiter(this);
            waiter.Queued = true;
            waiter.Prev = _tail;
            if (_tail is null) _head = waiter;
            else _tail.Next = waiter;
            _tail = waiter;
        }
        // Outside the lock: a token canceled since the check above runs the callback here, and the callback takes the lock.
        if (ct.CanBeCanceled) waiter.Watch(ct);
        return new ValueTask(waiter, waiter.Version);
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

    /// <summary>The woken waiter resumed: later signals wake again.</summary>
    private void OnDeliveredResumed() => Interlocked.CompareExchange(ref _state, Idle, Delivered);

    private void Unlink(Waiter waiter)
    {
        if (waiter.Prev is null) _head = waiter.Next;
        else waiter.Prev.Next = waiter.Next;
        if (waiter.Next is null) _tail = waiter.Prev;
        else waiter.Next.Prev = waiter.Prev;
        waiter.Prev = waiter.Next = null;
        waiter.Queued = false;
    }

    private sealed class Waiter(AsyncWakeEvent owner) : LinkedPoolNode<Waiter>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _registration;

        // Under the owner's lock.
        internal Waiter? Prev, Next;
        internal bool Queued;
        internal bool WasDelivered;

        internal short Version => _core.Version;

        // ! The state is this waiter, passed in the same call.
        internal void Watch(CancellationToken ct) =>
            _registration = ct.UnsafeRegister(static (state, token) => ((Waiter)state!).OnCanceled(token), this);

        internal void Complete() => _core.SetResult(true);

        private void OnCanceled(CancellationToken token)
        {
            if (owner.TryRemove(this)) _core.SetException(new OperationCanceledException(token));
        }

        public void GetResult(short token)
        {
            // GetStatus checks the token: a stale or early read throws here, before the waiter is touched.
            if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending) ThrowNotCompleted();
            var delivered = WasDelivered;
            try
            {
                _core.GetResult(token);
            }
            finally
            {
                // Waits for a cancellation callback that is still running; it found the waiter dequeued and does nothing.
                _registration.Dispose();
                _registration = default;
                WasDelivered = false;
                _core.Reset();
                owner._pool.Return(this);
                // After the waiter is reusable and before this read returns: a full fence, then signals wake again.
                if (delivered) owner.OnDeliveredResumed();
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNotCompleted() =>
            throw new InvalidOperationException("The wait has not completed; await it instead of reading its result.");
    }
}
