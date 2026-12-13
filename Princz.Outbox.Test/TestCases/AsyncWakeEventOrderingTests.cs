using Princz.Outbox.Threading;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The store-then-signal ordering of <see cref="AsyncWakeEvent.Set"/> (Dekker): a producer stores work and signals; the
/// consumer, once woken, resets the event and reads the work. Either the consumer's read sees the store or the producer's
/// signal sees the reset event and wakes again. Without the fence before the fast-path read, the producer's store can pass
/// its load of the state, so it skips the signal while the consumer reads stale work and waits for good.
/// </summary>
/// <remarks>
/// A guard, not a proof: the window is a store-buffer reordering, which x64 shows rarely. On the x64 development VM both
/// tests also passed five runs out of five with the fence taken out; a weakly ordered CPU (ARM64) is likelier to fail them.
/// </remarks>
public sealed class AsyncWakeEventOrderingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Lock-step rounds: each round the producer stores the round number and signals, then waits until the consumer has seen
    /// it. A lost wake leaves the consumer waiting with the round unseen, and the round times out.
    /// </summary>
    [Fact]
    public async Task StoreThenSignal_IsNeverLost_AgainstAConsumerThatResetsThenReads()
    {
        const int rounds = 200_000;
        var wake = new AsyncWakeEvent();
        var published = 0;
        var seen = 0;
        using var stop = new CancellationTokenSource();

        var consumer = Task.Run(async () =>
        {
            while (Volatile.Read(ref seen) < rounds)
            {
                await wake.WaitAsync(stop.Token);
                // The read after the resume, which has reset the event with a full fence.
                Volatile.Write(ref seen, Volatile.Read(ref published));
            }
        });

        var producer = Task.Run(() =>
        {
            var spinner = new SpinWait();
            for (var round = 1; round <= rounds; round++)
            {
                // A plain store, then the signal: the fence in Set keeps them in this order.
                published = round;
                wake.Set();
                var until = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
                spinner.Reset();
                while (Volatile.Read(ref seen) < round)
                {
                    if (Environment.TickCount64 > until)
                        throw new TimeoutException($"Round {round}: the consumer never saw the store; seen {Volatile.Read(ref seen)}.");
                    spinner.SpinOnce(sleep1Threshold: -1);
                }
            }
        });

        try
        {
            await producer.WaitAsync(TimeSpan.FromMinutes(2));
            await consumer.WaitAsync(Timeout);
        }
        finally { await stop.CancelAsync(); }
        Assert.Equal(rounds, Volatile.Read(ref seen));
    }

    /// <summary>
    /// Free-running: several producers store and signal without waiting for each other. Every stored value must be seen by
    /// the consumer eventually, so after the producers stop the consumer reaches the last total.
    /// </summary>
    [Fact]
    public async Task FreeRunningProducers_LastStoreIsAlwaysSeen()
    {
        const int producers = 4, perProducer = 100_000;
        var wake = new AsyncWakeEvent();
        long published = 0;
        long seen = 0;
        using var stop = new CancellationTokenSource();

        var consumer = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await wake.WaitAsync(stop.Token);
                    Volatile.Write(ref seen, Interlocked.Read(ref published));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });

        await Task.WhenAll(Enumerable.Range(0, producers).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < perProducer; i++)
            {
                Interlocked.Increment(ref published);
                wake.Set();
            }
        })));

        const long total = (long)producers * perProducer;
        var until = DateTime.UtcNow + Timeout;
        while (Volatile.Read(ref seen) != total)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"The consumer stopped at {Volatile.Read(ref seen)} of {total}.");
            await Task.Delay(1);
        }
        await stop.CancelAsync();
        await consumer.WaitAsync(Timeout);
    }
}
