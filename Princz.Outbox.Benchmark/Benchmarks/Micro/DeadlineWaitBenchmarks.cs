using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Princz.Outbox.Threading;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 29, backlog B12 of docs/performance/net11-runtime-async-review-2026-12-09.md: how the AMQP 1.0 publisher waits
/// for a pending send until the batch's deadline. <c>Control</c> is the wait before commit bfc0bd0, copied from
/// RabbitMqAmqp10OutboxPublisher: <c>await pending.WaitAsync(ct)</c>, with a <c>ContinueWith</c> that counts the send as
/// abandoned when the deadline wins. <c>DeadlineWait</c> is the shipped <see cref="DeadlineWait{T}"/>, a pooled
/// <c>IValueTaskSource</c>. <c>Direct</c> awaits the pending send with no deadline at all: the floor both waits add to, measured
/// for the record and never recommended (micro.py's <c>INFORMATIONAL_ARMS</c>).
/// </summary>
/// <remarks>
/// <para>
/// One operation is one send: a new pending task (a <see cref="TaskCompletionSource{TResult}"/>, as the client's send is),
/// a send method that awaits it through the arm's wait and is suspended there, then the send's completion, as a broker's
/// outcome arrives. The send method uses the pooling builder, as the publisher's does, so its box is not counted per send.
/// The token comes from a <see cref="CancellationTokenSource"/>, as the dispatcher's deadline does, so it can be canceled
/// and no arm skips its wait; it never fires, so the measured path is the common one where the send wins. The
/// <c>ContinueWith</c> of <c>Control</c> runs only when the deadline wins and is not measured here; its code is kept so the
/// arm is the method as it was.
/// </para>
/// <para>
/// <see cref="RunContinuationsAsynchronously"/> is <see cref="DeadlineWait{T}"/>'s option: false resumes the send method on
/// the thread that completed the send, as <c>WaitAsync</c> does; true queues the resume to the thread pool. The library
/// uses false. <c>Control</c>, <c>ControlAgain</c> and <c>Direct</c> have no such option and run the same code in both
/// cases, so their second case is one more A/A reading of the host. With true, the benchmark method itself waits for the
/// thread pool and resumes there; its own state machine is boxed once per invocation of
/// <see cref="MicroBenchmark.Repeats"/> sends, a few bytes per send.
/// </para>
/// <para>
/// Expected from the B12 probe (.NET 10): <c>WaitAsync</c> about +104 B per wait, the pooled wait +0 B, and +40 B with
/// RunContinuationsAsynchronously (the thread-pool work item). Every arm also pays the pending task and its source.
/// </para>
/// </remarks>
public class N29_DeadlineWait : MicroBenchmark
{
    private readonly CancellationTokenSource _deadline = new();
    private readonly Sender _sender = new();

    [Params(false, true)]
    public bool RunContinuationsAsynchronously { get; set; }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_sender.Abandoned != 0) throw new InvalidOperationException($"{_sender.Abandoned} sends counted as abandoned; the deadline never fires.");
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public async Task<int> Control()
    {
        var sum = 0;
        for (var i = 0; i < Repeats; i++)
        {
            var send = new TaskCompletionSource<int>();
            var publish = PublishWaitAsync(send.Task, _deadline.Token, _sender);
            send.SetResult(i);
            sum += await publish;
        }
        return sum;
    }

    /// <summary>The A/A arm: Control's code again, so the report can show what this host's spread is.</summary>
    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<int> ControlAgain()
    {
        var sum = 0;
        for (var i = 0; i < Repeats; i++)
        {
            var send = new TaskCompletionSource<int>();
            var publish = PublishWaitAsync(send.Task, _deadline.Token, _sender);
            send.SetResult(i);
            sum += await publish;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<int> DeadlineWait()
    {
        var sum = 0;
        for (var i = 0; i < Repeats; i++)
        {
            var send = new TaskCompletionSource<int>();
            var publish = PublishDeadlineWaitAsync(send.Task, _deadline.Token, _sender, RunContinuationsAsynchronously);
            send.SetResult(i);
            sum += await publish;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<int> Direct()
    {
        var sum = 0;
        for (var i = 0; i < Repeats; i++)
        {
            var send = new TaskCompletionSource<int>();
            var publish = PublishDirectAsync(send.Task);
            send.SetResult(i);
            sum += await publish;
        }
        return sum;
    }

    /// <summary>The wait before bfc0bd0, as it was in RabbitMqAmqp10OutboxPublisher's send.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    private static async ValueTask<int> PublishWaitAsync(Task<int> pending, CancellationToken ct, Sender sender)
    {
        try { return await pending.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref sender.Abandoned);
            _ = pending.ContinueWith(static (task, state) =>
            {
                _ = task.Exception;
                // ! The state is the sender given below.
                Interlocked.Decrement(ref ((Sender)state!).Abandoned);
            }, sender, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>The wait since bfc0bd0.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    private static async ValueTask<int> PublishDeadlineWaitAsync(Task<int> pending, CancellationToken ct, Sender sender,
        bool runContinuationsAsynchronously) =>
        await DeadlineWait<int>.WaitAsync(pending, ct, sender, runContinuationsAsynchronously);

    /// <summary>No deadline: the floor.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    private static async ValueTask<int> PublishDirectAsync(Task<int> pending) => await pending;

    /// <summary>The publisher's sender link, reduced to its abandoned-send count.</summary>
    private sealed class Sender : IDeadlineWaitObserver
    {
        internal int Abandoned;

        void IDeadlineWaitObserver.OnAbandoned() => Interlocked.Increment(ref Abandoned);

        void IDeadlineWaitObserver.OnAbandonedSettled() => Interlocked.Decrement(ref Abandoned);
    }
}
