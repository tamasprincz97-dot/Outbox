using System.Reflection;
using Princz.Outbox.Threading;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="DeadlineWait{T}"/>: a pooled wait for a task or a token, whichever comes first (backlog B12, survey item 3),
/// which replaces <c>Task.WaitAsync(ct)</c> and the <c>ContinueWith</c> of the AMQP 1.0 publisher. Each test waits on its own
/// result type, so the static pools of other tests and of the publishers do not interfere.
/// </summary>
public sealed class DeadlineWaitTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // The source behind a ValueTask<T>, to see whether a wait reused a pooled source.
    private static object? SourceOf<T>(ValueTask<T> task) =>
        (typeof(ValueTask<T>).GetField("_obj", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ValueTask<T> has no _obj field.")).GetValue(task);

    /// <summary>Counts abandoned tasks as the AMQP 1.0 sender does, and records the order of the calls.</summary>
    private sealed class Counter : IDeadlineWaitObserver
    {
        private int _count;
        private int _lowest;
        private int _abandoned;
        private int _settled;

        public int Count => Volatile.Read(ref _count);
        public int Lowest => Volatile.Read(ref _lowest);
        public int Abandoned => Volatile.Read(ref _abandoned);
        public int Settled => Volatile.Read(ref _settled);

        public void OnAbandoned()
        {
            Interlocked.Increment(ref _abandoned);
            Interlocked.Increment(ref _count);
        }

        public void OnAbandonedSettled()
        {
            Interlocked.Increment(ref _settled);
            var now = Interlocked.Decrement(ref _count);
            // Lowest value ever seen: must stay at zero, so settled never comes before abandoned.
            int seen;
            while (now < (seen = Volatile.Read(ref _lowest)) && Interlocked.CompareExchange(ref _lowest, now, seen) != seen) { }
        }
    }

    private sealed class R1;
    private sealed class R2;
    private sealed class R3;
    private sealed class R4;
    private sealed class R5;
    private sealed class R6;
    private sealed class R7;
    private sealed class R8;
    private sealed class R9;
    private sealed class R10;
    private sealed class R11;
    private sealed class R12;
    private sealed class R13;

    [Fact]
    public void ACompletedTask_OrATokenThatCannotFire_SkipsTheWait()
    {
        var done = Task.FromResult(42);
        Assert.Same(done, SourceOf(DeadlineWait<int>.WaitAsync(done, new CancellationTokenSource().Token)));
        var pending = new TaskCompletionSource<int>().Task;
        Assert.Same(pending, SourceOf(DeadlineWait<int>.WaitAsync(pending, CancellationToken.None)));
        // A canceled token does not beat a completed task, as Task.WaitAsync.
        Assert.Equal(42, DeadlineWait<int>.WaitAsync(done, new CancellationToken(canceled: true)).Result);
    }

    [Fact]
    public async Task TaskFirst_GivesItsResult_AndTheWaitGoesBackToThePool()
    {
        var value = new R1();
        var source = new TaskCompletionSource<R1>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var counter = new Counter();
        var waiting = DeadlineWait<R1>.WaitAsync(source.Task, cts.Token, counter);
        Assert.False(waiting.IsCompleted);
        var wait = SourceOf(waiting);
        var pooled = DeadlineWait<R1>.Pooled(false);

        source.SetResult(value);
        Assert.Same(value, await waiting.AsTask().WaitAsync(Timeout));
        Assert.Equal(pooled + 1, DeadlineWait<R1>.Pooled(false));

        // The token fires after the task won: nothing happens, and the observer is never told.
        await cts.CancelAsync();
        Assert.Equal(0, counter.Abandoned);

        var next = DeadlineWait<R1>.WaitAsync(new TaskCompletionSource<R1>().Task, new CancellationTokenSource().Token);
        Assert.Same(wait, SourceOf(next));
    }

    [Fact]
    public async Task TokenFirst_ThrowsWithTheToken_CountsTheTaskAsAbandonedUntilItCompletes_AndIsNeverReused()
    {
        var source = new TaskCompletionSource<R2>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var counter = new Counter();
        var waiting = DeadlineWait<R2>.WaitAsync(source.Task, cts.Token, counter);
        var wait = SourceOf(waiting);
        var pooled = DeadlineWait<R2>.Pooled(false);

        await cts.CancelAsync();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        Assert.Equal(cts.Token, thrown.CancellationToken);
        // Counted before the cancellation was thrown.
        Assert.Equal(1, counter.Count);
        Assert.Equal(pooled, DeadlineWait<R2>.Pooled(false));

        source.SetResult(new R2());
        await WaitUntilAsync(() => counter.Count == 0);
        Assert.Equal(1, counter.Settled);
        Assert.Equal(0, counter.Lowest);
        Assert.Equal(pooled, DeadlineWait<R2>.Pooled(false));

        var next = DeadlineWait<R2>.WaitAsync(new TaskCompletionSource<R2>().Task, new CancellationTokenSource().Token);
        Assert.NotSame(wait, SourceOf(next));
    }

    [Fact]
    public async Task ATokenAlreadyCanceled_EndsTheWaitAtOnce_AndStillWatchesTheTask()
    {
        var source = new TaskCompletionSource<R3>(TaskCreationOptions.RunContinuationsAsynchronously);
        var counter = new Counter();
        var token = new CancellationToken(canceled: true);
        var waiting = DeadlineWait<R3>.WaitAsync(source.Task, token, counter);
        Assert.True(waiting.IsCanceled);
        Assert.Equal(1, counter.Count);
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        Assert.Equal(token, thrown.CancellationToken);

        source.SetException(new InvalidOperationException("late"));
        await WaitUntilAsync(() => counter.Count == 0);
        Assert.Equal(0, counter.Lowest);
    }

    [Fact]
    public async Task AFaultFirst_ThrowsTheTasksOwnException_AndACanceledTaskATaskCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var faulting = new TaskCompletionSource<R4>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = DeadlineWait<R4>.WaitAsync(faulting.Task, cts.Token);
        var error = new InvalidOperationException("boom");
        faulting.SetException(error);
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(async () => await waiting));

        var canceling = new TaskCompletionSource<R4>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting = DeadlineWait<R4>.WaitAsync(canceling.Task, cts.Token);
        canceling.SetCanceled();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await waiting);
        Assert.False(cts.IsCancellationRequested);
    }

    /// <summary>A fault after the token won is read by the wait, so it is not an unobserved task exception.</summary>
    [Fact]
    public async Task ALateFault_AfterTheTokenWon_IsObserved()
    {
        var unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.InnerExceptions.Any(error => error.Message == "late deadline-wait fault")) Interlocked.Increment(ref unobserved);
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            var counter = new Counter();
            await AbandonThenFaultAsync(counter);
            await WaitUntilAsync(() => counter.Count == 0);
            await Task.Delay(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Equal(0, unobserved);
        }
        finally { TaskScheduler.UnobservedTaskException -= handler; }
    }

    // A method of its own, so nothing of the test holds the faulted task once it returns.
    private static async Task AbandonThenFaultAsync(Counter counter)
    {
        var source = new TaskCompletionSource<R5>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var waiting = DeadlineWait<R5>.WaitAsync(source.Task, cts.Token, counter);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        source.SetException(new InvalidOperationException("late deadline-wait fault"));
    }

    [Fact]
    public async Task AWait_IsReadOnce_ASecondReadThrows()
    {
        using var cts = new CancellationTokenSource();
        var waiting = DeadlineWait<R6>.WaitAsync(Task.FromResult(new R6()), cts.Token);
        Assert.NotNull(await waiting); // the completed-task skip

        var pending = new TaskCompletionSource<R6>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = DeadlineWait<R6>.WaitAsync(pending.Task, cts.Token);
        // An early read throws and leaves the wait intact.
        Assert.Throws<InvalidOperationException>(() => wait.GetAwaiter().GetResult());
        pending.SetResult(new R6());
        await WaitUntilAsync(() => wait.IsCompleted);
        Assert.NotNull(wait.GetAwaiter().GetResult());
        Assert.Throws<InvalidOperationException>(() => wait.GetAwaiter().GetResult());
    }

    /// <summary>
    /// The task and the token race on two threads, many times: every wait ends once, either way, the observer is told
    /// exactly as often as the token won and its count never goes below zero and ends at zero.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskAndTokenRace_EveryWaitEndsOnce_AndTheAbandonedCountReturnsToZero(bool runContinuationsAsynchronously)
    {
        const int rounds = 2_000;
        var counter = new Counter();
        int tokenWins = 0, taskWins = 0;
        for (var i = 0; i < rounds; i++)
        {
            var source = new TaskCompletionSource<R7>();
            using var cts = new CancellationTokenSource();
            var waiting = DeadlineWait<R7>.WaitAsync(source.Task, cts.Token, counter, runContinuationsAsynchronously);
            using var go = new Barrier(2);
            var complete = Task.Run(() =>
            {
                go.SignalAndWait();
                source.SetResult(new R7());
            });
            var cancel = Task.Run(() =>
            {
                go.SignalAndWait();
                cts.Cancel();
            });
            try
            {
                Assert.NotNull(await waiting.AsTask().WaitAsync(Timeout));
                taskWins++;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { tokenWins++; }
            await Task.WhenAll(complete, cancel);
        }
        await WaitUntilAsync(() => counter.Count == 0);
        Assert.Equal(rounds, tokenWins + taskWins);
        Assert.Equal(tokenWins, counter.Abandoned);
        Assert.Equal(tokenWins, counter.Settled);
        Assert.Equal(0, counter.Lowest);
    }

    [Fact]
    public async Task RunContinuationsAsynchronously_ResumesOffTheCompletingThread()
    {
        var source = new TaskCompletionSource<R8>();
        using var cts = new CancellationTokenSource();
        using var completed = new ManualResetEventSlim();
        var resumed = Resume(DeadlineWait<R8>.WaitAsync(source.Task, cts.Token, runContinuationsAsynchronously: true));
        source.SetResult(new R8()); // an inline continuation would block here until the timeout below fails it
        completed.Set();
        Assert.True(await resumed.WaitAsync(Timeout));

        async Task<bool> Resume(ValueTask<R8> waiting)
        {
            await waiting;
            return completed.Wait(Timeout);
        }
    }

    /// <summary>A warm wait the task wins allocates nothing; <c>Task.WaitAsync</c> allocates its promise each time.</summary>
    [Fact]
    public void AWarmWaitThatTheTaskWins_AllocatesNothing_WhereTaskWaitAsyncDoes()
    {
        // The task's completion runs a continuation inline only off a synchronization context, as on the publisher's threads.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { MeasureOffContext(); }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
    }

    private static void MeasureOffContext()
    {
        using var cts = new CancellationTokenSource();
        const int n = 1_000;
        var sources = new TaskCompletionSource<R9>[n + 100];
        for (var i = 0; i < sources.Length; i++) sources[i] = new TaskCompletionSource<R9>();
        var value = new R9();
        for (var i = 0; i < 100; i++) Cycle(sources[i]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 100; i < sources.Length; i++) Cycle(sources[i]);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        var promises = new TaskCompletionSource<R9>[n];
        for (var i = 0; i < n; i++) promises[i] = new TaskCompletionSource<R9>();
        before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var promise in promises)
        {
            var waiting = promise.Task.WaitAsync(cts.Token);
            promise.SetResult(value);
            _ = waiting.GetAwaiter().GetResult();
        }
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before >= n * 64L);

        void Cycle(TaskCompletionSource<R9> source)
        {
            var waiting = DeadlineWait<R9>.WaitAsync(source.Task, cts.Token);
            if (waiting.IsCompleted) throw new InvalidOperationException("the wait should be pending");
            source.SetResult(value);
            _ = waiting.GetAwaiter().GetResult();
        }
    }

    /// <summary>Many waits in flight at once, half ended by their tokens: the pool hands out no source twice.</summary>
    [Fact]
    public async Task ManyConcurrentWaits_EachEndOnce_AndTheCountReturnsToZero()
    {
        var counter = new Counter();
        var work = Enumerable.Range(0, 64).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                var source = new TaskCompletionSource<R10>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var cts = new CancellationTokenSource();
                var waiting = DeadlineWait<R10>.WaitAsync(source.Task, cts.Token, counter);
                var value = new R10();
                if ((i + worker) % 2 == 0)
                {
                    source.SetResult(value);
                    Assert.Same(value, await waiting);
                }
                else
                {
                    await cts.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
                    source.SetResult(value);
                }
            }
        })).ToArray();
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(60));
        await WaitUntilAsync(() => counter.Count == 0);
        Assert.Equal(64 * 100, counter.Abandoned);
        Assert.Equal(0, counter.Lowest);
        // A token-won wait is never pooled, so the workers' last iterations can leave the pool empty. One task-won wait
        // after the run must come back to it.
        var last = new TaskCompletionSource<R10>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var lastCts = new CancellationTokenSource())
        {
            var lastWait = DeadlineWait<R10>.WaitAsync(last.Task, lastCts.Token, counter);
            last.SetResult(new R10());
            await lastWait;
        }
        Assert.InRange(DeadlineWait<R10>.Pooled(false), 1, DeadlineWait<R10>.PoolCapacity);
    }

    [Fact]
    public async Task AnObserverIsOptional()
    {
        var source = new TaskCompletionSource<R11>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var waiting = DeadlineWait<R11>.WaitAsync(source.Task, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        source.SetResult(new R11());
    }

    /// <summary>
    /// The review of PR 40 (2026-12-13): a task that the token has not beaten and that ends canceled with its own
    /// <see cref="OperationCanceledException"/> (here an async method that throws one with a message of its own) gives that
    /// same exception, as <see cref="Task{TResult}.WaitAsync(CancellationToken)"/> does, whether the task was still running
    /// when the wait started (the pooled wait) or had already ended (the skip, which returns the task).
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ATaskCanceledWithItsOwnException_GivesThatSameException_AsTaskWaitAsyncDoes(
        bool alreadyCompleted, bool runContinuationsAsynchronously)
    {
        using var cts = new CancellationTokenSource();
        var own = new OperationCanceledException("the client's own cancellation");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceling = CancelWith(release.Task, own);
        if (alreadyCompleted)
        {
            release.SetResult();
            await WaitUntilAsync(() => canceling.IsCompleted);
        }

        var waiting = DeadlineWait<R12>.WaitAsync(canceling, cts.Token, runContinuationsAsynchronously: runContinuationsAsynchronously);
        var bcl = canceling.WaitAsync(cts.Token);
        Assert.Equal(alreadyCompleted, waiting.IsCompleted);
        release.TrySetResult();

        var fromBcl = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bcl.WaitAsync(Timeout));
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.AsTask().WaitAsync(Timeout));
        Assert.Same(own, fromBcl);
        Assert.Same(own, thrown);
        Assert.False(cts.IsCancellationRequested);

        static async Task<R12> CancelWith(Task release, OperationCanceledException exception)
        {
            await release.ConfigureAwait(false);
            throw exception;
        }
    }

    /// <summary>
    /// A task faulted with an <see cref="OperationCanceledException"/> (not canceled) gives that same exception too, and the
    /// deadline winning still throws a new cancellation carrying the deadline's token.
    /// </summary>
    [Fact]
    public async Task ATaskFaultedWithACancellation_GivesThatSameException_AndTheDeadlineStillWinsWithItsToken()
    {
        using var cts = new CancellationTokenSource();
        var own = new OperationCanceledException("faulted, not canceled");
        var faulting = new TaskCompletionSource<R13>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = DeadlineWait<R13>.WaitAsync(faulting.Task, cts.Token);
        Assert.False(waiting.IsCompleted);
        faulting.SetException(own);
        Assert.Same(own, await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.AsTask().WaitAsync(Timeout)));

        var pending = new TaskCompletionSource<R13>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting = DeadlineWait<R13>.WaitAsync(pending.Task, cts.Token);
        await cts.CancelAsync();
        var deadline = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.AsTask().WaitAsync(Timeout));
        Assert.Equal(cts.Token, deadline.CancellationToken);
        Assert.NotSame(own, deadline);
        pending.SetResult(new R13());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The condition did not become true.");
            await Task.Delay(5);
        }
    }
}
