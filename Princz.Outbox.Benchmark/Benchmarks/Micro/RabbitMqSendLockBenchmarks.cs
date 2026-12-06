using BenchmarkDotNet.Attributes;
using DotNext.Threading;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 26 (decision D1 of docs/performance/protopromise-results-2026-12-02.md): the lock the RabbitMQ
/// 0.9.1 publisher takes to keep every other send off a channel (<c>RabbitMqConfirmedChannel.SendAsync</c>, its
/// <c>TrySend</c> fast path and the send run of <c>RabbitMqOutboxPublisher</c>). <c>Control</c> is the DotNext
/// <see cref="AsyncExclusiveLock"/> the channel used until D1. <c>Semaphore</c> is <see cref="SemaphoreSlim"/> with a count of
/// one, which the channel uses since D1 (the transport no longer depends on DotNext.Threading). <c>Own</c> is option C,
/// <see cref="OwnSendLock"/>, a benchmark-only lock. <c>PooledFifo</c> measures <see cref="PooledFifoAsyncLock"/> under
/// the same cancellation token, contention and fast-path conditions. One operation is
/// <see cref="MicroBenchmark.Rows"/> acquire and release pairs spread over <see cref="Tasks"/> concurrent loops; every arm
/// passes a cancelable token to its async acquire, as the publisher does.
/// </summary>
/// <remarks>
/// <see cref="Hold"/> is what happens while the lock is held. <c>Sync</c> releases at once, so waiters are rare and the
/// uncontended path is measured. <c>Yield</c> awaits <see cref="Task.Yield"/> inside the lock, as a send does when the
/// sequence number or the socket write completes later, so the other loops queue and the contended path runs: it allocates
/// a waiter per wait in <see cref="SemaphoreSlim.WaitAsync(CancellationToken)"/> and reuses pooled waiters in
/// <see cref="OwnSendLock"/>. <c>Try</c> is the production fast path, <c>TrySend</c>: a try that never waits
/// (<see cref="AsyncExclusiveLock.TryAcquire()"/>, <c>SemaphoreSlim.Wait(0, CancellationToken.None)</c> as the channel calls
/// it, <see cref="OwnSendLock.TryAcquire"/>), then a release; only when the try fails does it take the async acquire, as
/// <c>TrySend</c> falls back to <c>SendAsync</c>. Nothing yields while the lock is held, so the loops run one after another
/// and every try succeeds at any <see cref="Tasks"/>: the case measures the uncontended try and release alone
/// (<c>Wait(0)</c> and <c>Release</c> take the semaphore's monitor, the other two arms one compare-exchange each). The loops,
/// <see cref="Task.WhenAll(Task[])"/> and the yield cost the same in every arm. The
/// real lock is taken once per send run, not per message, so a difference here is an upper bound per message. What decides
/// between <c>Semaphore</c> and <c>Own</c> is a Linux run of this class and of the publishers lane row
/// <c>RabbitMQ.Client-confirmed-raw-p16</c> (D1, option C); the shipped lock stays <see cref="SemaphoreSlim"/> until then.
/// </remarks>
public class N26_RabbitMqSendLock : MicroBenchmark
{
    public enum HoldMode { Sync, Yield, Try }

    private readonly AsyncExclusiveLock _dotNext = new();
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly OwnSendLock _own = new();
    private readonly PooledFifoAsyncLock _pooledFifo = new();
    private readonly CancellationTokenSource _cts = new();
    private Task[] _loops = [];

    [Params(1, 4, 8)]
    public int Tasks { get; set; }

    [Params(HoldMode.Sync, HoldMode.Yield, HoldMode.Try)]
    public HoldMode Hold { get; set; }

    [GlobalSetup]
    public void Setup() => _loops = new Task[Tasks];

    [GlobalCleanup]
    public void Cleanup()
    {
        _semaphore.Dispose();
        _dotNext.Dispose();
        _cts.Dispose();
    }

    [Benchmark(Baseline = true)]
    public Task Control() => Run(DotNextLoop);

    [Benchmark]
    public Task Semaphore() => Run(SemaphoreLoop);

    [Benchmark]
    public Task Own() => Run(OwnLoop);

    [Benchmark]
    public Task PooledFifo() => Run(PooledFifoLoop);

    private async Task PooledFifoLoop(int count)
    {
        var ct = _cts.Token;
        for (var i = 0; i < count; i++)
        {
            if (Hold != HoldMode.Try || !_pooledFifo.TryAcquire()) await _pooledFifo.AcquireAsync(ct);
            try { if (Hold == HoldMode.Yield) await Task.Yield(); }
            finally { _pooledFifo.Release(); }
        }
    }

    private Task Run(Func<int, Task> loop)
    {
        var each = Rows / Tasks;
        for (var i = 0; i < _loops.Length; i++) _loops[i] = loop(each);
        return Task.WhenAll(_loops);
    }

    private async Task DotNextLoop(int count)
    {
        var ct = _cts.Token;
        for (var i = 0; i < count; i++)
        {
            if (Hold != HoldMode.Try || !_dotNext.TryAcquire()) await _dotNext.AcquireAsync(ct);
            try { if (Hold == HoldMode.Yield) await Task.Yield(); }
            finally { _dotNext.Release(); }
        }
    }

    private async Task SemaphoreLoop(int count)
    {
        var ct = _cts.Token;
        for (var i = 0; i < count; i++)
        {
            if (Hold != HoldMode.Try || !_semaphore.Wait(0, CancellationToken.None)) await _semaphore.WaitAsync(ct);
            try { if (Hold == HoldMode.Yield) await Task.Yield(); }
            finally { _semaphore.Release(); }
        }
    }

    private async Task OwnLoop(int count)
    {
        var ct = _cts.Token;
        for (var i = 0; i < count; i++)
        {
            if (Hold != HoldMode.Try || !_own.TryAcquire()) await _own.AcquireAsync(ct);
            try { if (Hold == HoldMode.Yield) await Task.Yield(); }
            finally { _own.Release(); }
        }
    }
}
