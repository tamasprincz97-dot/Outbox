using BenchmarkDotNet.Attributes;
using DotNext.Threading;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 25: the AMQP 1.0 publisher takes a read lock of a DotNext <see cref="AsyncReaderWriterLock"/> around every send,
/// so a message republished alone can take the write lock. The arm is N17's protocol, which the RabbitMQ 0.9.1 publisher
/// ships (<c>TryEnter</c> and <c>Leave</c>): count the send in with an interlocked increment, read the gate flag, count it
/// out. One operation is <see cref="MicroBenchmark.Rows"/> sends on each of <see cref="Threads"/> threads that enter and
/// leave the gate together; no writer is ever waiting, the path every send takes.
/// </summary>
/// <remarks>
/// Threads above one are long-lived workers released by a <see cref="Barrier"/>, so each invocation measures the gate under
/// contention and not thread start-up; the two barrier phases cost the same in both arms. The send itself is left out: the
/// real one waits for a broker round trip, so the gain is the gate's tens of nanoseconds per message.
/// The Threads 4 and 8 rows include barrier and scheduler cost and are an upper bound on contention: every thread enters
/// and leaves back to back, while the real AMQP 1.0 path touches the lock about twice per broker round trip. On the
/// 2-vCPU <c>small</c> CI runner only the Threads 1 row shows the gate itself.
/// </remarks>
public class N25_Amqp10SendGate : MicroBenchmark
{
    private readonly AsyncReaderWriterLock _isolation = new();
    private readonly System.Threading.Lock _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private int _active, _gated;
    private bool _disposed;
    private TaskCompletionSource? _quiet;
    private Barrier? _barrier;
    private Thread[] _workers = [];
    private Func<int> _work = () => 0;
    private volatile bool _stop;
    private int _sink;

    [Params(1, 2, 4, 8)]
    public int Threads { get; set; }

    [GlobalSetup(Target = nameof(Control))]
    public void SetupControl() => Start(SendUnderReadLock);

    [GlobalSetup(Target = nameof(CountThenCheck))]
    public void SetupCountThenCheck() => Start(SendCounted);

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_barrier is null) return;
        _stop = true;
        _barrier.SignalAndWait();
        foreach (var worker in _workers) worker.Join();
        _barrier.Dispose();
    }

    [Benchmark(Baseline = true)]
    public int Control() => Run();

    [Benchmark]
    public int CountThenCheck() => Run();

    private void Start(Func<int> work)
    {
        _work = work;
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
            Interlocked.Add(ref _sink, _work());
            _barrier.SignalAndWait();
        }
    }

    private int Run()
    {
        if (_barrier is null) return _work();
        _barrier.SignalAndWait();
        var entered = _work();
        _barrier.SignalAndWait();
        return entered + _sink;
    }

    /// <summary>The AMQP 1.0 publisher's shared path: <c>EnterReadLockAsync(ct)</c>, the send, <c>Release()</c>.</summary>
    private int SendUnderReadLock()
    {
        var ct = _cts.Token;
        var entered = 0;
        for (var i = 0; i < Rows; i++)
        {
            if (_disposed) continue;
            var enter = _isolation.EnterReadLockAsync(ct);
            // With no writer the read lock completes synchronously; the wait is never taken.
            if (enter.IsCompletedSuccessfully) enter.GetAwaiter().GetResult();
            else enter.AsTask().GetAwaiter().GetResult();
            try
            {
                if (!_disposed) entered++;
            }
            finally { _isolation.Release(); }
        }
        return entered;
    }

    /// <summary>The RabbitMQ 0.9.1 publisher's <c>TryEnter</c> and <c>Leave</c>, with the gated branches it never takes here.</summary>
    private int SendCounted()
    {
        var entered = 0;
        for (var i = 0; i < Rows; i++)
        {
            // TryEnter reads no disposed flag before it counts in; the read inside stands in for the send's own check.
            Interlocked.Increment(ref _active);
            if (Volatile.Read(ref _gated) != 0)
            {
                Leave();
                continue;
            }
            try
            {
                if (!_disposed) entered++;
            }
            finally { Leave(); }
        }
        return entered;
    }

    private void Leave()
    {
        if (Interlocked.Decrement(ref _active) != 0 || Volatile.Read(ref _gated) == 0) return;
        lock (_gate)
        {
            if (Volatile.Read(ref _active) != 0) return;
            _quiet?.TrySetResult();
        }
    }
}
