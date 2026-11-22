using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Proto.Promises;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// ProtoPromise evaluation 1 (docs/performance/protopromise-evaluation-2026-11-22.md): the dispatcher's per-message async
/// method (<c>PublishAtAsync</c>) on each async return type. A batch starts <see cref="InFlight"/> publishes from one
/// thread, the publisher's waiters complete them, and the batch reads each result once, as the dispatcher does.
/// </summary>
/// <remarks>
/// <para>
/// Control is the library today: <c>async ValueTask</c> with <see cref="PoolingAsyncValueTaskMethodBuilder"/>. Its pool
/// keeps one box per thread and one per core, so 16 suspended at once from one thread miss it (experiments e15:
/// about 86 B per message). ProtoPromise pools in one unbounded stack per type behind a spin lock, so it should not miss.
/// </para>
/// <para>
/// <c>AsyncPromise</c> is the internal-only use (an <c>async Promise</c> awaiting the publisher's <c>ValueTask</c>).
/// <c>PromiseAsValueTask</c> is the public-API use of docs/Guides/async-interoperability.md: the same method handed out as a
/// <c>ValueTask</c> through <c>AsValueTask()</c>, which takes a second pooled source when the promise is still pending.
/// <c>PromiseFlowingContext</c> turns on <c>Proto.Promises.Promise.Config.AsyncFlowExecutionContextEnabled</c>, which the library would
/// need: the dispatcher's batch span lives in <c>Activity.Current</c>, an AsyncLocal, and does not flow without it.
/// </para>
/// <para>
/// <see cref="Pending"/> false completes each waiter before the publish starts (a broker that confirms synchronously, or a
/// buffered Kafka produce), so no method suspends.
/// </para>
/// </remarks>
public class P01_PublishStateMachine : MicroBenchmark
{
    private DeliverySource[] _sources = [];
    private ValueTask[] _tasks = [];
    private Task[] _bclTasks = [];
    private Promise[] _promises = [];
    private readonly int[] _results = new int[Rows];

    [Params(1, 16)]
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

    // The switch is process-wide and one-way (setting it back to false throws), so only this arm's process turns it on.
    // An --inProcess run leaves it on for every case after this one.
    [GlobalSetup(Target = nameof(PromiseFlowingContext))]
    public void SetupFlowingContext()
    {
        Setup();
        Proto.Promises.Promise.Config.AsyncFlowExecutionContextEnabled = true;
    }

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
        _results[index] = Classify(result);
    }

    private async ValueTask DefaultAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = Classify(result);
    }

    private async Task TaskAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = Classify(result);
    }

    private async Promise PromiseAt(DeliverySource source, int index)
    {
        OutboxPublishResult result;
        try { result = await source.WaitAsync(); }
        catch (Exception) { _results[index] = -1; return; }
        _results[index] = Classify(result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Classify(in OutboxPublishResult result) => result.Status == OutboxPublishStatus.Published ? 1 : 2;
}

/// <summary>
/// ProtoPromise evaluation 2: one phase deadline of a batch (read, publish or save). Control is the library's reused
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

    [Benchmark(OperationsPerInvoke = Repeats)]
    public bool CancelationSourceToBcl()
    {
        var canceled = false;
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
