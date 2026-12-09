using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BenchmarkDotNet.Attributes;
using Princz.Outbox.Threading;
using Proto.Promises;
using ProtoAutoResetEvent = Proto.Promises.Threading.AsyncAutoResetEvent;

namespace Princz.Outbox.Benchmark.Micro;

// The ProtoPromise adoption candidates of 2026-12-09 (docs/performance/protopromise-adoption-candidates-2026-12-09.md):
// the ProtoPromise internals copied into Princz.Outbox/Threading, each against the code it replaces or could replace and
// against ProtoPromise's original through the package. Allocation is the deciding metric and is reliable on any host; time
// needs the quiet Linux host (docs/performance/protopromise-benchmarks-guide.md).

/// <summary>
/// Adoption item 8: the worker's wait for a wake, the shape of <see cref="OutboxNotifier"/>. One operation is one wake: a
/// wait with the host's stopping token (cancelable, as production passes it), a producer's signal, and the resume.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Mode"/> <c>Remote</c> is an idle worker woken by a commit: the wait suspends, a thread-pool item signals it,
/// and the worker resumes on the thread pool. The signal is queued after the wait is started, so it can now and then land
/// before the await and save that arm a hop; every arm has the same race. <c>Pending</c> is a worker that finds a wake
/// already signaled: the signal comes first and the wait completes at once.
/// </para>
/// <para>
/// <c>Control</c> is the notifier before 2026-12-09: a bounded <see cref="Channel{T}"/> of one behind a pending flag, read
/// by a pooled async method. <c>WakeEvent</c> is the shipped <see cref="OutboxNotifier"/> over
/// <see cref="AsyncWakeEvent"/>. <c>ProtoPromiseEvent</c> is ProtoPromise's <c>AsyncAutoResetEvent.TryWaitAsync</c> with
/// a cancelable <c>CancelationToken</c>, as the package ships it: its continuation runs synchronously inside <c>Set</c> on
/// the signaling thread and the execution context does not flow, so it does less than the other two arms by design.
/// </para>
/// </remarks>
public class P08_WakeEvent : MicroBenchmark
{
    /// <summary>The notifier before 2026-12-09, copied from Princz.Outbox/Outbox/BackgroundService/OutboxNotifier.cs.</summary>
    private sealed class ChannelNotifier
    {
        private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });
        private int _pending;

        public void SignalNewMessages()
        {
            if (Volatile.Read(ref _pending) != 0 || Interlocked.Exchange(ref _pending, 1) != 0) return;
            _channel.Writer.TryWrite(0);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        [RuntimeAsyncMethodGeneration(false)]
        public async ValueTask WaitAsync(CancellationToken ct)
        {
            await _channel.Reader.ReadAsync(ct);
            Interlocked.Exchange(ref _pending, 0);
        }
    }

    /// <summary>A producer's signal as a reusable thread-pool item, so queuing it allocates nothing.</summary>
    private sealed class Signaler(Action signal) : IThreadPoolWorkItem
    {
        public void Execute() => signal();
    }

    public enum WakeMode
    {
        Remote,
        Pending,
    }

    private readonly ChannelNotifier _channel = new();
    private readonly OutboxNotifier _wake = new();
    private readonly ProtoAutoResetEvent _proto = new();
    private readonly CancellationTokenSource _stopping = new();
    private CancelationSource _protoStopping;
    private Signaler _signalChannel = null!, _signalWake = null!, _signalProto = null!;

    [Params(WakeMode.Remote, WakeMode.Pending)]
    public WakeMode Mode { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _protoStopping = CancelationSource.New();
        _signalChannel = new Signaler(_channel.SignalNewMessages);
        _signalWake = new Signaler(_wake.SignalNewMessages);
        _signalProto = new Signaler(_proto.Set);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stopping.Dispose();
        _protoStopping.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Repeats)]
    public Task<int> Control() => RunChannel();

    /// <summary>The A/A arm: Control's code again, so the report can show what this host's spread is.</summary>
    [Benchmark(OperationsPerInvoke = Repeats)]
    public Task<int> ControlAgain() => RunChannel();

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<int> WakeEvent()
    {
        var token = _stopping.Token;
        for (var r = 0; r < Repeats; r++)
        {
            if (Mode == WakeMode.Remote)
            {
                var waiting = _wake.WaitAsync(token);
                ThreadPool.UnsafeQueueUserWorkItem(_signalWake, preferLocal: false);
                await waiting;
            }
            else
            {
                _wake.SignalNewMessages();
                await _wake.WaitAsync(token);
            }
        }
        return Repeats;
    }

    [Benchmark(OperationsPerInvoke = Repeats)]
    public async Task<int> ProtoPromiseEvent()
    {
        var token = _protoStopping.Token;
        var woken = 0;
        for (var r = 0; r < Repeats; r++)
        {
            if (Mode == WakeMode.Remote)
            {
                var waiting = _proto.TryWaitAsync(token, continueOnCapturedContext: false);
                ThreadPool.UnsafeQueueUserWorkItem(_signalProto, preferLocal: false);
                if (await waiting) woken++;
            }
            else
            {
                _proto.Set();
                if (await _proto.TryWaitAsync(token, continueOnCapturedContext: false)) woken++;
            }
        }
        return woken;
    }

    private async Task<int> RunChannel()
    {
        var token = _stopping.Token;
        for (var r = 0; r < Repeats; r++)
        {
            if (Mode == WakeMode.Remote)
            {
                var waiting = _channel.WaitAsync(token);
                ThreadPool.UnsafeQueueUserWorkItem(_signalChannel, preferLocal: false);
                await waiting;
            }
            else
            {
                _channel.SignalNewMessages();
                await _channel.WaitAsync(token);
            }
        }
        return Repeats;
    }
}

/// <summary>
/// Adoption item 9: a rent and a return on a pool of reusable objects, the operation behind every pooled waiter and box.
/// One operation is one rent and one return on each of <see cref="Threads"/> threads, which run together on one shared pool.
/// </summary>
/// <remarks>
/// <para>
/// <c>Control</c> is <see cref="BoxPool{TBox}"/>, the shared-pool builder's pool (a <see cref="Lock"/> and an array, with
/// counters), whose remarks name a lock-free upgrade if contention shows. <c>LockStack</c> is the waiter pool of the Kafka,
/// Dekaf and RabbitMQ 0.9.1 publishers: a <see cref="Lock"/> around a <see cref="Stack{T}"/>. <c>LinkedPool</c> is
/// <see cref="LinkedPool{T}"/>, adapted from ProtoPromise's <c>ValueLinkedStackSafe</c>: a spin lock and links in the items.
/// ProtoPromise's own pool is internal to the package and is measured only inside its promises (P01, P06).
/// </para>
/// <para>
/// No arm allocates once warm; the item is time under contention, which only the quiet Linux host can judge. Threads above
/// one are long-lived workers released by a <see cref="Barrier"/>, as in <see cref="N27_SignalDuringRelayedDrain"/>, and
/// need Threads + 1 cores to be judged (micro.py's CONTENDED rule). The pool is unwired: nothing in the library uses
/// <see cref="LinkedPool{T}"/> except <see cref="AsyncWakeEvent"/>'s per-event waiter pool.
/// </para>
/// <para>
/// Threads are 1, 2, 4 and 8. The LinkedPool decision rule (docs/performance/linkedpool-decision-brief-2026-12-09.md)
/// reads Threads=1 and Threads=4 and up; 2 and 8 show how the contention scales. A case runs on any machine: with more threads than cores the
/// <see cref="Barrier"/> spins and then blocks, so the case only takes longer and measures the scheduler (and, for
/// <c>LinkedPool</c>, a spin lock whose holder was preempted). micro.py reports such a case as oversubscribed and does not
/// judge it: 8 threads need a runner with at least 9 cores (physical where BenchmarkDotNet records them), 4 threads 5.
/// </para>
/// </remarks>
public class P09_IntrusivePool : MicroBenchmark
{
    private const int Capacity = 256;

    private sealed class Item : LinkedPoolNode<Item>
    {
        public int Uses;
    }

    private readonly BoxPool<Item> _boxPool = new("P09_IntrusivePool");
    private readonly Lock _stackGate = new();
    private readonly Stack<Item> _stack = new();
    private readonly LinkedPool<Item> _linked = new(Capacity);
    private Action _run = static () => { };
    private Barrier? _barrier;
    private Thread[] _workers = [];
    private volatile bool _stop;

    [Params(1, 2, 4, 8)]
    public int Threads { get; set; }

    [GlobalSetup(Targets = [nameof(Control), nameof(ControlAgain)])]
    public void SetupControl() => Start(RunBoxPool);

    [GlobalSetup(Target = nameof(LockStack))]
    public void SetupLockStack() => Start(RunLockStack);

    [GlobalSetup(Target = nameof(LinkedPool))]
    public void SetupLinkedPool() => Start(RunLinkedPool);

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_barrier is null) return;
        _stop = true;
        _barrier.SignalAndWait();
        foreach (var worker in _workers) worker.Join();
        _barrier.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Rows)]
    public int Control() => Run();

    /// <summary>The A/A arm: Control's code again, so the report can show what this host's spread is.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int ControlAgain() => Run();

    [Benchmark(OperationsPerInvoke = Rows)]
    public int LockStack() => Run();

    [Benchmark(OperationsPerInvoke = Rows)]
    public int LinkedPool() => Run();

    private void Start(Action run)
    {
        _run = run;
        // Warm: one item per thread in each pool, so a measured rent never allocates.
        for (var i = 0; i < Threads; i++)
        {
            _boxPool.Return(new Item());
            lock (_stackGate) _stack.Push(new Item());
            _linked.Return(new Item());
        }
        if (Threads == 1) return;
        _barrier = new Barrier(Threads);
        _workers = new Thread[Threads - 1];
        for (var i = 0; i < _workers.Length; i++)
        {
            _workers[i] = new Thread(Worker) { IsBackground = true };
            _workers[i].Start();
        }
    }

    private void Worker()
    {
        while (true)
        {
            _barrier!.SignalAndWait();
            if (_stop) return;
            _run();
            _barrier.SignalAndWait();
        }
    }

    private int Run()
    {
        if (_barrier is null)
        {
            _run();
            return Rows;
        }
        _barrier.SignalAndWait();
        _run();
        _barrier.SignalAndWait();
        return Rows * Threads;
    }

    private void RunBoxPool()
    {
        for (var i = 0; i < Rows; i++)
        {
            var item = _boxPool.TryRent() ?? new Item();
            item.Uses++;
            _boxPool.Return(item);
        }
    }

    private void RunLockStack()
    {
        for (var i = 0; i < Rows; i++)
        {
            Item? item;
            lock (_stackGate) _stack.TryPop(out item);
            item ??= new Item();
            item.Uses++;
            lock (_stackGate) _stack.Push(item);
        }
    }

    private void RunLinkedPool()
    {
        for (var i = 0; i < Rows; i++)
        {
            var item = _linked.TryRent() ?? new Item();
            item.Uses++;
            _linked.Return(item);
        }
    }
}
