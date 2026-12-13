using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Princz.Outbox.Threading;

/// <summary>
/// Told about a wait whose token won: the task it waited for goes on without a waiter. <see cref="OnAbandoned"/> comes
/// before the canceled wait throws, and <see cref="OnAbandonedSettled"/> once that task has completed, always after
/// <see cref="OnAbandoned"/>, so a counter of abandoned tasks never goes below zero.
/// </summary>
internal interface IDeadlineWaitObserver
{
    void OnAbandoned();

    void OnAbandonedSettled();
}

/// <summary>
/// Waits for a task or a token, whichever comes first, as <see cref="Task{TResult}.WaitAsync(CancellationToken)"/> does,
/// without its promise: the wait is a pooled <see cref="IValueTaskSource{TResult}"/>, so a warm wait allocates nothing.
/// </summary>
/// <remarks>
/// <para>
/// The wait hooks the task through a cached <see cref="Action"/> passed to its awaiter's <c>UnsafeOnCompleted</c> (no
/// <c>ContinueWith</c> object) and the token through <see cref="CancellationToken.UnsafeRegister(Action{object?, CancellationToken}, object?)"/>.
/// One compare-exchange decides the winner. A task that wins completes the wait with the task's outcome as its awaiter
/// gives it, and so as <c>await task.WaitAsync(ct)</c> and the skip below give it: its result, the same instance of the
/// first exception of a fault, or of the <see cref="OperationCanceledException"/> the task was canceled with (a
/// <see cref="TaskCanceledException"/> only when it holds none). A token that wins completes it with an
/// <see cref="OperationCanceledException"/> carrying the token.
/// </para>
/// <para>
/// A wait the token won is never pooled again: it stays hooked to the task, reads the task's late fault so it is not an
/// unobserved task exception, and then tells the observer. A wait the task won goes back to the pool when its result is
/// read. A completed task, or a token that cannot be canceled, needs no wait at all: the task itself is returned, as
/// Wolverine's publisher skips the wait.
/// </para>
/// <para>
/// With <c>runContinuationsAsynchronously</c> false (the default, as <c>WaitAsync</c> does), the awaiting code resumes on
/// the thread that completed the task or canceled the token. Nothing here depends on how the compiler lowers async methods:
/// no async method, no builder, so it works the same with runtime async on.
/// </para>
/// </remarks>
/// <typeparam name="T">The task's result type.</typeparam>
internal sealed class DeadlineWait<T> : LinkedPoolNode<DeadlineWait<T>>, IValueTaskSource<T>
{
    private const int Waiting = 0, TaskWon = 1, TokenWon = 2;

    /// <summary>Idle waits kept per mode: enough for a wide publish of one process.</summary>
    internal const int PoolCapacity = 256;

    private static readonly LinkedPool<DeadlineWait<T>> s_inline = new(PoolCapacity);
    private static readonly LinkedPool<DeadlineWait<T>> s_async = new(PoolCapacity);

    private static readonly Action<object?, CancellationToken> s_onCanceled =
        // ! The state is the wait, passed with the registration.
        static (state, token) => ((DeadlineWait<T>)state!).OnCanceled(token);

    private ManualResetValueTaskSourceCore<T> _core;
    private readonly Action _onTaskCompleted;
    private readonly LinkedPool<DeadlineWait<T>> _pool;
    private Task<T>? _task;
    private IDeadlineWaitObserver? _observer;
    private CancellationTokenRegistration _registration;
    private int _state;
    // A token-won wait: the canceler and the task's completion each take one turn; the second one settles the observer.
    private int _abandonTurns;

    private DeadlineWait(bool runContinuationsAsynchronously)
    {
        _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;
        _pool = runContinuationsAsynchronously ? s_async : s_inline;
        _onTaskCompleted = OnTaskCompleted;
    }

    /// <summary>Idle waits in the pool of one mode; for tests.</summary>
    internal static int Pooled(bool runContinuationsAsynchronously) =>
        (runContinuationsAsynchronously ? s_async : s_inline).Count;

    /// <summary>
    /// Waits for <paramref name="task"/> until <paramref name="ct"/> fires. Await the result exactly once.
    /// </summary>
    /// <param name="task">The task to wait for.</param>
    /// <param name="ct">The token that ends the wait first.</param>
    /// <param name="observer">Told when the token wins, and again once the task completes after that.</param>
    /// <param name="runContinuationsAsynchronously">Resume the awaiting code on the thread pool instead of on the completing thread.</param>
    public static ValueTask<T> WaitAsync(Task<T> task, CancellationToken ct, IDeadlineWaitObserver? observer = null,
        bool runContinuationsAsynchronously = false)
    {
        ArgumentNullException.ThrowIfNull(task);
        // The skip: nothing can end the wait early, or there is nothing left to wait for.
        if (task.IsCompleted || !ct.CanBeCanceled) return new ValueTask<T>(task);
        var pool = runContinuationsAsynchronously ? s_async : s_inline;
        var wait = pool.TryRent() ?? new DeadlineWait<T>(runContinuationsAsynchronously);
        return wait.Start(task, ct, observer);
    }

    private ValueTask<T> Start(Task<T> task, CancellationToken ct, IDeadlineWaitObserver? observer)
    {
        _task = task;
        _observer = observer;
        var version = _core.Version;
        // The token first: a token already canceled wins here and now, and the task hook below still observes the task.
        // Nothing can read the result before this method returns, so the registration is stored before any GetResult.
        _registration = ct.UnsafeRegister(s_onCanceled, this);
        task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_onTaskCompleted);
        return new ValueTask<T>(this, version);
    }

    private void OnCanceled(CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref _state, TokenWon, Waiting) != Waiting) return;
        // Counted before the wait throws, so whoever catches the cancellation already sees the task as abandoned.
        var observer = _observer;
        observer?.OnAbandoned();
        if (Interlocked.Exchange(ref _abandonTurns, 1) != 0) observer?.OnAbandonedSettled();
        _core.SetException(new OperationCanceledException(token));
    }

    private void OnTaskCompleted()
    {
        // ! Set by Start before the hook, and cleared only for a pooled wait, which the task won.
        var task = _task!;
        if (Interlocked.CompareExchange(ref _state, TaskWon, Waiting) == Waiting)
        {
            // The awaiter's outcome, the exception instance included, as WaitAsync and the skip give it: a task canceled by
            // an OperationCanceledException of its own throws that one, not a new TaskCanceledException.
            // Nothing of this wait is touched after the completion below: an inline continuation may reuse it at once.
            T result;
            try
            {
                result = task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _core.SetException(ex);
                return;
            }
            _core.SetResult(result);
            return;
        }

        // The token won: read a late fault so it is not an unobserved task exception, then the observer's turn.
        _ = task.Exception;
        _task = null;
        if (Interlocked.Exchange(ref _abandonTurns, 1) != 0) _observer?.OnAbandonedSettled();
    }

    public T GetResult(short token)
    {
        // GetStatus checks the token: a stale or early read throws here, before the wait is touched.
        if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending) ThrowNotCompleted();
        if (Volatile.Read(ref _state) != TaskWon)
        {
            // Token-won: never pooled, the task hook still holds it.
            _registration = default;
            return _core.GetResult(token);
        }
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            // Waits for a cancellation callback that is still running; it lost the exchange and does nothing.
            _registration.Dispose();
            _registration = default;
            _task = null;
            _observer = null;
            _state = Waiting;
            _core.Reset();
            _pool.Return(this);
        }
    }

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNotCompleted() =>
        throw new InvalidOperationException("The wait has not completed; await it instead of reading its result.");
}
