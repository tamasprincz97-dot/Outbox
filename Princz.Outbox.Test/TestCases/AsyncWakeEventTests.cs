using System.Reflection;
using Princz.Outbox.Threading;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="AsyncWakeEvent"/>: an async auto-reset event adapted from ProtoPromise's <c>AsyncAutoResetEvent</c>, whose signal
/// stays taken until the woken wait completes, so signals in between coalesce into it. Waits are pooled value-task sources
/// that go back to their pool when their result is read.
/// </summary>
public sealed class AsyncWakeEventTests
{
    private static readonly AsyncLocal<int> s_local = new();

    // The source behind a ValueTask, to see whether a wait reused a pooled waiter.
    private static readonly FieldInfo s_valueTaskObject =
        typeof(ValueTask).GetField("_obj", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("ValueTask has no _obj field.");

    private static object? SourceOf(ValueTask task) => s_valueTaskObject.GetValue(task);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void Wait_AfterASignal_CompletesAtOnce_AndTakesTheSignal()
    {
        var wake = new AsyncWakeEvent();
        wake.Set();
        Assert.True(wake.WaitAsync(CancellationToken.None).IsCompletedSuccessfully);
        Assert.False(wake.WaitAsync(CancellationToken.None).IsCompleted);
    }

    [Fact]
    public void Signals_BeforeAWait_CoalesceIntoOneWake()
    {
        var wake = new AsyncWakeEvent();
        for (var i = 0; i < 10; i++) wake.Set();
        Assert.True(wake.WaitAsync(CancellationToken.None).IsCompletedSuccessfully);
        Assert.False(wake.WaitAsync(CancellationToken.None).IsCompleted);
    }

    [Fact]
    public async Task Signal_WakesAPendingWaiter()
    {
        var wake = new AsyncWakeEvent();
        var waiting = wake.WaitAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        wake.Set();
        await waiting.AsTask().WaitAsync(Timeout);
    }

    /// <summary>The continuation runs on the thread pool, never inside <see cref="AsyncWakeEvent.Set"/>.</summary>
    [Fact]
    public async Task Signal_DoesNotRunTheWaitersContinuationInline()
    {
        var wake = new AsyncWakeEvent();
        using var signalReturned = new ManualResetEventSlim();
        var resumed = WaitThenBlock();
        wake.Set(); // an inline continuation would block here until the timeout below fails it
        signalReturned.Set();
        Assert.True(await resumed.WaitAsync(Timeout));

        async Task<bool> WaitThenBlock()
        {
            await wake.WaitAsync(CancellationToken.None);
            return signalReturned.Wait(Timeout);
        }
    }

    /// <summary>
    /// Signals between the hand-off and the wait's completion coalesce into the wake, as signals before the channel notifier's
    /// read continuation cleared its pending flag did. Where the completion falls among them is the thread pool's choice, so
    /// a burst makes this wake and at most one more; a signal after the completed wait was read makes the next one.
    /// </summary>
    [Fact]
    public async Task Signals_BetweenHandOffAndCompletion_MakeAtMostOneMoreWake_AndASignalAfterTheWakeWakesAgain()
    {
        var wake = new AsyncWakeEvent();
        var waiting = wake.WaitAsync(CancellationToken.None);
        wake.Set();
        wake.Set();
        wake.Set();
        await waiting.AsTask().WaitAsync(Timeout);

        var next = wake.WaitAsync(CancellationToken.None);
        if (next.IsCompleted)
        {
            await next; // a signal of the burst came after the completion
            next = wake.WaitAsync(CancellationToken.None);
        }
        Assert.False(next.IsCompleted);
        wake.Set();
        await next.AsTask().WaitAsync(Timeout);
    }

    [Fact]
    public async Task Waiters_AreWokenOneSignalEach_InArrivalOrder()
    {
        var wake = new AsyncWakeEvent();
        var first = wake.WaitAsync(CancellationToken.None).AsTask();
        var second = wake.WaitAsync(CancellationToken.None).AsTask();
        wake.Set();
        await first.WaitAsync(Timeout);
        Assert.False(second.IsCompleted);
        wake.Set();
        await second.WaitAsync(Timeout);
    }

    [Fact]
    public async Task AnAlreadyCanceledToken_FailsTheWait_AndLeavesTheSignal()
    {
        var wake = new AsyncWakeEvent();
        wake.Set();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceled = wake.WaitAsync(cts.Token);
        Assert.True(canceled.IsCanceled);
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.True(wake.WaitAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task CancelingAPendingWait_ThrowsWithItsToken_AndTheNextSignalIsNotLost()
    {
        var wake = new AsyncWakeEvent();
        using var cts = new CancellationTokenSource();
        var waiting = wake.WaitAsync(cts.Token);
        cts.Cancel();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting.AsTask().WaitAsync(Timeout));
        Assert.Equal(cts.Token, ex.CancellationToken);

        wake.Set();
        Assert.True(wake.WaitAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    /// <summary>A canceled waiter in front of the queue does not swallow a signal meant for the one behind it.</summary>
    [Fact]
    public async Task ACanceledWaiter_IsSkipped_ByTheNextSignal()
    {
        var wake = new AsyncWakeEvent();
        using var cts = new CancellationTokenSource();
        var canceled = wake.WaitAsync(cts.Token).AsTask();
        var behind = wake.WaitAsync(CancellationToken.None).AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(Timeout));
        wake.Set();
        await behind.WaitAsync(Timeout);
    }

    /// <summary>Cancel and signal race on the same wait: exactly one signal is seen, by that wait or by the next.</summary>
    [Fact]
    public async Task CancelRacingSignal_NeitherLosesNorDuplicatesTheSignal()
    {
        var wake = new AsyncWakeEvent();
        var woken = 0;
        var canceled = 0;
        for (var i = 0; i < 20_000; i++)
        {
            using var cts = new CancellationTokenSource();
            var waiting = wake.WaitAsync(cts.Token);
            using var go = new Barrier(2);
            var canceler = Task.Run(() =>
            {
                go.SignalAndWait();
                cts.Cancel();
            });
            go.SignalAndWait();
            wake.Set();
            await canceler.WaitAsync(Timeout);
            try
            {
                await waiting.AsTask().WaitAsync(Timeout);
                woken++;
                var next = wake.WaitAsync(CancellationToken.None);
                Assert.False(next.IsCompleted, $"round {i}: a woken wait left a second signal");
                wake.Set();
                await next.AsTask().WaitAsync(Timeout); // back to idle for the next round
            }
            catch (OperationCanceledException)
            {
                canceled++;
                Assert.True(wake.WaitAsync(CancellationToken.None).IsCompletedSuccessfully, $"round {i}: the signal was lost to a canceled wait");
            }
        }
        Assert.Equal(20_000, woken + canceled);
    }

    /// <summary>Producers signal after each increment; the consumer must see every increment without a timeout.</summary>
    [Fact]
    public async Task ConcurrentProducers_NeverLoseAWake()
    {
        var wake = new AsyncWakeEvent();
        const int producers = 4, perProducer = 20_000;
        long produced = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        var consumer = Task.Run(async () =>
        {
            long seen = 0;
            while (seen < producers * perProducer)
            {
                await wake.WaitAsync(stop.Token);
                seen = Interlocked.Read(ref produced);
            }
        });
        var producing = Enumerable.Range(0, producers).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < perProducer; i++)
            {
                Interlocked.Increment(ref produced);
                wake.Set();
            }
        })).ToArray();

        await Task.WhenAll(producing);
        await consumer; // throws OperationCanceledException if a wake was lost
    }

    [Fact]
    public async Task AWait_ReusesItsPooledWaiter_AndAStaleResultReadThrows()
    {
        var wake = new AsyncWakeEvent();
        var first = wake.WaitAsync(CancellationToken.None);
        var source = SourceOf(first);
        Assert.NotNull(source);
        wake.Set();
        await first;

        var second = wake.WaitAsync(CancellationToken.None);
        Assert.Same(source, SourceOf(second));
        // The first ValueTask's token is stale: reading it again must not touch the waiter the second wait holds.
        Assert.Throws<InvalidOperationException>(() => first.GetAwaiter().GetResult());
        Assert.False(second.IsCompleted);
        wake.Set();
        await second;
    }

    [Fact]
    public async Task ExecutionContext_FlowsAcrossTheWait()
    {
        var wake = new AsyncWakeEvent();
        s_local.Value = 42;
        var seen = Observe();
        s_local.Value = 0;
        wake.Set();
        Assert.Equal(42, await seen.WaitAsync(Timeout));

        async Task<int> Observe()
        {
            await wake.WaitAsync(CancellationToken.None);
            return s_local.Value;
        }
    }

    /// <summary>
    /// A wait that suspends, with a cancelable token as the host's stopping token is, allocates nothing once its waiter is
    /// pooled: the token's registration node is reused by its source.
    /// </summary>
    [Fact]
    public void ASuspendedWaitWithACancelableToken_AllocatesNothingInSteadyState()
    {
        var wake = new AsyncWakeEvent();
        using var cts = new CancellationTokenSource();
        for (var i = 0; i < 100; i++) Cycle();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++) Cycle();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Cycle()
        {
            var waiting = wake.WaitAsync(cts.Token);
            if (waiting.IsCompleted) throw new InvalidOperationException("the wait should have suspended");
            wake.Set();
            // The wait completes on the thread pool; spin without a lambda, whose closure would be counted.
            var deadline = Environment.TickCount64 + 10_000;
            while (!waiting.IsCompleted)
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException("the signal did not complete the wait");
                Thread.Yield();
            }
            waiting.GetAwaiter().GetResult();
        }
    }
}
