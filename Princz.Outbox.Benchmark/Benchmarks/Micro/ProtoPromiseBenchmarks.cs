using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using DotNext.Threading;
using Proto.Promises;
using ProtoAsyncLock = Proto.Promises.Threading.AsyncLock;

namespace Princz.Outbox.Benchmark.Micro;

// The ProtoPromise evaluation (docs/performance/protopromise-evaluation-2026-11-22.md, run guide
// docs/performance/protopromise-benchmarks-guide.md). One class per hot-path shape of the library, each with the library's
// code today as Control and ProtoPromise in its two possible uses as candidates:
// - internal only: an async Promise method that awaits the clients' ValueTasks and is awaited by the library's own code;
// - public API: the same method handed out through AsValueTask() where a public interface returns ValueTask
//   (docs/Guides/async-interoperability.md).
// Every arm checks in its GlobalCleanup that it produced the outcomes the control produces, so an arm that skipped work
// fails its case instead of winning it.

/// <summary>Shared pieces of the ProtoPromise items.</summary>
internal static class ProtoPromiseBench
{
    /// <summary>
    /// The library would need ExecutionContext to flow: the dispatcher keeps its batch span in <c>Activity.Current</c>, an
    /// AsyncLocal, and logger scopes are AsyncLocal too. The switch is process-wide and one-way (setting it back to false
    /// throws), so only the arm whose process turns it on may call this. An --inProcess run leaves it on for later cases.
    /// </summary>
    internal static void FlowExecutionContext() => Proto.Promises.Promise.Config.AsyncFlowExecutionContextEnabled = true;

    /// <summary>Fails the case when an arm left an outcome unwritten or wrong.</summary>
    internal static void RequireAll(int[] results, int expected, string what)
    {
        for (var i = 0; i < results.Length; i++)
        {
            if (results[i] != expected)
                throw new System.InvalidOperationException($"{what}: outcome {i} is {results[i]}, expected {expected}. The arm skipped work.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Classify(in OutboxPublishResult result) => result.Status == OutboxPublishStatus.Published ? 1 : 2;
}

/// <summary>
/// ProtoPromise item 1: the dispatcher's per-message async method (<c>PublishAtAsync</c>: await the publisher, classify,
/// store the outcome) on each async return type. A batch starts <see cref="InFlight"/> publishes from one thread, the
/// publisher's waiters complete them on the same thread, and the batch reads each result once.
/// </summary>
/// <remarks>
/// <para>
/// Control is the library today: <c>async ValueTask</c> with <see cref="PoolingAsyncValueTaskMethodBuilder"/>. Its cache
/// holds one box per thread and one per core (no setting changes that), so many suspended at once from one thread miss it
/// (experiments e15: about 86 B per message). ProtoPromise pools in one unbounded stack per type behind a spin lock.
/// </para>
/// <para>
/// <see cref="InFlight"/>: 1 is a lone publish, 16 the default <c>PublishParallelism</c>, 64 four concurrent batches of 16
/// (<c>ConcurrentBatches</c> 4). <see cref="Pending"/> false completes each waiter before the publish starts (a broker
/// that confirms synchronously, a buffered Kafka produce), so no method suspends. <c>ControlAgain</c> is the A/A arm.
/// </para>
/// </remarks>
public class P01_PublishStateMachine : MicroBenchmark
{
    private DeliverySource[] _sources = [];
    private ValueTask[] _tasks = [];
    private Task[] _bclTasks = [];
    private Promise[] _promises = [];
    private readonly int[] _results = new int[Rows];

    [Params(1, 16, 64)]
    public int InFlight { get; set; }

    [Params(true, false)]
    public bool Pending { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _sources = [.. Enumerable.Range(0, InFlight).Select(_ => new DeliverySource())];
        _tasks = new ValueTask[InFlight];
        _bclTasks = new Task[InFlight];
        _promises = new Promise[InFlight];
    }

    [GlobalSetup(Target = nameof(PromiseFlowingContext))]
    public void SetupFlowingContext()
    {
        Setup();
        ProtoPromiseBench.FlowExecutionContext();
    }

    [GlobalCleanup]
    public void Cleanup() => ProtoPromiseBench.RequireAll(_results, 1, nameof(P01_PublishStateMachine));

    [Benchmark(Baseline = true, OperationsPerInvoke = Rows)]
    public async Task<int> Control()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _tasks[i] = PooledAt(Begin(i), batch + i);
            Complete();
            for (var i = 0; i < InFlight; i++) await _tasks[i];
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> ControlAgain()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _tasks[i] = PooledAt(Begin(i), batch + i);
            Complete();
            for (var i = 0; i < InFlight; i++) await _tasks[i];
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> DefaultValueTask()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _tasks[i] = DefaultAt(Begin(i), batch + i);
            Complete();
            for (var i = 0; i < InFlight; i++) await _tasks[i];
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> PlainTask()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _bclTasks[i] = TaskAt(Begin(i), batch + i);
            Complete();
            for (var i = 0; i < InFlight; i++) await _bclTasks[i];
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> AsyncPromise() => await PromiseBatches();

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> PromiseFlowingContext() => await PromiseBatches();

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> PromiseAsValueTask()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _tasks[i] = PromiseAt(Begin(i), batch + i).AsValueTask();
            Complete();
            for (var i = 0; i < InFlight; i++) await _tasks[i];
        }
        return _results[^1];
    }

    private async Task<int> PromiseBatches()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _promises[i] = PromiseAt(Begin(i), batch + i);
            Complete();
            for (var i = 0; i < InFlight; i++) await _promises[i];
        }
        return _results[^1];
    }

    // Completes the waiter up front when nothing is to suspend.
    private DeliverySource Begin(int i)
    {
        var source = _sources[i];
        if (!Pending) source.Complete();
        return source;
    }

    private void Complete()
    {
        if (!Pending) return;
        for (var i = 0; i < InFlight; i++) _sources[i].Complete();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PooledAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = ProtoPromiseBench.Classify(result);
    }

    private async ValueTask DefaultAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = ProtoPromiseBench.Classify(result);
    }

    private async Task TaskAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = ProtoPromiseBench.Classify(result);
    }

    private async Promise PromiseAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = ProtoPromiseBench.Classify(result);
    }
}

/// <summary>
/// ProtoPromise item 2: one phase deadline of a batch (read, publish or save). Control is the library's reused
/// <see cref="OutboxPhaseDeadline"/>. The arms build the deadline from ProtoPromise's pooled <c>CancelationSource</c> with
/// its timer and the host-stop link. Npgsql, RabbitMQ.Client and the other clients take a
/// <see cref="CancellationToken"/>, so the realistic arm converts with <c>ToCancellationToken()</c>, which creates a BCL
/// source per ProtoPromise source; <c>ProtoTokenOnly</c> skips that and shows what a promise-only path would cost.
/// </summary>
public class P02_PhaseDeadline : MicroBenchmark
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private readonly OutboxPhaseDeadline _deadline = new();
    private readonly CancellationTokenSource _host = new();
    private CancelationSource _protoHost;
    private CancelationToken _protoHostToken;

    [GlobalSetup]
    public void Setup()
    {
        _protoHost = CancelationSource.New();
        _protoHostToken = _protoHost.Token;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _protoHost.Dispose();
        _host.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public bool Control()
    {
        var canceled = false;
        for (var i = 0; i < Repeats; i++)
        {
            canceled |= _deadline.Start(Limit, _host.Token).IsCancellationRequested;
            _deadline.Stop();
        }
        return canceled;
    }

    /// <summary>The A/A arm: Control's code again, so the report can show what this host's spread is.</summary>
    [Benchmark(OperationsPerInvoke = Repeats)]
    public bool ControlAgain()
    {
        var canceled = false;
        for (var i = 0; i < Repeats; i++)
        {
            canceled |= _deadline.Start(Limit, _host.Token).IsCancellationRequested;
            _deadline.Stop();
        }
        return canceled;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public bool CancelationSourceToBcl()
    {
        var canceled = false;
        // Converted once per invocation: the host token is the same for the dispatcher's life.
        var hostToken = _host.Token.ToCancelationToken();
        for (var i = 0; i < Repeats; i++)
        {
            var source = CancelationSource.New(Limit, hostToken);
            canceled |= source.Token.ToCancellationToken().IsCancellationRequested;
            source.Dispose();
        }
        return canceled;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public bool ProtoTokenOnly()
    {
        var canceled = false;
        for (var i = 0; i < Repeats; i++)
        {
            var source = CancelationSource.New(Limit, _protoHostToken);
            canceled |= source.Token.IsCancelationRequested;
            source.Dispose();
        }
        return canceled;
    }
}

/// <summary>
/// ProtoPromise item 3: the RabbitMQ publisher's slow path, two nested async layers per message. The publisher's
/// <c>SendAsync</c> awaits the channel's <c>SendAsync</c>, which awaits the send lock and then the confirm waiter
/// (<c>RabbitMqOutboxPublisher.SendAsync</c>, <c>RabbitMqConfirmedChannel.SendAsync</c>). The publisher returns
/// <c>ValueTask&lt;OutboxPublishResult&gt;</c> through the public <c>IOutboxPublisher</c>, so a promise-based publisher
/// converts once per message at that boundary. 16 publishes are in flight, as the dispatcher's window keeps them.
/// </summary>
/// <remarks>
/// <see cref="LockPending"/> true makes every message wait for the send lock too (a contended channel: 16 publishes over the
/// default 4 channels), so each inner layer suspends twice.
/// </remarks>
public class P03_PublisherLayers : MicroBenchmark
{
    private const int InFlight = 16;
    private readonly DeliverySource[] _locks = [.. Enumerable.Range(0, InFlight).Select(_ => new DeliverySource())];
    private readonly DeliverySource[] _confirms = [.. Enumerable.Range(0, InFlight).Select(_ => new DeliverySource())];
    private readonly ValueTask<OutboxPublishResult>[] _pending = new ValueTask<OutboxPublishResult>[InFlight];
    private readonly int[] _results = new int[Rows];

    [Params(false, true)]
    public bool LockPending { get; set; }

    [GlobalSetup(Target = nameof(PromiseFlowingContext))]
    public void SetupFlowingContext() => ProtoPromiseBench.FlowExecutionContext();

    [GlobalCleanup]
    public void Cleanup() => ProtoPromiseBench.RequireAll(_results, 1, nameof(P03_PublisherLayers));

    [Benchmark(Baseline = true, OperationsPerInvoke = Rows)]
    public async Task<int> Control()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = PooledPublisher(i);
            await Settle(batch);
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> ControlAgain()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = PooledPublisher(i);
            await Settle(batch);
        }
        return _results[^1];
    }

    /// <summary>Both layers are promises; the publisher hands its promise out as the interface's ValueTask.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> PromiseLayers()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = PromisePublisher(i).AsValueTask();
            await Settle(batch);
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> PromiseFlowingContext()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = PromisePublisher(i).AsValueTask();
            await Settle(batch);
        }
        return _results[^1];
    }

    /// <summary>Only the internal channel layer is a promise; the publisher stays a pooled ValueTask and awaits it.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> PromiseInnerLayer()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _pending[i] = MixedPublisher(i);
            await Settle(batch);
        }
        return _results[^1];
    }

    // Completes the lock waits (when pending), then the confirms, then reads each publish once, as the dispatcher does.
    private async ValueTask Settle(int batch)
    {
        if (LockPending)
        {
            for (var i = 0; i < InFlight; i++) _locks[i].Complete();
        }
        for (var i = 0; i < InFlight; i++) _confirms[i].Complete();
        for (var i = 0; i < InFlight; i++) _results[batch + i] = ProtoPromiseBench.Classify(await _pending[i]);
    }

    private ValueTask<OutboxPublishResult> LockAsync(int i)
    {
        if (!LockPending) return new ValueTask<OutboxPublishResult>(OutboxPublishResult.Published);
        return _locks[i].WaitAsync();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> PooledPublisher(int i)
    {
        try
        {
            await PooledChannel(i);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) { return OutboxPublishResult.Failed(ex.Message); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PooledChannel(int i)
    {
        await LockAsync(i);
        await _confirms[i].WaitAsync();
    }

    private async Promise<OutboxPublishResult> PromisePublisher(int i)
    {
        try
        {
            await PromiseChannel(i);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) { return OutboxPublishResult.Failed(ex.Message); }
    }

    private async Promise PromiseChannel(int i)
    {
        await LockAsync(i);
        await _confirms[i].WaitAsync();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxPublishResult> MixedPublisher(int i)
    {
        try
        {
            await PromiseChannel(i);
            return OutboxPublishResult.Published;
        }
        catch (Exception ex) { return OutboxPublishResult.Failed(ex.Message); }
    }
}

/// <summary>
/// ProtoPromise item 4: P01's per-message method when the broker's confirms arrive on another thread, as RabbitMQ's
/// reader thread, Kafka's delivery handler and NATS's acks do. A dedicated completer thread completes the waiters, so each
/// method resumes, finishes and returns its pooled state on that thread, while the dispatcher thread starts the next
/// batch and reads the results. The pooling builder's per-thread cache then sits on the wrong thread; ProtoPromise's
/// pool is shared.
/// </summary>
/// <remarks>
/// The handshake spins on both threads (no allocation, no kernel wait), so a case keeps two cores busy. It adds the same
/// latency to every arm; the ratio, not the absolute time, is the result. Needs at least two free cores.
/// </remarks>
public class P04_CrossThreadCompletion : MicroBenchmark
{
    private DeliverySource[] _sources = [];
    private ValueTask[] _tasks = [];
    private Task[] _bclTasks = [];
    private Promise[] _promises = [];
    private readonly int[] _results = new int[Rows];
    private Thread? _completer;
    private int _requested;
    private int _served;
    private volatile bool _stop;

    [Params(1, 16)]
    public int InFlight { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _sources = [.. Enumerable.Range(0, InFlight).Select(_ => new DeliverySource())];
        _tasks = new ValueTask[InFlight];
        _bclTasks = new Task[InFlight];
        _promises = new Promise[InFlight];
        // Reset, so a setup after a cleanup starts a working completer (the counter runner sets P04 up per turn).
        _stop = false;
        _requested = 0;
        _served = 0;
        _completer = new Thread(CompleteRequests) { IsBackground = true, Name = "P04 completer" };
        _completer.Start();
    }

    [GlobalSetup(Target = nameof(PromiseFlowingContext))]
    public void SetupFlowingContext()
    {
        Setup();
        ProtoPromiseBench.FlowExecutionContext();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        _completer?.Join();
        ProtoPromiseBench.RequireAll(_results, 1, nameof(P04_CrossThreadCompletion));
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Rows)]
    public int Control()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _tasks[i] = PooledAt(_sources[i], batch + i);
            AwaitCompleter();
            for (var i = 0; i < InFlight; i++) _tasks[i].GetAwaiter().GetResult();
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public int ControlAgain()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _tasks[i] = PooledAt(_sources[i], batch + i);
            AwaitCompleter();
            for (var i = 0; i < InFlight; i++) _tasks[i].GetAwaiter().GetResult();
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public int PlainTask()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _bclTasks[i] = TaskAt(_sources[i], batch + i);
            AwaitCompleter();
            for (var i = 0; i < InFlight; i++) _bclTasks[i].GetAwaiter().GetResult();
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public int AsyncPromise() => PromiseBatches();

    [Benchmark(OperationsPerInvoke = Rows)]
    public int PromiseFlowingContext() => PromiseBatches();

    [Benchmark(OperationsPerInvoke = Rows)]
    public int PromiseAsValueTask()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _tasks[i] = PromiseAt(_sources[i], batch + i).AsValueTask();
            AwaitCompleter();
            for (var i = 0; i < InFlight; i++) _tasks[i].GetAwaiter().GetResult();
        }
        return _results[^1];
    }

    private int PromiseBatches()
    {
        for (var batch = 0; batch < Rows; batch += InFlight)
        {
            for (var i = 0; i < InFlight; i++) _promises[i] = PromiseAt(_sources[i], batch + i);
            AwaitCompleter();
            // Completed: Forget only returns each promise to its pool, as an await of a completed promise does.
            for (var i = 0; i < InFlight; i++) _promises[i].Forget();
        }
        return _results[^1];
    }

    // Hands the batch to the completer and spins until it has completed every waiter. Completion runs each method's
    // continuation inline, so when the completer reports the batch, every method of it has finished.
    private void AwaitCompleter()
    {
        var request = _requested + 1;
        Volatile.Write(ref _requested, request);
        var spin = new SpinWait();
        while (Volatile.Read(ref _served) != request) spin.SpinOnce(sleep1Threshold: -1);
    }

    private void CompleteRequests()
    {
        var served = 0;
        var spin = new SpinWait();
        while (!_stop)
        {
            var request = Volatile.Read(ref _requested);
            if (request == served)
            {
                spin.SpinOnce(sleep1Threshold: -1);
                continue;
            }
            for (var i = 0; i < InFlight; i++) _sources[i].Complete();
            served = request;
            Volatile.Write(ref _served, served);
            spin.Reset();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PooledAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = ProtoPromiseBench.Classify(result);
    }

    private async Task TaskAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = ProtoPromiseBench.Classify(result);
    }

    private async Promise PromiseAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = ProtoPromiseBench.Classify(result);
    }
}

/// <summary>
/// ProtoPromise item 5: one inbox delivery. The consumer (<c>InboxConsumer&lt;T&gt;.Consume</c>, a <c>Task</c> because
/// MassTransit calls it) awaits <c>IInboxRepository.BeginProcessingAsync</c>, runs the handler and awaits
/// <c>IInboxProcessingSession.CommitAsync</c>. Both are public <c>ValueTask</c> members whose Npgsql implementations pool
/// their state machines, and each waits on the database. <see cref="Deliveries"/> are in flight at once (a consumer's
/// prefetch).
/// </summary>
/// <remarks>
/// The consumer's own <c>Task</c> is the same in every arm, as MassTransit fixes it. A promise-based repository hands its
/// promises out through <c>AsValueTask()</c>, because the interfaces are public.
/// </remarks>
public class P05_InboxDelivery : MicroBenchmark
{
    private DeliverySource[] _begins = [];
    private DeliverySource[] _commits = [];
    private Task[] _consumers = [];
    private readonly int[] _results = new int[Rows];
    private readonly object _session = new();

    [Params(1, 16)]
    public int Deliveries { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _begins = [.. Enumerable.Range(0, Deliveries).Select(_ => new DeliverySource())];
        _commits = [.. Enumerable.Range(0, Deliveries).Select(_ => new DeliverySource())];
        _consumers = new Task[Deliveries];
    }

    [GlobalSetup(Target = nameof(PromiseFlowingContext))]
    public void SetupFlowingContext()
    {
        Setup();
        ProtoPromiseBench.FlowExecutionContext();
    }

    [GlobalCleanup]
    public void Cleanup() => ProtoPromiseBench.RequireAll(_results, 1, nameof(P05_InboxDelivery));

    [Benchmark(Baseline = true, OperationsPerInvoke = Rows)]
    public async Task<int> Control()
    {
        for (var batch = 0; batch < Rows; batch += Deliveries)
        {
            for (var i = 0; i < Deliveries; i++) _consumers[i] = Consume(i, batch + i, promises: false);
            await Settle();
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> ControlAgain()
    {
        for (var batch = 0; batch < Rows; batch += Deliveries)
        {
            for (var i = 0; i < Deliveries; i++) _consumers[i] = Consume(i, batch + i, promises: false);
            await Settle();
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> PromiseAsValueTask()
    {
        for (var batch = 0; batch < Rows; batch += Deliveries)
        {
            for (var i = 0; i < Deliveries; i++) _consumers[i] = Consume(i, batch + i, promises: true);
            await Settle();
        }
        return _results[^1];
    }

    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task<int> PromiseFlowingContext()
    {
        for (var batch = 0; batch < Rows; batch += Deliveries)
        {
            for (var i = 0; i < Deliveries; i++) _consumers[i] = Consume(i, batch + i, promises: true);
            await Settle();
        }
        return _results[^1];
    }

    // The database answers the inserts, then the commits; then every consumer has finished.
    private async Task Settle()
    {
        for (var i = 0; i < Deliveries; i++) _begins[i].Complete();
        for (var i = 0; i < Deliveries; i++) _commits[i].Complete();
        for (var i = 0; i < Deliveries; i++) await _consumers[i];
    }

    private async Task Consume(int slot, int index, bool promises)
    {
        var session = promises ? await PromiseBegin(slot).AsValueTask() : await PooledBegin(slot);
        if (session is null)
        {
            _results[index] = 2;
            return;
        }
        _results[index] = 1; // the handler
        if (promises) await PromiseCommit(slot).AsValueTask();
        else await PooledCommit(slot);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<object?> PooledBegin(int slot) =>
        (await _begins[slot].WaitAsync()).Status == OutboxPublishStatus.Published ? _session : null;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PooledCommit(int slot) => await _commits[slot].WaitAsync();

    private async Promise<object?> PromiseBegin(int slot) =>
        (await _begins[slot].WaitAsync()).Status == OutboxPublishStatus.Published ? _session : null;

    private async Promise PromiseCommit(int slot) => await _commits[slot].WaitAsync();
}

/// <summary>
/// ProtoPromise item 6: the RabbitMQ channel's send lock (<c>RabbitMqConfirmedChannel</c> uses DotNext's
/// <c>AsyncExclusiveLock</c>) against ProtoPromise's <c>AsyncLock</c> and <see cref="SemaphoreSlim"/>. <see cref="Waiters"/>
/// 0 is the usual case, an uncontended acquire and release; 15 queues fifteen publishes behind a holder, as sixteen in
/// flight on one channel do, and hands the lock down the queue.
/// </summary>
public class P06_SendLock : MicroBenchmark
{
    private const int Handoffs = 16;
    private readonly AsyncExclusiveLock _dotNext = new();
    private readonly ProtoAsyncLock _proto = new();
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly ValueTask[] _dotNextWaits = new ValueTask[Handoffs];
    private readonly Promise<ProtoAsyncLock.Key>[] _protoWaits = new Promise<ProtoAsyncLock.Key>[Handoffs];
    private readonly Task[] _semaphoreWaits = new Task[Handoffs];

    [Params(0, 15)]
    public int Waiters { get; set; }

    [GlobalCleanup]
    public void Cleanup()
    {
        _dotNext.Dispose();
        _semaphore.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public async Task<int> Control()
    {
        var acquired = 0;
        for (var r = 0; r < Repeats; r++)
        {
            for (var i = 0; i <= Waiters; i++) _dotNextWaits[i] = _dotNext.AcquireAsync(CancellationToken.None);
            for (var i = 0; i <= Waiters; i++)
            {
                await _dotNextWaits[i];
                acquired++;
                _dotNext.Release();
            }
        }
        return acquired;
    }

    /// <summary>The A/A arm: Control's code again, so the report can show what this host's spread is.</summary>
    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<int> ControlAgain()
    {
        var acquired = 0;
        for (var r = 0; r < Repeats; r++)
        {
            for (var i = 0; i <= Waiters; i++) _dotNextWaits[i] = _dotNext.AcquireAsync(CancellationToken.None);
            for (var i = 0; i <= Waiters; i++)
            {
                await _dotNextWaits[i];
                acquired++;
                _dotNext.Release();
            }
        }
        return acquired;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<int> ProtoPromiseAsyncLock()
    {
        var acquired = 0;
        for (var r = 0; r < Repeats; r++)
        {
            for (var i = 0; i <= Waiters; i++) _protoWaits[i] = _proto.LockAsync(continueOnCapturedContext: false);
            for (var i = 0; i <= Waiters; i++)
            {
                var key = await _protoWaits[i];
                acquired++;
                key.Dispose();
            }
        }
        return acquired;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<int> Semaphore()
    {
        var acquired = 0;
        for (var r = 0; r < Repeats; r++)
        {
            for (var i = 0; i <= Waiters; i++) _semaphoreWaits[i] = _semaphore.WaitAsync();
            for (var i = 0; i <= Waiters; i++)
            {
                await _semaphoreWaits[i];
                acquired++;
                _semaphore.Release();
            }
        }
        return acquired;
    }
}
