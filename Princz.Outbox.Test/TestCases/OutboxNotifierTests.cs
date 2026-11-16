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
}
