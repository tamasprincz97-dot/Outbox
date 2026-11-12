using System.Diagnostics;
using Princz.Outbox.Outbox.BackgroundService;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxPhaseDeadlineTests
{
    private static readonly TimeSpan Never = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task Fires_WhenItsLimitPasses()
    {
        var deadline = new OutboxPhaseDeadline();

        var token = deadline.Start(TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.False(token.IsCancellationRequested);
        await FiredAsync(token);
    }

    [Fact]
    public void Fires_AtOnce_WhenTheHostStops()
    {
        using var host = new CancellationTokenSource();
        var deadline = new OutboxPhaseDeadline();
        var token = deadline.Start(Never, host.Token);

        host.Cancel();

        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public void Fires_AtOnce_WhenTheHostHasAlreadyStopped()
    {
        using var host = new CancellationTokenSource();
        host.Cancel();

        var token = new OutboxPhaseDeadline().Start(Never, host.Token);

        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public async Task WithAGracePeriod_AHostStopFiresOnlyAfterIt()
    {
        using var host = new CancellationTokenSource();
        var deadline = new OutboxPhaseDeadline();
        var token = deadline.Start(Never, host.Token, graceAfterStop: TimeSpan.FromMilliseconds(500));

        var stopped = Stopwatch.GetTimestamp();
        host.Cancel();
        var firedAtOnce = token.IsCancellationRequested;
        await FiredAsync(token);

        Assert.False(firedAtOnce);
        Assert.True(Stopwatch.GetElapsedTime(stopped) >= TimeSpan.FromMilliseconds(400));
    }

    [Fact]
    public async Task Stopped_NeitherItsLimitNorAHostStopFiresIt()
    {
        using var host = new CancellationTokenSource();
        var deadline = new OutboxPhaseDeadline();
        var token = deadline.Start(TimeSpan.FromMilliseconds(100), host.Token);

        deadline.Stop();
        host.Cancel();
        await Task.Delay(300);

        Assert.False(token.IsCancellationRequested);
    }

    [Fact]
    public async Task AFiredLimit_IsNotUsedAgain_AndItsTokenStaysCanceled()
    {
        var deadline = new OutboxPhaseDeadline();
        var fired = deadline.Start(TimeSpan.FromMilliseconds(1), CancellationToken.None);
        await FiredAsync(fired);
        deadline.Stop();

        var next = deadline.Start(Never, CancellationToken.None);

        Assert.True(fired.IsCancellationRequested);
        Assert.False(next.IsCancellationRequested);
        Assert.NotEqual(fired, next);
    }

    [Fact]
    public void AHostStopThatFiredIt_IsNotCarriedIntoTheNextPhase()
    {
        using var host = new CancellationTokenSource();
        var deadline = new OutboxPhaseDeadline();
        var fired = deadline.Start(Never, host.Token);
        host.Cancel();
        deadline.Stop();

        var next = deadline.Start(Never, CancellationToken.None);

        Assert.True(fired.IsCancellationRequested);
        Assert.False(next.IsCancellationRequested);
    }

    /// <summary>The reuse this class exists for: a limit that did not fire costs the next phase nothing.</summary>
    [Fact]
    public void WarmStartAndStop_AllocateNothing()
    {
        using var host = new CancellationTokenSource();
        var deadline = new OutboxPhaseDeadline();
        for (var i = 0; i < 100; i++)
        {
            deadline.Start(Never, host.Token);
            deadline.Stop();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            deadline.Start(Never, host.Token, graceAfterStop: TimeSpan.FromSeconds(5));
            deadline.Stop();
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    /// <summary>
    /// The race the reuse must not lose: a limit that passes while its phase stops. Whichever side wins, the token of the
    /// next phase stays live, because a source whose timer fired is replaced and one that is reset can no longer fire.
    /// </summary>
    [Fact]
    public void ALimitThatPassesWhileItsPhaseStops_NeverCancelsTheNextPhase()
    {
        var deadline = new OutboxPhaseDeadline();
        var random = new Random(1);
        var fired = 0;
        var unfired = 0;
        for (var round = 0; round < 4_000; round++)
        {
            var token = deadline.Start(TimeSpan.FromMilliseconds(1), CancellationToken.None);
            // Stops somewhere around the moment the timer fires.
            SpinFor(TimeSpan.FromMilliseconds(random.NextDouble() * 2.5));
            deadline.Stop();
            if (token.IsCancellationRequested) fired++;
            else unfired++;

            var next = deadline.Start(Never, CancellationToken.None);
            // Long enough for a callback of the first limit that was already on its way.
            SpinFor(TimeSpan.FromMilliseconds(0.3));
            Assert.False(next.IsCancellationRequested, $"Round {round}: the next phase was canceled by the previous limit.");
            deadline.Stop();
        }

        // Both outcomes occurred, so the race was exercised from both sides.
        Assert.True(fired > 0 && unfired > 0, $"{fired} limits fired and {unfired} did not.");
    }

    private static void SpinFor(TimeSpan duration)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < duration) Thread.SpinWait(20);
    }

    private static async Task FiredAsync(CancellationToken token)
    {
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => fired.TrySetResult());
        await fired.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
