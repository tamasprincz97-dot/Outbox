using BenchmarkDotNet.Attributes;
using DotNext.Threading;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 26 (plan item K3): the RabbitMQ 0.9.1 publisher keeps every other send off a channel with a DotNext
/// <see cref="AsyncExclusiveLock"/> (<c>RabbitMqConfirmedChannel.SendAsync</c> and the send run of
/// <c>RabbitMqOutboxPublisher</c>, both <c>AcquireAsync(ct)</c> then <c>Release()</c>). The arm is the framework's
/// <see cref="SemaphoreSlim"/> with a count of one, which would let the transport drop the DotNext.Threading package (together
/// with the AMQP 1.0 port of N25). One operation is <see cref="MicroBenchmark.Rows"/> acquire and release pairs spread over
/// <see cref="Tasks"/> concurrent loops; both arms pass a cancelable token, as the publisher does.
/// </summary>
/// <remarks>
/// <see cref="Hold"/> is what happens while the lock is held. <c>Sync</c> releases at once, so waiters are rare and the
/// uncontended path is measured. <c>Yield</c> awaits <see cref="Task.Yield"/> inside the lock, as a send does when the
/// sequence number or the socket write completes later, so the other loops queue and the contended (allocating) path of
/// <see cref="SemaphoreSlim.WaitAsync(CancellationToken)"/> runs. The loops, <see cref="Task.WhenAll(Task[])"/> and the yield
/// cost the same in both arms. The real lock is taken once per send run, not per message, so a difference here is an upper
/// bound per message.
/// </remarks>
public class N26_RabbitMqSendLock : MicroBenchmark
{
    public enum HoldMode { Sync, Yield }

    private readonly AsyncExclusiveLock _dotNext = new();
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task[] _loops = [];

    [Params(1, 4, 8)]
    public int Tasks { get; set; }

    [Params(HoldMode.Sync, HoldMode.Yield)]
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
            await _dotNext.AcquireAsync(ct);
            try { if (Hold == HoldMode.Yield) await Task.Yield(); }
            finally { _dotNext.Release(); }
        }
    }

    private async Task SemaphoreLoop(int count)
    {
        var ct = _cts.Token;
        for (var i = 0; i < count; i++)
        {
            await _semaphore.WaitAsync(ct);
            try { if (Hold == HoldMode.Yield) await Task.Yield(); }
            finally { _semaphore.Release(); }
        }
    }
}
