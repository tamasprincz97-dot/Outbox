// Adapted from ProtoPromise v3.5.2 (a9ecd3067894465da36edebf008cd5c504230e82).
// Package/Core/Threading/Internal/AsyncLockInternal.cs and Package/Core/InternalShared/SpinLocker.cs.
// See THIRD-PARTY-NOTICES.md in the benchmark project for the copyright and license.

using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>A FIFO async lock with reusable waiters for the RabbitMQ send path benchmarks.</summary>
internal sealed class PooledFifoAsyncLock
{
    private SpinGate _locker;
    private Waiter? _head;
    private Waiter? _tail;
    private Waiter? _available;
    private bool _held;

    internal bool TryAcquire()
    {
        _locker.Enter();
        var entered = !_held;
        if (entered) _held = true;
        _locker.Exit();
        return entered;
    }

    internal ValueTask AcquireAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled(ct);

        Waiter waiter;
        _locker.Enter();
        try
        {
            if (!_held)
            {
                _held = true;
                return default;
            }

            waiter = RentWaiter();
            waiter.Previous = _tail;
            if (_tail is null) _head = waiter;
            else _tail.Next = waiter;
            _tail = waiter;
        }
        finally { _locker.Exit(); }

        // Register outside the spin lock, because cancellation may invoke the callback immediately.
        waiter.Register(ct);
        return new ValueTask(waiter, waiter.Version);
    }

    internal void Release()
    {
        Waiter? next;
        _locker.Enter();
        try
        {
            if (!_held) throw new SynchronizationLockException("The send lock is not held.");
            next = _head;
            if (next is null)
            {
                _held = false;
                return;
            }

            // Hand the existing hold to the oldest waiter. A new caller cannot take it between senders.
            Unlink(next);
        }
        finally { _locker.Exit(); }

        next.Grant();
    }

    private void Cancel(Waiter waiter)
    {
        _locker.Enter();
        try
        {
            if (waiter.Previous is null && !ReferenceEquals(_head, waiter)) return;
            Unlink(waiter);
        }
        finally { _locker.Exit(); }

        waiter.Cancel();
    }

    // Queue and pool links are protected by the same gate. A waiter belongs to at most one list.
    private void Unlink(Waiter waiter)
    {
        var previous = waiter.Previous;
        var next = waiter.Next;
        if (previous is null) _head = next;
        else previous.Next = next;
        if (next is null) _tail = previous;
        else next.Previous = previous;
        waiter.Previous = null;
        waiter.Next = null;
    }

    private Waiter RentWaiter()
    {
        if (_available is not { } waiter) return new Waiter(this);

        _available = waiter.Next;
        waiter.Next = null;
        return waiter;
    }

    private void Recycle(Waiter waiter)
    {
        _locker.Enter();
        try
        {
            waiter.Next = _available;
            _available = waiter;
        }
        finally { _locker.Exit(); }
    }

    private sealed class Waiter : IValueTaskSource
    {
        private readonly PooledFifoAsyncLock _owner;
        private ManualResetValueTaskSourceCore<bool> _completion = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _registration;
        private CancellationToken _token;

        internal Waiter(PooledFifoAsyncLock owner) => _owner = owner;

        internal Waiter? Previous;
        internal Waiter? Next;
        internal short Version => _completion.Version;

        internal void Register(CancellationToken ct)
        {
            _token = ct;
            if (ct.CanBeCanceled)
            {
                _registration = ct.UnsafeRegister(static (state, _) =>
                {
                    if (state is Waiter waiter) waiter._owner.Cancel(waiter);
                }, this);
            }
        }

        internal void Grant() => _completion.SetResult(true);

        internal void Cancel() => _completion.SetException(new OperationCanceledException(_token));

        public void GetResult(short token)
        {
            if (token != _completion.Version || _completion.GetStatus(token) == ValueTaskSourceStatus.Pending)
                throw new InvalidOperationException("The acquire result must be consumed once after completion.");

            try { _completion.GetResult(token); }
            finally
            {
                _registration.Dispose();
                _registration = default;
                _token = default;
                _completion.Reset();
                _owner.Recycle(this);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _completion.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _completion.OnCompleted(continuation, state, token, flags);
    }

    internal static async Task CheckAsync()
    {
        var candidate = new PooledFifoAsyncLock();
        using var canceled = new CancellationTokenSource();
        if (!candidate.TryAcquire()) throw new InvalidOperationException("The initial try-acquire failed.");

        var first = candidate.AcquireAsync(CancellationToken.None);
        var rejected = candidate.AcquireAsync(canceled.Token);
        var last = candidate.AcquireAsync(CancellationToken.None);
        var rejectedTail = candidate.AcquireAsync(canceled.Token);
        canceled.Cancel();
        foreach (var wait in new[] { rejected, rejectedTail })
        {
            try
            {
                await wait;
                throw new InvalidOperationException("A canceled waiter acquired the lock.");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == canceled.Token) { }
        }

        // A canceled waiter is reusable while its former neighbors are still queued.
        var reused = candidate.AcquireAsync(CancellationToken.None);
        candidate.Release();
        if (!first.IsCompletedSuccessfully || last.IsCompleted || reused.IsCompleted || candidate.TryAcquire())
            throw new InvalidOperationException("The first waiter did not receive the lock exclusively.");
        await first;
        candidate.Release();
        if (!last.IsCompletedSuccessfully || reused.IsCompleted)
            throw new InvalidOperationException("Reusing the canceled waiter changed the queue order.");
        await last;
        candidate.Release();
        await reused;
        candidate.Release();

        if (!candidate.TryAcquire()) throw new InvalidOperationException("The final release did not free the lock.");
        candidate.Release();

        for (var i = 0; i < 1000; i++)
        {
            using var cancellation = new CancellationTokenSource();
            await candidate.AcquireAsync(CancellationToken.None);
            var disputed = candidate.AcquireAsync(cancellation.Token);
            var cancel = Task.Run(() => cancellation.Cancel());
            candidate.Release();
            try
            {
                await disputed;
                candidate.Release();
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token) { }
            await cancel;
            if (!candidate.TryAcquire()) throw new InvalidOperationException("A cancellation race lost the lock.");
            candidate.Release();
        }

        Console.WriteLine("Pooled FIFO async lock passed FIFO, cancellation, release races and reacquisition checks.");
    }

    // ProtoPromise's very short critical-section lock.
    private struct SpinGate
    {
        private volatile int _locker;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryEnter() => Interlocked.Exchange(ref _locker, 1) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Enter()
        {
            if (!TryEnter()) EnterCore();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnterCore()
        {
            var spinner = new SpinWait();
            do { spinner.SpinOnce(); }
            while (!TryEnter());
        }

        internal void Exit() => _locker = 0;
    }
}
