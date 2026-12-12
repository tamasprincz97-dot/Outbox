using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using DotNextAutoResetEvent = DotNext.Threading.AsyncAutoResetEvent;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 30, the three-arm notifier comparison of the independent review of 2026-12-09 (section "ProtoPromise and other
/// async source candidates"): the worker's wait for a wake with the host's cancelable stopping token, on three notifiers
/// with the same contract (cancelable wait, signals before a wait coalesce into one wake, continuations never inline in the
/// signal, a pre-canceled wait leaves a pending signal). One operation is one wake on one lane, so B/op is bytes per wake.
/// </summary>
/// <remarks>
/// <para>
/// <c>Control</c> is the notifier before 2026-12-09, copied from ab913e8 (a bounded <see cref="Channel{T}"/> of one behind
/// a pending flag, read by a pooled async method); <c>ControlAgain</c> is the same code, the A/A arm. <c>DotNext</c> is
/// DotNext.Threading 6.12.1's <see cref="DotNextAutoResetEvent"/>, the package this project already references (checked
/// on the cloud VM: its continuations run on the thread pool, a pre-canceled wait leaves the signal set, and a suspended
/// cancelable wait allocates nothing on the waiting thread). <c>WakeEvent</c> is the shipped <see cref="OutboxNotifier"/>
/// over <c>AsyncWakeEvent</c> (P08). The arms differ in one point the worker does not use: the channel and the event keep a
/// signal between the hand-off and the resume taken, DotNext's event resets at the hand-off.
/// </para>
/// <para>
/// <see cref="Mode"/> <c>Pending</c> is a worker that finds a wake already signaled: the lane signals, then waits, and the
/// wait completes at once. <c>Suspended</c> is an idle worker woken by a commit, with exactly one real suspension per wake:
/// the lane starts the wait (which must not have completed), then awaits it through an awaiter that queues the producer's
/// signal to the thread pool only after the wait's continuation is registered. So the signal always finds a parked waiter
/// and the resume is always a thread-pool hop, unlike P08's <c>Remote</c> mode, where the signal can land before the await.
/// </para>
/// <para>
/// <see cref="Lanes"/> 1 and 4: each lane has its own notifier, as each of the dispatcher's lanes is woken on its own, and
/// the lanes run together on the thread pool. A lane is a long-lived loop released per invocation by a reusable gate and
/// counted back by a <see cref="CountdownEvent"/>, so the harness allocates nothing per invocation and B/op is the arm's
/// own bytes per wake. One invocation is <see cref="Wakes"/> wakes, shared by the lanes. The decision rule is micro.py's for an applied item: <c>WakeEvent</c> against <c>Control</c>,
/// ahead in 9 of 10 rounds by at least the host class's threshold (3% dedicated) and wider than the A/A arm, or level
/// in time and allocating less: keep; behind, or allocating more: revert. <c>DotNext</c> is the external control and is
/// reported, not recommended (INFORMATIONAL_ARMS). Time needs the quiet host; allocation is a result on any host.
/// </para>
/// </remarks>
public class N30_NotifierArms : MicroBenchmark
{
    /// <summary>
    /// Wakes per invocation. The release of the lanes and the wait for them cost a few microseconds per invocation, the
    /// same in every arm; at 4096 wakes that is a small share even of the Pending mode's tens of nanoseconds per wake.
    /// </summary>
    private const int Wakes = 4 * Rows;

    /// <summary>The notifier before 2026-12-09, Princz.Outbox/Outbox/BackgroundService/OutboxNotifier.cs at ab913e8.</summary>
    private sealed class ChannelNotifier : IOutboxNotifier
    {
        private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });

        // 1 from the signal that writes the wake until the reader takes it: later signals skip the channel's lock.
        private int _pending;

        public void SignalNewMessages()
        {
            if (Volatile.Read(ref _pending) != 0 || Interlocked.Exchange(ref _pending, 1) != 0) return;
            _channel.Writer.TryWrite(0);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
        public async ValueTask WaitAsync(CancellationToken ct)
        {
            await _channel.Reader.ReadAsync(ct);
            // After the read and before the caller reads the store (a full fence).
            Interlocked.Exchange(ref _pending, 0);
        }
    }

    /// <summary>DotNext.Threading's auto-reset event as a notifier: <c>Set</c> on an event already set does nothing.</summary>
    private sealed class DotNextNotifier : IOutboxNotifier
    {
        private readonly DotNextAutoResetEvent _event = new(initialState: false);

        public void SignalNewMessages() => _event.Set();

        public ValueTask WaitAsync(CancellationToken ct) => _event.WaitAsync(ct);
    }

    /// <summary>A producer's signal as a reusable thread-pool item, so queuing it allocates nothing.</summary>
    private sealed class Signaler(IOutboxNotifier notifier) : IThreadPoolWorkItem
    {
        public void Execute() => notifier.SignalNewMessages();
    }

    /// <summary>
    /// Awaits <see cref="Park"/>'s pending task and queues the producer's signal only after that, when <see cref="Park"/>
    /// has registered its continuation on the notifier's wait: the signal always finds a parked waiter.
    /// </summary>
    /// <remarks>
    /// The notifier's wait is awaited inside <see cref="Park"/>, by the builder, which hands the notifier its state machine
    /// box: the notifier then queues the box itself, without allocating. Awaiting the notifier's task through this awaiter
    /// instead would hand it an <see cref="Action"/>, and queuing that allocates a 32 B work item per wake in every arm.
    /// <see cref="Park"/>'s pooled box completes its awaiter inline, so this awaiter adds no hop and no allocation.
    /// </remarks>
    private readonly struct ParkThenSignal(ValueTask waiting, Signaler signaler) : ICriticalNotifyCompletion
    {
        public ParkThenSignal GetAwaiter() => this;

        public bool IsCompleted => false;

        public void GetResult() => waiting.GetAwaiter().GetResult();

        public void OnCompleted(Action continuation) => throw new NotSupportedException();

        public void UnsafeOnCompleted(Action continuation)
        {
            waiting.GetAwaiter().UnsafeOnCompleted(continuation);
            ThreadPool.UnsafeQueueUserWorkItem(signaler, preferLocal: false);
        }
    }

    /// <summary>The lane's await of the notifier's wait, the way the worker awaits it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(false)]
    private static async ValueTask Park(ValueTask waiting) => await waiting;

    /// <summary>Releases a lane once per invocation: a reusable value-task source whose continuation runs on the pool.</summary>
    private sealed class Gate : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };

        public ValueTask Wait() => new(this, _core.Version);

        public void Open() => _core.SetResult(true);

        public void GetResult(short token)
        {
            _core.GetResult(token);
            _core.Reset();
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class Lane(IOutboxNotifier notifier)
    {
        public readonly IOutboxNotifier Notifier = notifier;
        public readonly Signaler Signaler = new(notifier);
        public readonly Gate Gate = new();
        public Task Loop = Task.CompletedTask;
    }

    public enum WakeMode
    {
        Pending,
        Suspended,
    }

    private readonly CancellationTokenSource _stopping = new();
    private readonly CountdownEvent _done = new(1);
    private Lane[] _lanes = [];
    private volatile bool _stop;
    private volatile Exception? _failure;

    [Params(1, 4)]
    public int Lanes { get; set; }

    [Params(WakeMode.Pending, WakeMode.Suspended)]
    public WakeMode Mode { get; set; }

    [GlobalSetup(Targets = [nameof(Control), nameof(ControlAgain)])]
    public void SetupChannel() => Start(() => new ChannelNotifier());

    [GlobalSetup(Target = nameof(DotNext))]
    public void SetupDotNext() => Start(() => new DotNextNotifier());

    [GlobalSetup(Target = nameof(WakeEvent))]
    public void SetupWakeEvent() => Start(() => new OutboxNotifier());

    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        foreach (var lane in _lanes) lane.Gate.Open();
        Task.WaitAll(_lanes.Select(l => l.Loop).ToArray(), TimeSpan.FromSeconds(30));
        _stopping.Dispose();
        _done.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Wakes)]
    public int Control() => Run();

    /// <summary>The A/A arm: Control's code again, so the report can show what this host's spread is.</summary>
    [Benchmark(OperationsPerInvoke = Wakes)]
    public int ControlAgain() => Run();

    [Benchmark(OperationsPerInvoke = Wakes)]
    public int DotNext() => Run();

    [Benchmark(OperationsPerInvoke = Wakes)]
    public int WakeEvent() => Run();

    // OperationsPerInvoke cannot follow a parameter, so the lanes share the wakes of one invocation: one lane runs all of
    // them, four lanes a quarter each, and an operation is one wake in either case.
    private int WakesPerLane => Wakes / Lanes;

    private void Start(Func<IOutboxNotifier> create)
    {
        _lanes = new Lane[Lanes];
        for (var i = 0; i < _lanes.Length; i++)
        {
            var lane = _lanes[i] = new Lane(create());
            lane.Loop = Task.Run(() => LaneLoop(lane));
        }
    }

    private int Run()
    {
        _done.Reset(_lanes.Length);
        foreach (var lane in _lanes) lane.Gate.Open();
        if (!_done.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("a lane did not finish its wakes", _failure);
        if (_failure is not null) throw new InvalidOperationException("a lane failed", _failure);
        return WakesPerLane * _lanes.Length;
    }

    private async Task LaneLoop(Lane lane)
    {
        var token = _stopping.Token;
        var notifier = lane.Notifier;
        while (true)
        {
            await lane.Gate.Wait();
            if (_stop) return;
            try
            {
                var wakes = WakesPerLane;
                if (Mode == WakeMode.Pending)
                {
                    for (var r = 0; r < wakes; r++)
                    {
                        notifier.SignalNewMessages();
                        await notifier.WaitAsync(token);
                    }
                }
                else
                {
                    for (var r = 0; r < wakes; r++)
                    {
                        var waiting = notifier.WaitAsync(token);
                        if (waiting.IsCompleted) throw new InvalidOperationException("the wait completed before any signal");
                        var parked = Park(waiting);
                        if (parked.IsCompleted) throw new InvalidOperationException("the wait completed before any signal");
                        await new ParkThenSignal(parked, lane.Signaler);
                    }
                }
            }
            catch (Exception ex)
            {
                _failure = ex;
            }
            _done.Signal();
        }
    }
}
