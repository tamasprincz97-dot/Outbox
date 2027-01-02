using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Threading;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="SharedPoolValueTaskMethodBuilder{TResult}"/> against the BCL's <see cref="PoolingAsyncValueTaskMethodBuilder{TResult}"/>.
/// Each case runs a twin pair of async methods with the same body, one per builder attribute, and expects the same
/// observations from both. Each test has its own methods, so it reads only its own pool's counters, keyed by the
/// generated state machine's name. The operations are completed by the test, on threads it names, never by timing.
/// </summary>
public sealed class SharedPoolBuilderTests
{
    private static readonly AsyncLocal<int> s_local = new();

    // The box behind a ValueTask, to see which box an operation rented. The field has had this name since .NET Core 2.1.
    private static readonly FieldInfo s_valueTaskObject =
        typeof(ValueTask<int>).GetField("_obj", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("ValueTask<int> has no _obj field.");

    private static BoxPoolCounters Counters(string method) =>
        BoxPoolDiagnostics.Snapshot().Pools.SingleOrDefault(pool => pool.Name?.Contains("+<" + method + ">d__", StringComparison.Ordinal) == true);

    private static object? SourceOf(ValueTask<int> task) => s_valueTaskObject.GetValue(task);

    /// <summary>One read of a completed operation, as the dispatcher's Reap makes it.</summary>
    private static int ReadNow(ValueTask<int> task) => task.GetAwaiter().GetResult();

    private static string Where() =>
        SynchronizationContext.Current is RecordingSynchronizationContext ? "posted" : Thread.CurrentThread.Name ?? "unnamed";

    // ---- Ambient state ---------------------------------------------------------------------------------------------

    private delegate ValueTask<int> AmbientMethod(ControlledValueTaskSource first, ControlledValueTaskSource second,
        bool continueOnCapturedContext, LoggerExternalScopeProvider scopes, ConcurrentQueue<string> seen);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> AmbientBcl(ControlledValueTaskSource first, ControlledValueTaskSource second,
        bool continueOnCapturedContext, LoggerExternalScopeProvider scopes, ConcurrentQueue<string> seen)
    {
        s_local.Value = 1;
        _ = new Activity("one").Start();
        _ = scopes.Push("one");
        await first.Task.ConfigureAwait(continueOnCapturedContext);
        seen.Enqueue(Ambient(scopes));
        s_local.Value = 2;
        _ = new Activity("two").Start();
        _ = scopes.Push("two");
        await second.Task.ConfigureAwait(continueOnCapturedContext);
        seen.Enqueue(Ambient(scopes));
        return 0;
    }

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> AmbientShared(ControlledValueTaskSource first, ControlledValueTaskSource second,
        bool continueOnCapturedContext, LoggerExternalScopeProvider scopes, ConcurrentQueue<string> seen)
    {
        s_local.Value = 1;
        _ = new Activity("one").Start();
        _ = scopes.Push("one");
        await first.Task.ConfigureAwait(continueOnCapturedContext);
        seen.Enqueue(Ambient(scopes));
        s_local.Value = 2;
        _ = new Activity("two").Start();
        _ = scopes.Push("two");
        await second.Task.ConfigureAwait(continueOnCapturedContext);
        seen.Enqueue(Ambient(scopes));
        return 0;
    }

    private static string Ambient(LoggerExternalScopeProvider scopes)
    {
        var names = new List<string>();
        scopes.ForEachScope(static (scope, list) => list.Add(scope?.ToString() ?? ""), names);
        return $"{s_local.Value}/{Activity.Current?.OperationName}/{string.Join('>', names)}";
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AmbientState_SetBeforeTheFirstAwaitAndChangedBetweenSuspensions_IsSeenAfterEachResumption(
        bool continueOnCapturedContext, bool runContinuationsAsynchronously)
    {
        var bcl = await RunAmbient(AmbientBcl, continueOnCapturedContext, runContinuationsAsynchronously);
        var shared = await RunAmbient(AmbientShared, continueOnCapturedContext, runContinuationsAsynchronously);

        Assert.Equal(new[] { "1/one/one", "2/two/one>two" }, bcl);
        Assert.Equal(bcl, shared);
    }

    private static async Task<string[]> RunAmbient(AmbientMethod method, bool continueOnCapturedContext, bool runContinuationsAsynchronously)
    {
        var first = new ControlledValueTaskSource(runContinuationsAsynchronously);
        var second = new ControlledValueTaskSource(runContinuationsAsynchronously);
        var scopes = new LoggerExternalScopeProvider();
        var seen = new ConcurrentQueue<string>();
        var task = TestThreads.OnPool(() => method(first, second, continueOnCapturedContext, scopes, seen));

        // The completing thread has ambient state of its own, which the method must not see.
        void Complete(ControlledValueTaskSource source) => TestThreads.Run("completer", () =>
        {
            s_local.Value = 99;
            _ = new Activity("completer").Start();
            _ = scopes.Push("completer");
            source.SetResult(0);
        });

        Complete(first);
        await second.Registered.WaitAsync(TestThreads.Timeout);
        Complete(second);
        await task.AsTask().WaitAsync(TestThreads.Timeout);
        return seen.ToArray();
    }

    // ---- Suppressed flow -------------------------------------------------------------------------------------------

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> SuppressedBcl(ControlledValueTaskSource source)
    {
        await source.Task;
        return s_local.Value;
    }

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> SuppressedShared(ControlledValueTaskSource source)
    {
        await source.Task;
        return s_local.Value;
    }

    [Fact]
    public void SuppressedFlow_CompletedInlineOnAnotherThread_ResumesWithTheCompletingThreadsValue()
    {
        Assert.Equal(7, RunSuppressed(SuppressedBcl));
        Assert.Equal(7, RunSuppressed(SuppressedShared));
    }

    private static int RunSuppressed(Func<ControlledValueTaskSource, ValueTask<int>> method)
    {
        var source = new ControlledValueTaskSource();
        var task = TestThreads.OnPool(() =>
        {
            s_local.Value = 1;
            using (ExecutionContext.SuppressFlow())
                return method(source);
        });
        TestThreads.Run("completer", () =>
        {
            s_local.Value = 7;
            source.SetResult(0);
        });
        return ReadNow(task);
    }

    // ---- Synchronization context and task scheduler ----------------------------------------------------------------

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> ContextBcl(ControlledValueTaskSource source, bool continueOnCapturedContext, ConcurrentQueue<string> seen)
    {
        var value = await source.Task.ConfigureAwait(continueOnCapturedContext);
        seen.Enqueue("method:" + Where());
        return value;
    }

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> ContextShared(ControlledValueTaskSource source, bool continueOnCapturedContext, ConcurrentQueue<string> seen)
    {
        var value = await source.Task.ConfigureAwait(continueOnCapturedContext);
        seen.Enqueue("method:" + Where());
        return value;
    }

    /// <summary>Consumes the returned ValueTask with await, as a caller under the same context would.</summary>
    private static async Task<int> Consume(ValueTask<int> task, bool continueOnCapturedContext, ConcurrentQueue<string> seen)
    {
        var value = await task.ConfigureAwait(continueOnCapturedContext);
        seen.Enqueue("consumer:" + Where());
        return value;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnderASynchronizationContext_PlainAwaitPostsThere_AndConfigureAwaitFalseDoesNot(bool continueOnCapturedContext)
    {
        var bcl = await RunUnderSynchronizationContext(ContextBcl, continueOnCapturedContext);
        var shared = await RunUnderSynchronizationContext(ContextShared, continueOnCapturedContext);

        // The method's await and the consumer's await each post once.
        Assert.Equal(continueOnCapturedContext ? 2 : 0, bcl.Posts);
        Assert.Equal(continueOnCapturedContext ? new[] { "method:posted", "consumer:posted" } : new[] { "method:completer", "consumer:completer" }, bcl.Seen);
        Assert.Equal(bcl.Posts, shared.Posts);
        Assert.Equal(bcl.Seen, shared.Seen);
    }

    private static async Task<(int Posts, string[] Seen)> RunUnderSynchronizationContext(
        Func<ControlledValueTaskSource, bool, ConcurrentQueue<string>, ValueTask<int>> method, bool continueOnCapturedContext)
    {
        var context = new RecordingSynchronizationContext();
        var source = new ControlledValueTaskSource();
        var seen = new ConcurrentQueue<string>();
        var consumer = TestThreads.OnPool(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                return Consume(method(source, continueOnCapturedContext, seen), continueOnCapturedContext, seen);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        });
        TestThreads.Run("completer", () => source.SetResult(5));
        Assert.Equal(5, await consumer.WaitAsync(TestThreads.Timeout));
        return (context.Posts, seen.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnderAOneThreadTaskScheduler_PlainAwaitRunsThere_AndConfigureAwaitFalseDoesNot(bool continueOnCapturedContext)
    {
        var bcl = await RunUnderTaskScheduler(ContextBcl, continueOnCapturedContext);
        var shared = await RunUnderTaskScheduler(ContextShared, continueOnCapturedContext);

        Assert.Equal(continueOnCapturedContext ? new[] { "method:scheduler", "consumer:scheduler" } : new[] { "method:completer", "consumer:completer" }, bcl);
        Assert.Equal(bcl, shared);
    }

    private static async Task<string[]> RunUnderTaskScheduler(
        Func<ControlledValueTaskSource, bool, ConcurrentQueue<string>, ValueTask<int>> method, bool continueOnCapturedContext)
    {
        using var scheduler = new SingleThreadTaskScheduler("scheduler");
        var source = new ControlledValueTaskSource();
        var seen = new ConcurrentQueue<string>();
        // The outer task ends once the method has suspended and the consumer has registered.
        var consumer = await Task.Factory.StartNew(
            () => Consume(method(source, continueOnCapturedContext, seen), continueOnCapturedContext, seen),
            CancellationToken.None, TaskCreationOptions.DenyChildAttach, scheduler).WaitAsync(TestThreads.Timeout);
        TestThreads.Run("completer", () => source.SetResult(5));
        Assert.Equal(5, await consumer.WaitAsync(TestThreads.Timeout));
        return seen.ToArray();
    }

    // ---- Synchronous completion ------------------------------------------------------------------------------------

    private delegate ValueTask<int> SyncMethod(ControlledValueTaskSource? pending, Exception? fault, int value);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> SyncBcl(ControlledValueTaskSource? pending, Exception? fault, int value)
    {
        if (fault is not null) throw fault;
        if (pending is not null) await pending.Task;
        return value;
    }

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> SyncShared(ControlledValueTaskSource? pending, Exception? fault, int value)
    {
        if (fault is not null) throw fault;
        if (pending is not null) await pending.Task;
        return value;
    }

    [Fact]
    public async Task SynchronousSuccessFaultAndCancellation_SurfaceFromTheValueTask_AndRentNoBox()
    {
        var bcl = await RunSynchronous(SyncBcl);

        // One suspension first, so the pool exists and the counters below belong to it.
        var warm = new ControlledValueTaskSource();
        var warmTask = TestThreads.OnPool(() => SyncShared(warm, null, 1));
        TestThreads.Run("completer", () => warm.SetResult(0));
        Assert.Equal(1, ReadNow(warmTask));
        var before = Counters(nameof(SyncShared));
        Assert.Equal(1, before.Rented);

        var shared = await RunSynchronous(SyncShared);

        Assert.Equal(new[] { "succeeded 3", "faulted, the same exception", "canceled, the same exception" }, bcl);
        Assert.Equal(bcl, shared);
        Assert.Equal(before.Rented, Counters(nameof(SyncShared)).Rented);
    }

    private static async Task<string[]> RunSynchronous(SyncMethod method)
    {
        var success = TestThreads.OnPool(() => method(null, null, 3));
        var succeeded = success.IsCompletedSuccessfully ? $"succeeded {await success}" : "did not succeed synchronously";

        var fault = new InvalidOperationException("synchronous fault");
        var faulted = TestThreads.OnPool(() => method(null, fault, 0));
        var faultedStatus = faulted.IsFaulted ? "faulted" : "not faulted";
        var faultedRead = ReferenceEquals(await Catch(faulted), fault) ? "the same exception" : "another exception";

        // A default token: canceled all the same, as with the BCL builders.
        var cancellation = new OperationCanceledException();
        var canceled = TestThreads.OnPool(() => method(null, cancellation, 0));
        var canceledStatus = canceled.IsCanceled ? "canceled" : "not canceled";
        var canceledRead = ReferenceEquals(await Catch(canceled), cancellation) ? "the same exception" : "another exception";

        return [succeeded, $"{faultedStatus}, {faultedRead}", $"{canceledStatus}, {canceledRead}"];
    }

    private static async Task<Exception?> Catch(ValueTask<int> task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    // ---- Delayed consumption ---------------------------------------------------------------------------------------

    private delegate ValueTask<int> DelayedMethod(ControlledValueTaskSource source, Exception? fault, CancellationToken cancellationToken);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> DelayedBcl(ControlledValueTaskSource source, Exception? fault, CancellationToken cancellationToken)
    {
        var value = await source.Task;
        cancellationToken.ThrowIfCancellationRequested();
        if (fault is not null) throw fault;
        return value;
    }

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> DelayedShared(ControlledValueTaskSource source, Exception? fault, CancellationToken cancellationToken)
    {
        var value = await source.Task;
        cancellationToken.ThrowIfCancellationRequested();
        if (fault is not null) throw fault;
        return value;
    }

    [Theory]
    [InlineData("success", "succeeded, result 11")]
    [InlineData("fault", "faulted, the same exception")]
    [InlineData("cancellation", "canceled, the method's token")]
    public async Task DelayedRead_KeepsTheOutcome_ReturnsTheBox_AndTheNextOperationRentsTheSameBox(string outcome, string expected)
    {
        var (bcl, _) = await RunDelayed(DelayedBcl, outcome);
        // Warms the pool, so the measured operation rents an idle box: a rent from an empty pool allocates, and its return
        // would add one to Retained.
        await RunDelayed(DelayedShared, "success");

        var before = Counters(nameof(DelayedShared));
        var (shared, box) = await RunDelayed(DelayedShared, outcome);
        var afterRead = Counters(nameof(DelayedShared));

        Assert.Equal(expected, bcl);
        Assert.Equal(bcl, shared);
        Assert.Equal(before.Returned + 1, afterRead.Returned);
        Assert.Equal(before.Retained, afterRead.Retained);

        var next = new ControlledValueTaskSource();
        var nextTask = TestThreads.OnPool(() => DelayedShared(next, null, CancellationToken.None));
        Assert.Same(box, SourceOf(nextTask));
        Assert.Equal(afterRead.Missed, Counters(nameof(DelayedShared)).Missed);
        TestThreads.Run("completer", () => next.SetResult(12));
        Assert.Equal(12, ReadNow(nextTask));
    }

    private static async Task<(string Observed, object? Box)> RunDelayed(DelayedMethod method, string outcome)
    {
        using var cancellation = new CancellationTokenSource();
        if (outcome == "cancellation") await cancellation.CancelAsync();
        var fault = outcome == "fault" ? new InvalidOperationException("delayed fault") : null;
        var source = new ControlledValueTaskSource();
        var task = TestThreads.OnPool(() => method(source, fault, cancellation.Token));
        TestThreads.Run("completer", () => source.SetResult(11));

        // The method has completed; its result waits until it is read below.
        var box = SourceOf(task);
        var status = task.IsCompletedSuccessfully ? "succeeded" : task.IsCanceled ? "canceled" : task.IsFaulted ? "faulted" : "pending";
        try
        {
            return ($"{status}, result {await task}", box);
        }
        catch (OperationCanceledException e)
        {
            return ($"{status}, {(e.CancellationToken == cancellation.Token ? "the method's token" : "another token")}", box);
        }
        catch (Exception e)
        {
            return ($"{status}, {(ReferenceEquals(e, fault) ? "the same exception" : "another exception")}", box);
        }
    }

    // ---- Without a result ------------------------------------------------------------------------------------------

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder))]
    private static async ValueTask NoResultShared(ControlledValueTaskSource? source, Exception? fault)
    {
        if (source is not null) await source.Task;
        if (fault is not null) throw fault;
    }

    [Fact]
    public async Task MethodWithoutAResult_KeepsTheOutcome_AndReusesItsBoxAfterEachRead()
    {
        Assert.True(NoResultShared(null, null).IsCompletedSuccessfully);
        var fault = new InvalidOperationException("fault");
        Assert.Same(fault, await Assert.ThrowsAsync<InvalidOperationException>(async () => await NoResultShared(null, fault)));
        Assert.Equal(0, Counters(nameof(NoResultShared)).Rented);

        foreach (var error in new Exception?[] { null, fault, new OperationCanceledException() })
        {
            var source = new ControlledValueTaskSource();
            var task = TestThreads.OnPool(() => NoResultShared(source, error));
            Assert.False(task.IsCompleted);
            // Each completion is on a thread of its own, where the cache of the BCL builder would not find the box again.
            TestThreads.Run("completer", () => source.SetResult(0));
            Assert.Equal((error is null, error is OperationCanceledException), (task.IsCompletedSuccessfully, task.IsCanceled));
            Assert.Same(error, await Record.ExceptionAsync(async () => await task));
        }
        var counters = Counters(nameof(NoResultShared));
        Assert.Equal((3L, 1L, 3L), (counters.Rented, counters.Missed, counters.Returned));
    }

    // ---- Stale and premature reads ---------------------------------------------------------------------------------
    // Shared builder only: the BCL box recycles even on a bad read, which would hand a live box to the next rent.

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> StaleShared(ControlledValueTaskSource source) => await source.Task + 1;

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> PrematureShared(ControlledValueTaskSource source) => await source.Task + 1;

    [Fact]
    public void ReadWithTheOldToken_AfterTheBoxIsReused_Throws_AndLeavesTheNewOperationIntact()
    {
        var first = new ControlledValueTaskSource();
        var firstTask = TestThreads.OnPool(() => StaleShared(first));
        TestThreads.Run("completer", () => first.SetResult(1));
        Assert.Equal(2, ReadNow(firstTask));

        var second = new ControlledValueTaskSource();
        var secondTask = TestThreads.OnPool(() => StaleShared(second));
        Assert.Same(SourceOf(firstTask), SourceOf(secondTask));
        var returned = Counters(nameof(StaleShared)).Returned;

        Assert.Throws<InvalidOperationException>(() => ReadNow(firstTask));
        Assert.Equal(returned, Counters(nameof(StaleShared)).Returned);

        TestThreads.Run("completer", () => second.SetResult(5));
        Assert.Equal(6, ReadNow(secondTask));
        Assert.Equal(returned + 1, Counters(nameof(StaleShared)).Returned);
    }

    [Fact]
    public void ReadBeforeCompletion_Throws_AndDoesNotReturnTheBox()
    {
        var source = new ControlledValueTaskSource();
        var task = TestThreads.OnPool(() => PrematureShared(source));
        var returned = Counters(nameof(PrematureShared)).Returned;

        Assert.Throws<InvalidOperationException>(() => ReadNow(task));
        Assert.Equal(returned, Counters(nameof(PrematureShared)).Returned);

        TestThreads.Run("completer", () => source.SetResult(3));
        Assert.Equal(4, ReadNow(task));
        Assert.Equal(returned + 1, Counters(nameof(PrematureShared)).Returned);
    }

    // ---- Read inside the continuation ------------------------------------------------------------------------------

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> InsideBcl(ControlledValueTaskSource source) => await source.Task + 1;

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> InsideShared(ControlledValueTaskSource source) => await source.Task + 1;

    [Fact]
    public void ReadInsideTheRegisteredContinuation_RecyclesTheBox_AndTheMethodCompletesNormally()
    {
        var bcl = RunReadInside(InsideBcl);
        var before = Counters(nameof(InsideShared));
        var shared = RunReadInside(InsideShared);

        Assert.Equal("read 8", bcl);
        Assert.Equal(bcl, shared);
        Assert.Equal(before.Returned + 1, Counters(nameof(InsideShared)).Returned);
    }

    private static string RunReadInside(Func<ControlledValueTaskSource, ValueTask<int>> method)
    {
        var source = new ControlledValueTaskSource();
        var observed = "the continuation did not run";
        TestThreads.OnPool(() =>
        {
            var awaiter = method(source).GetAwaiter();
            awaiter.UnsafeOnCompleted(() =>
            {
                try
                {
                    observed = $"read {awaiter.GetResult()}";
                }
                catch (Exception e)
                {
                    observed = e.GetType().Name;
                }
            });
            return 0;
        });

        // The method resumes inline on this thread, completes its box, and the continuation reads it there; an exception
        // on the way out of the method's MoveNext would fail the run.
        TestThreads.Run("completer", () => source.SetResult(7));
        return observed;
    }

    // ---- Concurrency -----------------------------------------------------------------------------------------------

    private const int ConcurrentThreads = 8;
    private const int ConcurrentIterations = 500;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> ConcurrentBcl(ControlledValueTaskSource source)
    {
        await source.Task;
        return s_local.Value;
    }

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> ConcurrentShared(ControlledValueTaskSource source)
    {
        await source.Task;
        return s_local.Value;
    }

    [Fact]
    public void ConcurrentOperations_WithDistinctAsyncLocalValues_StayIsolatedAcrossBoxReuse()
    {
        Assert.Empty(RunConcurrent(ConcurrentBcl));

        var before = Counters(nameof(ConcurrentShared));
        Assert.Empty(RunConcurrent(ConcurrentShared));
        var after = Counters(nameof(ConcurrentShared));

        Assert.Equal(before.Rented + (ConcurrentThreads * ConcurrentIterations), after.Rented);
        // At most one operation per thread is outstanding, so at most that many boxes are ever created; every other rent
        // reused a box, often one another thread returned.
        Assert.InRange(after.Missed - before.Missed, 0, ConcurrentThreads);
    }

    private static string[] RunConcurrent(Func<ControlledValueTaskSource, ValueTask<int>> method)
    {
        var failures = new ConcurrentQueue<string>();
        TestThreads.Run("worker", ConcurrentThreads, index =>
        {
            for (var n = 0; n < ConcurrentIterations; n++)
            {
                var expected = (index * 100_000) + n;
                s_local.Value = expected;
                var source = new ControlledValueTaskSource();
                var task = method(source);

                // The completing thread's own value differs; the method must resume with the one it captured.
                s_local.Value = -1;
                source.SetResult(0);
                if (!task.IsCompletedSuccessfully)
                {
                    failures.Enqueue($"thread {index}, operation {n}: not completed after an inline completion");
                    continue;
                }

                var seen = ReadNow(task);
                if (seen != expected) failures.Enqueue($"thread {index}, operation {n}: the method saw {seen}, expected {expected}");
                if (s_local.Value != -1) failures.Enqueue($"thread {index}, operation {n}: the completing thread now sees {s_local.Value}");
            }
        });
        return failures.ToArray();
    }

    // ---- Burst -----------------------------------------------------------------------------------------------------

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> BurstBcl(ControlledValueTaskSource source) => await source.Task;

    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
    private static async ValueTask<int> BurstShared(ControlledValueTaskSource source) => await source.Task;

    [Fact]
    public void Burst_FromAColdPool_KeepsTheCapDropsTheRest_AndTheNextBurstMissesNothing()
    {
        Assert.Equal(Enumerable.Range(0, 300), RunBurst(BurstBcl, 300));

        Assert.Equal(0, Counters(nameof(BurstShared)).Rented);
        Assert.Equal(Enumerable.Range(0, 300), RunBurst(BurstShared, 300));
        var first = Counters(nameof(BurstShared));
        Assert.Equal(300, first.Rented);
        Assert.Equal(300, first.Missed);
        Assert.Equal(300, first.Returned);
        Assert.Equal(44, first.Dropped);
        Assert.Equal(256, first.Retained);
        Assert.Equal(300, first.PeakOutstanding);

        Assert.Equal(Enumerable.Range(0, 256), RunBurst(BurstShared, 256));
        var second = Counters(nameof(BurstShared));
        Assert.Equal(556, second.Rented);
        Assert.Equal(300, second.Missed);
        Assert.Equal(556, second.Returned);
        Assert.Equal(44, second.Dropped);
        Assert.Equal(256, second.Retained);
    }

    /// <summary>Starts <paramref name="count"/> operations, all pending at once, then completes them all, then reads them all.</summary>
    private static int[] RunBurst(Func<ControlledValueTaskSource, ValueTask<int>> method, int count)
    {
        var sources = Enumerable.Range(0, count).Select(_ => new ControlledValueTaskSource()).ToArray();
        var tasks = TestThreads.OnPool(() => sources.Select(method).ToArray());
        for (var i = 0; i < count; i++) sources[i].SetResult(i);
        return tasks.Select(ReadNow).ToArray();
    }
}
