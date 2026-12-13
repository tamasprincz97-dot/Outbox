using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The in-process notifier: signals before a wake coalesce into it, and a signal after a wake makes the next one.</summary>
public sealed class OutboxNotifierTests
{
    [Fact]
    public async Task Signals_CoalesceIntoOneWake_AndASignalAfterTheWakeMakesAnother()
    {
        var notifier = new OutboxNotifier();
        for (var i = 0; i < 100; i++) notifier.SignalNewMessages();
        await notifier.WaitAsync(CancellationToken.None);
        var second = notifier.WaitAsync(CancellationToken.None).AsTask();
        Assert.False(second.IsCompleted);

        notifier.SignalNewMessages();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Concurrent producers' signals make exactly one wake per round, and the flag is clear again after it.</summary>
    [Fact]
    public async Task ConcurrentSignals_MakeOneWake_AndTheNextSignalWakesAgain()
    {
        var notifier = new OutboxNotifier();
        for (var round = 0; round < 500; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 20; i++) notifier.SignalNewMessages();
            })));
            await notifier.WaitAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var extra = notifier.WaitAsync(CancellationToken.None).AsTask();
            Assert.False(extra.IsCompleted);
            notifier.SignalNewMessages();
            await extra.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>
    /// The worker waits with the host's stopping token, which can be canceled. A wait that suspends and is woken allocates
    /// nothing once warm (the bounded channel this replaced allocated an operation per canceled-able read).
    /// </summary>
    [Fact]
    public void ASuspendedWaitWithACancelableToken_AllocatesNothingInSteadyState()
    {
        var notifier = new OutboxNotifier();
        using var stopping = new CancellationTokenSource();
        for (var i = 0; i < 100; i++) Cycle();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++) Cycle();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Cycle()
        {
            var waiting = notifier.WaitAsync(stopping.Token);
            if (waiting.IsCompleted) throw new InvalidOperationException("the wait should have suspended");
            notifier.SignalNewMessages();
            // A notifier may complete the wait on the thread pool; spin without a lambda, whose closure would be counted.
            var deadline = Environment.TickCount64 + 10_000;
            while (!waiting.IsCompleted)
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException("the signal did not complete the wait");
                Thread.Yield();
            }
            waiting.GetAwaiter().GetResult();
        }
    }

    [Fact]
    public async Task AWaitCanceledByTheHost_ThrowsWithItsToken_AndALaterSignalStillWakes()
    {
        var notifier = new OutboxNotifier();
        using var stopping = new CancellationTokenSource();
        var waiting = notifier.WaitAsync(stopping.Token).AsTask();
        await stopping.CancelAsync();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(stopping.Token, ex.CancellationToken);

        notifier.SignalNewMessages();
        await notifier.WaitAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
