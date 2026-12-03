using System.Threading.Tasks.Sources;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// Option C of decision D1 (docs/performance/protopromise-results-2026-12-02.md): a minimal async exclusive lock written for
/// the RabbitMQ send lock, measured as the <c>Own</c> arm of <see cref="N26_RabbitMqSendLock"/>. It is not in the library.
/// </summary>
/// <remarks>
/// <para>
/// <c>_state</c> is 0 when free, 1 when held with nobody queued and 2 when held with waiters (or with waiters that have just
/// left). An uncontended acquire is one compare-exchange from 0 to 1 and an uncontended release one from 1 to 0; neither
/// allocates.
/// </para>
/// <para>
/// Everything else runs under <c>_queueLock</c>. A contended acquire marks the state 2 and queues a pooled waiter; 2 changes
/// only under the queue lock, so the holder's release then takes the slow path and finds it. A release hands the lock to the
/// oldest waiter without setting the state to 0 (FIFO, no barging), and completes it after leaving the queue lock with
/// continuations forced asynchronous, so the next holder never runs inside <see cref="Release"/>. A canceled waiter removes
/// itself from the queue under the same lock, so a waiter is either handed the lock or canceled, never both.
/// </para>
/// <para>
/// Waiters implement <see cref="IValueTaskSource"/> over <see cref="ManualResetValueTaskSourceCore{TResult}"/> and go back to
/// the pool when their result is read, so a contended wait allocates nothing once the pool holds as many waiters as the
/// deepest queue seen. A canceled wait allocates its <see cref="OperationCanceledException"/>. Each returned
/// <see cref="ValueTask"/> must be awaited exactly once. A release without a hold throws
/// <see cref="SynchronizationLockException"/>, as DotNext's lock does. There is no Dispose: like the channel's lock it lives
/// as long as its owner.
/// </para>
/// </remarks>
internal sealed class OwnSendLock
{
    private const int Free = 0, Held = 1, Contended = 2;

    private readonly Lock _queueLock = new();
    private int _state;
    private Waiter? _head, _tail, _pool;

    public bool TryAcquire() => Interlocked.CompareExchange(ref _state, Held, Free) == Free;

    public ValueTask AcquireAsync(CancellationToken ct)
    {
        // A canceled token fails even when the lock is free, as SemaphoreSlim.WaitAsync does.
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled(ct);
        return Interlocked.CompareExchange(ref _state, Held, Free) == Free ? default : Enqueue(ct);
    }

    public void Release()
    {
        if (Interlocked.CompareExchange(ref _state, Free, Held) != Held) ReleaseContended();
    }

    private ValueTask Enqueue(CancellationToken ct)
    {
        Waiter waiter;
        lock (_queueLock)
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                if (state == Free)
                {
                    if (Interlocked.CompareExchange(ref _state, Held, Free) == Free) return default;
                }
                else if (state == Contended || Interlocked.CompareExchange(ref _state, Contended, Held) == Held)
                {
                    break;
                }
            }
            waiter = _pool ?? new Waiter(this);
            _pool = waiter.Next;
            waiter.Next = null;
            waiter.Prev = _tail;
            waiter.Queued = true;
            if (_tail is null) _head = waiter;
            else _tail.Next = waiter;
            _tail = waiter;
        }
        // Outside the queue lock: an already canceled token runs the callback here, and it takes that lock.
        waiter.Watch(ct);
        return new ValueTask(waiter, waiter.Version);
    }

    private void ReleaseContended()
    {
        Waiter? next;
        lock (_queueLock)
        {
            // Not Held (the fast path failed), and Contended changes only under this lock: Free here means no hold.
            if (Volatile.Read(ref _state) == Free) throw new SynchronizationLockException("The lock is not held.");
            next = _head;
            if (next is null)
            {
                Volatile.Write(ref _state, Free);
                return;
            }
            Unlink(next);
            // The lock passes to the waiter: the state stays taken, so nobody else gets in between.
            if (_head is null) Volatile.Write(ref _state, Held);
        }
        next.Grant();
    }

    // Under _queueLock.
    private void Unlink(Waiter waiter)
    {
        if (waiter.Prev is null) _head = waiter.Next;
        else waiter.Prev.Next = waiter.Next;
        if (waiter.Next is null) _tail = waiter.Prev;
        else waiter.Next.Prev = waiter.Prev;
        waiter.Prev = waiter.Next = null;
        waiter.Queued = false;
    }

    private void Cancel(Waiter waiter)
    {
        lock (_queueLock)
        {
            // Already handed the lock: the holder releases it as usual.
            if (!waiter.Queued) return;
            Unlink(waiter);
        }
        waiter.Fail();
    }

    private void Return(Waiter waiter)
    {
        lock (_queueLock)
        {
            waiter.Next = _pool;
            _pool = waiter;
        }
    }

    private sealed class Waiter(OwnSendLock owner) : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _registration;
        private CancellationToken _ct;

        // Queue and pool links; under the owner's queue lock.
        internal Waiter? Prev, Next;
        internal bool Queued;

        internal short Version => _core.Version;

        internal void Watch(CancellationToken ct)
        {
            _ct = ct;
            if (ct.CanBeCanceled)
            {
                _registration = ct.UnsafeRegister(static (state, _) =>
                {
                    var waiter = (Waiter)state!;
                    waiter.Owner.Cancel(waiter);
                }, this);
            }
        }

        private OwnSendLock Owner => owner;

        internal void Grant() => _core.SetResult(true);

        internal void Fail() => _core.SetException(new OperationCanceledException(_ct));

        public void GetResult(short token)
        {
            try { _core.GetResult(token); }
            finally
            {
                // Waits for a running cancellation callback; one that runs from here on finds the waiter not queued.
                _registration.Dispose();
                _registration = default;
                _ct = default;
                _core.Reset();
                owner.Return(this);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }
}
