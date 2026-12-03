using BenchmarkDotNet.Attributes;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 27 (measurement plan B10): what <see cref="OutboxNotifier.SignalNewMessages"/> costs the producers while a
/// relayed drain is attached and busy. <see cref="OutboxWakeRelay"/> reads the notifier again as soon as it has handed a wake
/// on, so during a drain the notifier's pending flag is cleared after each wake and a later signal takes the flag and writes
/// to the channel again; before the relay the flag stayed set for the whole drain and every later signal only read it.
/// <c>Control</c> is that: a notifier signaled once in setup and never read, so its flag stays set. <c>Relayed</c> is the
/// same notifier with a running relay attached to a sink that takes each wake at once (a drain that is never full).
/// <c>ControlAgain</c> is the A/A arm. One operation is <see cref="MicroBenchmark.Rows"/> signals on each of
/// <see cref="Threads"/> threads that signal together.
/// </summary>
/// <remarks>
/// Threads above one are long-lived workers released by a <see cref="Barrier"/>, as in <see cref="N25_Amqp10SendGate"/>, so an
/// invocation measures the signals and not thread start-up; the barrier costs the same in every arm. The relay's own loop
/// runs on the thread pool and is part of <c>Relayed</c>'s cost: it takes a core while the producers signal, and what it
/// allocates per wake counts in the arm's allocation. A real producer signals once per commit, not back to back, so the
/// difference here is an upper bound per signal. The decision rule is B10's: <c>Relayed</c> slower than <c>Control</c> by at
/// least 3% at 4 or 16 threads in 9 of 10 rounds, or allocating, moves the relay's re-arm point. Threads=16 needs 17 cores to
/// be judged (micro.py's CONTENDED rule).
/// </remarks>
public class N27_SignalDuringRelayedDrain : MicroBenchmark
{
    /// <summary>A drain that takes every wake at once. Called under the relay's lock.</summary>
    private sealed class TakeAtOnce : IOutboxWakeSink
    {
        public long Wakes;
        public void OnWake() => Wakes++;
    }

    private readonly OutboxNotifier _notifier = new();
    private readonly TakeAtOnce _sink = new();
    private readonly CancellationTokenSource _relayStop = new();
    private Task _relayRun = Task.CompletedTask;
    private Barrier? _barrier;
    private Thread[] _workers = [];
    private volatile bool _stop;
    private int _signaled;

    [Params(1, 4, 16)]
    public int Threads { get; set; }

    [GlobalSetup(Targets = [nameof(Control), nameof(ControlAgain)])]
    public void SetupControl()
    {
        // One wake written and never read: the flag stays set, as it did for a whole drain before the relay.
        _notifier.SignalNewMessages();
        StartWorkers();
    }

    [GlobalSetup(Target = nameof(Relayed))]
    public void SetupRelayed()
    {
        var relay = new OutboxWakeRelay(_notifier);
        relay.Attach(_sink);
        _relayRun = relay.RunAsync(_relayStop.Token);
        StartWorkers();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_barrier is not null)
        {
            _stop = true;
            _barrier.SignalAndWait();
            foreach (var worker in _workers) worker.Join();
            _barrier.Dispose();
        }
        _relayStop.Cancel();
        // RunAsync ends on the cancellation and keeps it for the worker's wait; it does not throw here.
        _relayRun.GetAwaiter().GetResult();
        _relayStop.Dispose();
    }

    [Benchmark(Baseline = true)]
    public int Control() => Run();

    [Benchmark]
    public int Relayed() => Run();

    [Benchmark]
    public int ControlAgain() => Run();

    private void StartWorkers()
    {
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
            Interlocked.Add(ref _signaled, Signal());
            _barrier.SignalAndWait();
        }
    }

    private int Run()
    {
        if (_barrier is null) return Signal();
        _barrier.SignalAndWait();
        var signals = Signal();
        _barrier.SignalAndWait();
        return signals + _signaled;
    }

    private int Signal()
    {
        for (var i = 0; i < Rows; i++) _notifier.SignalNewMessages();
        return Rows;
    }
}
