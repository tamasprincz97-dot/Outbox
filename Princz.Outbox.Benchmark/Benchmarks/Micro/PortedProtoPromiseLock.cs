// Adapted from ProtoPromise v3.5.2 (a9ecd3067894465da36edebf008cd5c504230e82).
// Package/Core/Threading/Internal/AsyncLockInternal.cs and Package/Core/InternalShared/SpinLocker.cs.
//
// MIT License
// Copyright (c) 2019 timcassell
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>ProtoPromise's FIFO async lock adapted to the RabbitMQ send path's ValueTask and CancellationToken contract.</summary>
internal sealed class PortedProtoPromiseLock
{
    private readonly LinkedList<Waiter> _queue = new();
    private readonly Stack<Waiter> _pool = new();
    private SpinLocker _locker;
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

            waiter = _pool.TryPop(out var pooled) ? pooled : new Waiter(this);
            _queue.AddLast(waiter.Node);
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
            if (_queue.First is not { } first)
            {
                _held = false;
                return;
            }

            // Hand the existing hold to the oldest waiter. A new caller cannot take it between senders.
            _queue.RemoveFirst();
            next = first.Value;
        }
        finally { _locker.Exit(); }

        next.Grant();
    }

    private void Cancel(Waiter waiter)
    {
        _locker.Enter();
        try
        {
            if (waiter.Node.List is null) return;
            _queue.Remove(waiter.Node);
        }
        finally { _locker.Exit(); }

        waiter.Cancel();
    }

    private void Return(Waiter waiter)
    {
        _locker.Enter();
        try { _pool.Push(waiter); }
        finally { _locker.Exit(); }
    }

    private sealed class Waiter : IValueTaskSource
    {
        private readonly PortedProtoPromiseLock _owner;
        private ManualResetValueTaskSourceCore<bool> _completion = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _registration;
        private CancellationToken _token;

        internal Waiter(PortedProtoPromiseLock owner)
        {
            _owner = owner;
            Node = new LinkedListNode<Waiter>(this);
        }

        internal LinkedListNode<Waiter> Node { get; }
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
                _owner.Return(this);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _completion.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _completion.OnCompleted(continuation, state, token, flags);
    }

    internal static async Task CheckAsync()
    {
        var candidate = new PortedProtoPromiseLock();
        using var canceled = new CancellationTokenSource();
        if (!candidate.TryAcquire()) throw new InvalidOperationException("The initial try-acquire failed.");

        var first = candidate.AcquireAsync(CancellationToken.None);
        var rejected = candidate.AcquireAsync(canceled.Token);
        var last = candidate.AcquireAsync(CancellationToken.None);
        canceled.Cancel();
        try
        {
            await rejected;
            throw new InvalidOperationException("The canceled waiter acquired the lock.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == canceled.Token) { }

        candidate.Release();
        if (!first.IsCompletedSuccessfully || last.IsCompleted || candidate.TryAcquire())
            throw new InvalidOperationException("The first waiter did not receive the lock exclusively.");
        await first;
        candidate.Release();
        await last;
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

        Console.WriteLine("Ported ProtoPromise lock passed FIFO, cancellation, release races and reacquisition checks.");
    }

    // ProtoPromise's very short critical-section lock.
    private struct SpinLocker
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
