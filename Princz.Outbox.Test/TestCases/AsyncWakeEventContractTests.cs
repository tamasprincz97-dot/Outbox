using System.Reflection;
using System.Threading.Channels;
using Princz.Outbox.Threading;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The notifier contract the independent review of 2026-12-09 asks to verify (section "ProtoPromise and other async source
/// candidates"): the cases <see cref="AsyncWakeEventTests"/> and <see cref="OutboxNotifierTests"/> did not already cover.
/// </summary>
/// <remarks>
/// Already covered there: signal before wait (<c>Wait_AfterASignal_CompletesAtOnce_AndTakesTheSignal</c>), coalescing
/// (<c>Signals_BeforeAWait_CoalesceIntoOneWake</c>, <c>OutboxNotifierTests.Signals_CoalesceIntoOneWake_…</c>), a pre-canceled
/// wait with a pending signal (<c>AnAlreadyCanceledToken_FailsTheWait_AndLeavesTheSignal</c>), signal racing cancel on a
/// suspended waiter (<c>CancelRacingSignal_NeitherLosesNorDuplicatesTheSignal</c>), a stale result read after a successful
/// wait (<c>AWait_ReusesItsPooledWaiter_AndAStaleResultReadThrows</c>) and a signal never running the continuation inline
/// (<c>Signal_DoesNotRunTheWaitersContinuationInline</c>). The races here run the other side on a dedicated spinning thread
/// and sweep its start by a few spins per round, so the rounds cover the window instead of relying on a sleep.
/// </remarks>
public sealed class AsyncWakeEventContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly FieldInfo s_valueTaskObject =
        typeof(ValueTask).GetField("_obj", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("ValueTask has no _obj field.");

    private static object? SourceOf(ValueTask task) => s_valueTaskObject.GetValue(task);

    /// <summary>
    /// Spins of the test's own thread before its wait, swept over the rounds: the racer needs a while to see a round, so
    /// without them its action lands almost always after the wait has parked; with them, also before and during.
    /// </summary>
    private static int MainJitter(int round) => round * 7 % 128;

    /// <summary>
    /// A dedicated thread that runs one action per round as soon as the test publishes the round, after a jitter of a few
    /// spins that changes with the round. Spins between rounds, so it starts within nanoseconds of the publication.
    /// </summary>
    private sealed class Racer : IDisposable
    {
        private readonly Action<int> _body;
        private readonly Thread _thread;
        private int _go, _done;
        private volatile bool _stop;
        private Exception? _failure;

        public Racer(Action<int> body)
        {
            _body = body;
            _thread = new Thread(Run) { IsBackground = true, Name = "AsyncWakeEvent racer" };
            _thread.Start();
        }

        public void Go(int round) => Volatile.Write(ref _go, round);

        public void WaitDone(int round)
        {
            var until = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
            var spinner = new SpinWait();
            while (Volatile.Read(ref _done) != round)
            {
                if (_failure is not null) throw new InvalidOperationException($"Round {round}: the racer failed.", _failure);
                if (Environment.TickCount64 > until) throw new TimeoutException($"Round {round}: the racer did not finish.");
                spinner.SpinOnce(sleep1Threshold: -1);
            }
        }

        private void Run()
        {
            var last = 0;
            var spinner = new SpinWait();
            while (!_stop)
            {
                var round = Volatile.Read(ref _go);
                if (round == last)
                {
                    spinner.SpinOnce(sleep1Threshold: -1);
                    continue;
                }
                spinner.Reset();
                last = round;
                Thread.SpinWait(round % 48); // sweeps the start across the other thread's window
                try { _body(round); }
                catch (Exception ex) { _failure = ex; return; }
                Volatile.Write(ref _done, round);
            }
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join();
        }
    }

    // ---------------------------------------------------------------------------------------------- case 3 (notifier)

    /// <summary>
    /// Case 3 at the notifier: a wait whose token is already canceled fails with that token and leaves a pending signal for
    /// the next wait. The event's own test is <c>AsyncWakeEventTests.AnAlreadyCanceledToken_FailsTheWait_AndLeavesTheSignal</c>.
    /// </summary>
    [Fact]
    public async Task Notifier_AnAlreadyCanceledToken_FailsTheWait_AndLeavesTheSignal()
    {
        var notifier = new OutboxNotifier();
        notifier.SignalNewMessages();
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var canceled = notifier.WaitAsync(stopping.Token);
        Assert.True(canceled.IsCanceled);
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled);
        Assert.Equal(stopping.Token, ex.CancellationToken);
        Assert.True(notifier.WaitAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    /// <summary>
    /// The notifier before 2026-12-09 (ab913e8) read a bounded channel: <c>ChannelReader.ReadAsync</c> with a canceled token
    /// fails before it reads, so the written wake stayed in the channel (and the pending flag stayed set) for the next wait.
    /// The event keeps that: this pins the channel's side of the equivalence on the runtime in use.
    /// </summary>
    [Fact]
    public async Task OldChannelNotifier_AnAlreadyCanceledRead_LeavesTheWakeInTheChannel()
    {
        var channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, AllowSynchronousContinuations = false,
        });
        Assert.True(channel.Writer.TryWrite(0));
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var canceled = channel.Reader.ReadAsync(stopping.Token);
        Assert.True(canceled.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled);
        Assert.True(channel.Reader.ReadAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    /// <summary>Case 1 at the notifier: a wait after a signal completes synchronously and takes the signal.</summary>
    [Fact]
    public void Notifier_WaitAfterASignal_CompletesSynchronously_AndTakesTheSignal()
    {
        var notifier = new OutboxNotifier();
        notifier.SignalNewMessages();
        Assert.True(notifier.WaitAsync(CancellationToken.None).IsCompletedSuccessfully);
        Assert.False(notifier.WaitAsync(CancellationToken.None).IsCompleted);
    }

    // ---------------------------------------------------------------------------------------------- case 4

    /// <summary>
    /// Case 4: the token is canceled from another thread while <see cref="AsyncWakeEvent.WaitAsync(CancellationToken)"/> checks it, takes the
    /// lock, queues the waiter and registers the callback; in even rounds a third thread signals at the same time. Each round
    /// ends woken or canceled (never hung, never both), a wake is only possible with a signal, and a signal a canceled wait
    /// did not take is there for the next wait.
    /// </summary>
    [Fact]
    public async Task CancelRacingRegistration_EndsWokenOrCanceled_AndLosesNoSignal()
    {
        const int rounds = 20_000;
        var wake = new AsyncWakeEvent();
        CancellationTokenSource? current = null;
        using var canceler = new Racer(_ => Volatile.Read(ref current)!.Cancel());
        using var signaler = new Racer(_ => wake.Set());
        int woken = 0, canceledEarly = 0, canceledQueued = 0;

        for (var round = 1; round <= rounds; round++)
        {
            var withSignal = round % 2 == 0;
            using var cts = new CancellationTokenSource();
            Volatile.Write(ref current, cts);
            canceler.Go(round);
            if (withSignal) signaler.Go(round);
            Thread.SpinWait(MainJitter(round));
            var waiting = wake.WaitAsync(cts.Token);
            var completedAtOnce = waiting.IsCompleted;
            canceler.WaitDone(round);
            if (withSignal) signaler.WaitDone(round);

            bool wasWoken;
            try
            {
                await waiting.AsTask().WaitAsync(Timeout);
                wasWoken = true;
            }
            catch (OperationCanceledException ex)
            {
                Assert.Equal(cts.Token, ex.CancellationToken);
                wasWoken = false;
            }

            var next = wake.WaitAsync(CancellationToken.None);
            if (wasWoken)
            {
                Assert.True(withSignal, $"round {round}: woken without a signal");
                woken++;
                Assert.False(next.IsCompleted, $"round {round}: a woken wait left a second signal");
                wake.Set();
                await next.AsTask().WaitAsync(Timeout);
            }
            else
            {
                if (completedAtOnce) canceledEarly++;
                else canceledQueued++;
                if (withSignal)
                {
                    Assert.True(next.IsCompletedSuccessfully, $"round {round}: the signal was lost to a canceled wait");
                }
                else
                {
                    Assert.False(next.IsCompleted, $"round {round}: a signal appeared from nowhere");
                    wake.Set();
                    await next.AsTask().WaitAsync(Timeout);
                }
            }
        }
        output.WriteLine($"woken {woken}, canceled before queueing or while registering {canceledEarly}, canceled while queued {canceledQueued}");
        Assert.Equal(rounds, woken + canceledEarly + canceledQueued);
    }

    [Fact]
    public async Task CancellationBeforeRegistration_LeavesTheLaterSignalForTheNextWait()
    {
        var wake = new AsyncWakeEvent();
        using var cts = new CancellationTokenSource();
        using var beforeRegistration = new ManualResetEventSlim();
        using var register = new ManualResetEventSlim();
        var wait = Task.Run(async () => await wake.WaitAsync(cts.Token, () =>
        {
            beforeRegistration.Set();
            if (!register.Wait(Timeout)) throw new TimeoutException("The registration was never released.");
        }));

        try
        {
            Assert.True(beforeRegistration.Wait(Timeout));
            cts.Cancel();
            wake.Set();
        }
        finally
        {
            register.Set();
        }

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Timeout));
        Assert.Equal(cts.Token, canceled.CancellationToken);
        var next = wake.WaitAsync(CancellationToken.None);
        Assert.True(next.IsCompletedSuccessfully);
        await next;
    }

    // ---------------------------------------------------------------------------------------------- case 6

    /// <summary>
    /// Case 6, the empty-queue-to-park boundary (the review's NExtensions.Async row): a signal on an idle event races a wait
    /// that is between "no signal stored" and "waiter queued". Whichever side wins, the signal makes exactly one wake: the
    /// wait completes (at once or after it parked) and the next wait suspends. Odd rounds wait with a cancelable token that
    /// is never canceled, as the worker does.
    /// </summary>
    [Fact]
    public async Task SignalAtTheEmptyQueueToParkBoundary_IsConsumedExactlyOnce()
    {
        const int rounds = 50_000;
        var wake = new AsyncWakeEvent();
        using var signaler = new Racer(_ => wake.Set());
        using var stopping = new CancellationTokenSource();
        int atOnce = 0, parked = 0;

        for (var round = 1; round <= rounds; round++)
        {
            signaler.Go(round);
            Thread.SpinWait(MainJitter(round));
            var waiting = wake.WaitAsync(round % 2 == 1 ? stopping.Token : CancellationToken.None);
            if (waiting.IsCompleted) atOnce++;
            else parked++;
            signaler.WaitDone(round);
            await waiting.AsTask().WaitAsync(Timeout); // a lost signal times out here

            var next = wake.WaitAsync(CancellationToken.None);
            Assert.False(next.IsCompleted, $"round {round}: one signal made two wakes");
            wake.Set();
            await next.AsTask().WaitAsync(Timeout);
        }
        output.WriteLine($"completed at once {atOnce}, parked then woken {parked}");
    }

    // ---------------------------------------------------------------------------------------------- case 7

    /// <summary>
    /// Case 7, shutdown: the event has no dispose; the notifier's contract is that the host's stopping token ends the wait.
    /// The relay, the worker's one reader of the notifier with more than one lane, then ends without throwing and faults the
    /// worker's pending wait, and every later one, with that cancellation.
    /// </summary>
    [Fact]
    public async Task Relay_OnTheHostsStop_FaultsThePendingWorkerWait_AndEveryLaterOne()
    {
        var notifier = new OutboxNotifier();
        var relay = new OutboxWakeRelay(notifier);
        using var stopping = new CancellationTokenSource();
        var run = relay.RunAsync(stopping.Token);

        // One wake through the relay first, so the relay is parked on the notifier and not still starting.
        notifier.SignalNewMessages();
        await relay.WaitAsync().AsTask().WaitAsync(Timeout);

        var pending = relay.WaitAsync().AsTask();
        Assert.False(pending.IsCompleted);
        await stopping.CancelAsync();
        await run.WaitAsync(Timeout); // ends on the cancellation without throwing

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
        Assert.Equal(stopping.Token, ex.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await relay.WaitAsync());
    }

    // ---------------------------------------------------------------------------------------------- case 8

    /// <summary>
    /// Case 8 after a canceled wait (the successful one is <c>AsyncWakeEventTests.AWait_ReusesItsPooledWaiter_…</c>): the
    /// canceled waiter is re-rented by the next wait, as the ioXide pooled-return pattern forces. Every use of the old
    /// <see cref="ValueTask"/> throws <see cref="InvalidOperationException"/>, and none of them touches the new wait: its
    /// token registration survives (the review's PeriodicTimer row: validate the token before disposing the registration),
    /// so canceling the new wait still works, and a later signal is not lost.
    /// </summary>
    [Fact]
    public async Task StaleTokenOfACanceledWait_Throws_AndLeavesTheReusedWaitersRegistration()
    {
        var wake = new AsyncWakeEvent();
        using var first = new CancellationTokenSource();
        var stale = wake.WaitAsync(first.Token);
        var source = SourceOf(stale);
        Assert.NotNull(source);
        await first.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stale);

        using var second = new CancellationTokenSource();
        var reused = wake.WaitAsync(second.Token);
        Assert.Same(source, SourceOf(reused));
        Assert.False(reused.IsCompleted);

        Assert.Throws<InvalidOperationException>(() => stale.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => stale.GetAwaiter().GetResult());
        var hijacked = false;
        Assert.Throws<InvalidOperationException>(() => stale.GetAwaiter().UnsafeOnCompleted(() => hijacked = true));

        await second.CancelAsync();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reused.AsTask().WaitAsync(Timeout));
        Assert.Equal(second.Token, ex.CancellationToken);
        Assert.False(hijacked);

        wake.Set();
        Assert.True(wake.WaitAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    // ---------------------------------------------------------------------------------------------- case 9

    /// <summary>
    /// Case 9 on the cancel path (the signal path is <c>AsyncWakeEventTests.Signal_DoesNotRunTheWaitersContinuationInline</c>):
    /// <see cref="CancellationTokenSource.Cancel()"/> runs the registration on the canceling thread, and the waiter's
    /// continuation must still go to the thread pool, never run inside Cancel.
    /// </summary>
    [Fact]
    public async Task Cancel_DoesNotRunTheWaitersContinuationInline()
    {
        var wake = new AsyncWakeEvent();
        using var cts = new CancellationTokenSource();
        using var cancelReturned = new ManualResetEventSlim();
        var resumed = WaitThenBlock();
        cts.Cancel(); // an inline continuation would block here until the timeout below fails it
        cancelReturned.Set();
        Assert.True(await resumed.WaitAsync(Timeout));

        async Task<bool> WaitThenBlock()
        {
            try { await wake.WaitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            return cancelReturned.Wait(Timeout);
        }
    }

    // ---------------------------------------------------------------------------------------------- case 10

    /// <summary>
    /// The notifier before 2026-12-09, Princz.Outbox/Outbox/BackgroundService/OutboxNotifier.cs at ab913e8: a bounded channel
    /// of one behind a pending flag, read by an async method that clears the flag before its task completes.
    /// </summary>
    private sealed class OldChannelNotifier : IOutboxNotifier
    {
        private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, AllowSynchronousContinuations = false,
        });

        private int _pending;

        public void SignalNewMessages()
        {
            if (Volatile.Read(ref _pending) != 0 || Interlocked.Exchange(ref _pending, 1) != 0) return;
            _channel.Writer.TryWrite(0);
        }

        public async ValueTask WaitAsync(CancellationToken ct)
        {
            await _channel.Reader.ReadAsync(ct);
            Interlocked.Exchange(ref _pending, 0);
        }
    }

    public static TheoryData<string> Notifiers => new() { nameof(OutboxNotifier), nameof(OldChannelNotifier) };

    private static IOutboxNotifier CreateNotifier(string name) => name switch
    {
        nameof(OutboxNotifier) => new OutboxNotifier(),
        nameof(OldChannelNotifier) => new OldChannelNotifier(),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    private static void SpinUntilCompleted(ValueTask waiting)
    {
        var until = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
        var spinner = new SpinWait();
        while (!waiting.IsCompleted)
        {
            if (Environment.TickCount64 > until) throw new TimeoutException("The signal did not complete the wait.");
            spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    /// <summary>
    /// Case 10, the review of PR 40 (2026-12-13): <see cref="IOutboxNotifier.WaitAsync"/> completes "when a signal arrived
    /// since the previous wait completed". A wait suspends, a signal completes it, the caller sees it completed, and a second
    /// signal comes before the caller reads the result: that signal is after the completion, so the next wait completes at
    /// once. The channel notifier did that; an event that kept the signal taken until the result was read dropped it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Notifiers))]
    public async Task Notifier_ASignalAfterTheWaitCompleted_WakesTheNextWait_ThoughTheResultWasNotReadYet(string name)
    {
        var notifier = CreateNotifier(name);
        var first = notifier.WaitAsync(CancellationToken.None);
        Assert.False(first.IsCompleted);
        notifier.SignalNewMessages();
        SpinUntilCompleted(first);
        Assert.True(first.IsCompletedSuccessfully);

        notifier.SignalNewMessages();
        await first;

        var next = notifier.WaitAsync(CancellationToken.None);
        Assert.True(next.IsCompletedSuccessfully, $"{name}: the signal after the completed wait was lost");
        await next;
        Assert.False(notifier.WaitAsync(CancellationToken.None).IsCompleted, $"{name}: one signal made two wakes");
    }

    /// <summary>
    /// Case 10 with the first result never read before the next wait: completion, not consumption, ends the coalescing.
    /// </summary>
    [Theory]
    [MemberData(nameof(Notifiers))]
    public async Task Notifier_ASignalAfterTheWaitCompleted_WakesTheNextWait_ThoughTheResultIsNeverRead(string name)
    {
        var notifier = CreateNotifier(name);
        var first = notifier.WaitAsync(CancellationToken.None);
        Assert.False(first.IsCompleted);
        notifier.SignalNewMessages();
        SpinUntilCompleted(first);

        notifier.SignalNewMessages();
        var next = notifier.WaitAsync(CancellationToken.None);
        Assert.True(next.IsCompletedSuccessfully, $"{name}: the signal after the completed wait was lost");
        await next;
    }

    /// <summary>
    /// Case 10 across threads: the racer signals, waits on its own thread until it sees the wait completed, and signals again,
    /// while the test's thread reads the first result as soon as the racer is done. Every round the second signal must be
    /// there for the next wait, however the racer's view of the completion and the event's reset interleave.
    /// </summary>
    [Fact]
    public async Task Notifier_ASignalAfterTheWaitCompleted_OnAnotherThread_IsNeverLost()
    {
        const int rounds = 10_000;
        var notifier = new OutboxNotifier();
        var first = default(ValueTask);
        using var racer = new Racer(_ =>
        {
            var waiting = first;
            notifier.SignalNewMessages();
            SpinUntilCompleted(waiting);
            notifier.SignalNewMessages();
        });

        for (var round = 1; round <= rounds; round++)
        {
            first = notifier.WaitAsync(CancellationToken.None);
            Assert.False(first.IsCompleted, $"round {round}: the wait did not suspend");
            racer.Go(round);
            racer.WaitDone(round);
            await first;

            var next = notifier.WaitAsync(CancellationToken.None);
            Assert.True(next.IsCompletedSuccessfully, $"round {round}: the signal after the completed wait was lost");
            await next;
        }
    }

    /// <summary>Case 9 at the notifier: a producer's signal never runs the worker's continuation on the producer's thread.</summary>
    [Fact]
    public async Task Notifier_Signal_DoesNotRunTheWaitersContinuationInline()
    {
        var notifier = new OutboxNotifier();
        using var stopping = new CancellationTokenSource();
        using var signalReturned = new ManualResetEventSlim();
        var resumed = WaitThenBlock();
        notifier.SignalNewMessages(); // an inline continuation would block here until the timeout below fails it
        signalReturned.Set();
        Assert.True(await resumed.WaitAsync(Timeout));

        async Task<bool> WaitThenBlock()
        {
            await notifier.WaitAsync(stopping.Token).ConfigureAwait(false);
            return signalReturned.Wait(Timeout);
        }
    }
}
