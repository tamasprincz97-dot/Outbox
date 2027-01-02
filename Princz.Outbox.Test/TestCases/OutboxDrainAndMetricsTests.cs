using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Test.TestUtils;
using Xunit;
using Princz.Outbox.Transport.MassTransit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxDrainAndMetricsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task OneMessageOnAnIdleWorker_CostsOneRead(int concurrentBatches)
    {
        var store = new Store(0);
        await using var provider = Worker(store, new Publisher(), o => o.ConcurrentBatches = concurrentBatches);
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForReadsAsync(1);
        await Task.Delay(100);
        store.ResetReads();

        store.Add(1);
        provider.GetRequiredService<IOutboxNotifier>().SignalNewMessages();
        await store.WaitForCompletedAsync(1);
        await Task.Delay(200);
        await worker.StopAsync(default);

        Assert.Equal(1, store.Reads);
    }

    /// <summary>
    /// Work that no signal announced is counted with its age when the poll finds it. The counter runs on the worker's own
    /// async flow, so an AsyncLocal set before the start keeps out what other tests record.
    /// </summary>
    [Theory]
    [InlineData(1, 0, "under_1s")]
    [InlineData(4, 0, "under_1s")]
    [InlineData(1, 5, "1s_to_10s")]
    [InlineData(4, 60, "over_10s")]
    public async Task WorkFoundByThePoll_IsCountedWithItsAge(int concurrentBatches, int ageSeconds, string expected)
    {
        var store = new Store(0) { IdAge = TimeSpan.FromSeconds(ageSeconds) };
        PollScope.Value = new object();
        using var found = new PollFinds();
        await using var provider = Worker(store, new Publisher(), o => { o.ConcurrentBatches = concurrentBatches; o.PollInterval = TimeSpan.FromMilliseconds(300); });
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForReadsAsync(1);
        store.Add(3);
        await store.WaitForCompletedAsync(3);
        await worker.StopAsync(default);

        Assert.Equal([(expected, 3L)], found.Counted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task WorkFoundByASignalOrAtStartup_IsNotCountedForThePoll(int concurrentBatches)
    {
        var store = new Store(2);
        PollScope.Value = new object();
        using var found = new PollFinds();
        await using var provider = Worker(store, new Publisher(), o => o.ConcurrentBatches = concurrentBatches);
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForCompletedAsync(2);
        store.Add(1);
        provider.GetRequiredService<IOutboxNotifier>().SignalNewMessages();
        await store.WaitForCompletedAsync(3);
        await worker.StopAsync(default);

        Assert.Empty(found.Counted);
    }

    private static readonly AsyncLocal<object?> PollScope = new();

    private sealed class PollFinds : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string, long)> _counted = new();
        public (string, long)[] Counted => [.. _counted];

        public PollFinds()
        {
            _listener.InstrumentPublished = (published, listener) =>
            {
                if (published.Name == "outbox.messages_found_by_poll") listener.EnableMeasurementEvents(published);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                if (PollScope.Value is not null) _counted.Enqueue(((string)tags[0].Value!, value));
            });
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Backlog_DrainsWithoutAnotherSignal(int concurrentBatches)
    {
        var store = new Store(1050);
        var publisher = new Publisher();
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = concurrentBatches; o.BatchSize = 10; o.PublishParallelism = 8; });
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForCompletedAsync(1050);
        await worker.StopAsync(default);

        Assert.Equal(1050, publisher.Published);
    }

    [Fact]
    public async Task Drain_SlowMessageDelaysOnlyItsOwnLane()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new Publisher { Hold = position => position == 2 ? release.Task : Task.CompletedTask };
        var store = new Store(20);
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 1; });
        var drain = provider.GetRequiredService<OutboxPipeline>().DrainAsync(default);

        // A wave barrier would stop at the first wave containing the held message.
        await store.WaitForCompletedAsync(19);
        Assert.False(drain.IsCompleted);
        release.SetResult();

        Assert.Equal(20, (await drain.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Result.Acknowledged);
    }

    /// <summary>
    /// E2: a hung batch holds only its own lane. A row committed after the other lanes went idle is claimed by an idle lane
    /// on the signal, not after the hang (which <see cref="OutboxOptions.PublishBatchTimeout"/> bounds).
    /// </summary>
    [Fact]
    public async Task ARowCommittedWhileOneLaneHangs_IsClaimedByAnIdleLane()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first read takes rows 1-2 (full, so two lanes run). Whichever lane claims while 3 rows remain gets a full batch
        // whose first row hangs; the other gets the last row, a partial batch, and goes idle.
        var store = new Store(5) { MarkFirstRowWhenRemaining = 3 };
        var publisher = new Publisher { HoldMarked = release.Task };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 2; });
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            // Rows 1-2 and the partial lane's row are saved; the hung batch's two rows are not.
            await store.WaitForCompletedAsync(3);
            // The partial lane may have numbered its batch before the hung batch's full read asked for the free slots and
            // still have reached the store after it. It cannot tell that it took the last row, so the drain keeps the fan-out
            // and its freed slot reads once more and finds nothing (DropFanOutReadBefore). Let that read come before the late
            // row does, so the late row is claimed on the signal.
            await store.WaitForQuietReadsAsync();
            Assert.InRange(store.Reads, 3, 4);
            Assert.Equal(store.Reads - 3, store.EmptyReads);

            store.Add(1);
            provider.GetRequiredService<IOutboxNotifier>().SignalNewMessages();

            // The late row is published and saved while the hang still holds the other lane.
            await store.WaitForCompletedAsync(4);
            Assert.Equal(0, store.Remaining);
            Assert.False(release.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }

        await store.WaitForCompletedAsync(6);
        await worker.StopAsync(default);
    }

    /// <summary>The R9 "first" case: the batch an idle worker claims first hangs, and rows committed meanwhile still go out.</summary>
    [Fact]
    public async Task AWakeDuringAHungFirstRead_StartsAnotherLane()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store(1);
        var publisher = new Publisher { Hold = position => position == 1 ? release.Task : Task.CompletedTask };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 4; o.BatchSize = 2; });
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            // The startup wake's only read claims row 1, a partial batch whose publish hangs.
            await store.WaitForReadsAsync(1);
            store.Add(1);
            provider.GetRequiredService<IOutboxNotifier>().SignalNewMessages();

            await store.WaitForCompletedAsync(1);
            Assert.False(release.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }

        await store.WaitForCompletedAsync(2);
        await worker.StopAsync(default);
    }

    /// <summary>
    /// The R9 "first" case as the harness runs it: a backlog committed with one signal, and the full batch claimed first hangs.
    /// A full read already says rows may be left, so the other lanes start before its publish, not after its save.
    /// </summary>
    [Fact]
    public async Task AFullFirstBatchThatHangs_DoesNotHoldBackTheRestOfTheBacklog()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store(6);
        var publisher = new Publisher { Hold = position => position == 1 ? release.Task : Task.CompletedTask };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 2; o.PublishParallelism = 1; });
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            // Rows 3-6: two more batches through the other lane while the first batch hangs on row 1.
            await store.WaitForCompletedAsync(4);
            Assert.False(release.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }

        await store.WaitForCompletedAsync(6);
        await worker.StopAsync(default);
    }

    /// <summary>
    /// Full batches of rows this process cannot publish are released at their first read, so that another version can take
    /// them, and deferred at the next, each row once. A released full batch is no progress, so the drain waits for the poll
    /// instead of reading it again at once; a deferral is progress, so the drain reads on. It ends when the lane is empty.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task FullBatchesOfUnknownTypes_AreEachDeferredOnce_AndTheDrainEndsWhenTheyAreGone(int concurrentBatches)
    {
        var store = new Store(200) { ReleasedComeBack = true };
        // Above the 100 ms that WaitForQuietReadsAsync waits for, which a poll must not interrupt.
        await using var provider = Worker(store, new Publisher { UnknownTypeId = 1 }, o =>
        {
            o.ConcurrentBatches = concurrentBatches;
            o.BatchSize = 10;
            o.PollInterval = TimeSpan.FromMilliseconds(150);
        });
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        using (var patience = new CancellationTokenSource(Patience))
            while (store.Batches.Sum(batch => batch.Failures?.Length ?? 0) < 200) await Task.Delay(5, patience.Token);
        await store.WaitForQuietReadsAsync();
        await worker.StopAsync(default);

        Assert.Equal(200, store.Batches.Sum(batch => batch.Failures?.Length ?? 0));
        // Two full reads of each of the twenty batches, then a few empty reads.
        Assert.InRange(store.Reads, 40, 40 + 4 * concurrentBatches);
    }

    /// <summary>
    /// Commits close together during a hang share a read: the wakes wait out the grace, then one free lane takes every row.
    /// The clock is the test's, so nothing here depends on how long a delay or a timer really takes.
    /// </summary>
    [Fact]
    public async Task WakesCloseTogetherDuringAHang_ShareARead()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new GraceClock();
        var notifier = new CountingNotifier();
        var store = new Store(1);
        var publisher = new Publisher { Hold = position => position == 1 ? release.Task : Task.CompletedTask };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 10; }, clock, notifier);
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            await store.WaitForReadsAsync(1);
            for (var i = 0; i < 4; i++)
            {
                var delivered = notifier.Waits;
                store.Add(1);
                notifier.SignalNewMessages();
                // The relay waits again only after it has handed the wake to the drain.
                await notifier.WaitForWaitsAsync(delivered + 1);
            }
            await clock.WaitForTimerWithinAsync(WakeGrace);
            Assert.Equal(1, store.Reads);

            clock.Advance(WakeGrace);
            await store.WaitForCompletedAsync(4);
            Assert.Equal(2, store.Reads);
        }
        finally { release.TrySetResult(); }

        await store.WaitForCompletedAsync(5);
        await worker.StopAsync(default);
    }

    /// <summary>
    /// Review of 2026-12-02: a full read while every slot is taken keeps its fan-out for the first slot to free. Lane A holds
    /// a partial batch; three rows come with one wake; lane B takes two and hangs. When A ends, its slot takes the last row,
    /// without another wake, the poll, or B.
    /// </summary>
    [Fact]
    public async Task AFullReadWhileEveryLaneIsBusy_FillsTheFirstSlotToFree()
    {
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bHangs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new GraceClock();
        var notifier = new CountingNotifier();
        var store = new Store(1);
        var publisher = new Publisher
        {
            Hold = position => position switch
            {
                1 => releaseA.Task,
                2 => Hang(bHangs, releaseB.Task),
                _ => Task.CompletedTask
            }
        };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 2; }, clock, notifier);
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            await store.WaitForReadsAsync(1);
            var delivered = notifier.Waits;
            store.Add(3);
            notifier.SignalNewMessages();
            await notifier.WaitForWaitsAsync(delivered + 1);
            await clock.WaitForTimerWithinAsync(WakeGrace);
            clock.Advance(WakeGrace);
            // Lane B's read came back full (its fan-out found no free slot) and its publish hangs.
            await bHangs.Task.WaitAsync(Patience);

            releaseA.SetResult();
            await store.WaitForCompletedAsync(2);
            Assert.Equal(3, store.Reads);
            Assert.False(releaseB.Task.IsCompleted);
        }
        finally
        {
            releaseA.TrySetResult();
            releaseB.TrySetResult();
        }

        await store.WaitForCompletedAsync(4);
        await worker.StopAsync(default);

        static Task Hang(TaskCompletionSource started, Task release)
        {
            started.TrySetResult();
            return release;
        }
    }

    /// <summary>
    /// Review of 2026-12-02: a full batch without progress (its rows released without an attempt) stops a drain's fan-out only
    /// within that drain. Another process may take those rows meanwhile, and the next drain's full read must fill the free
    /// slots before its publish hangs.
    /// </summary>
    [Fact]
    public async Task AFullBatchWithoutProgressInOneDrain_DoesNotStopTheNextDrainsFanOut()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drains = new DrainCounter();
        // The first drain's full batch is never sent; the store forgets its rows, as if another process took them.
        var store = new Store(2);
        var publisher = new Publisher
        {
            NotSentAt = position => position <= 2,
            Hold = position => position == 3 ? release.Task : Task.CompletedTask
        };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 2; }, logging: drains);
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            using (var patience = new CancellationTokenSource(Patience))
                while (drains.Count < 1) await Task.Delay(5, patience.Token);

            store.Add(4);
            provider.GetRequiredService<IOutboxNotifier>().SignalNewMessages();
            // The new drain's first batch hangs on its first row; the other lane takes the other two rows.
            await store.WaitForCompletedAsync(2);
            Assert.False(release.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }

        await store.WaitForCompletedAsync(4);
        await worker.StopAsync(default);
    }

    /// <summary>
    /// Under commits that never pause, a drain with more than one lane still ends: a lane serves a limited number of waiting
    /// wakes in place, then hands back, so the worker counts and logs drains and a drain's totals stay small.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task SteadyCommits_EndTheDrainRegularly(int lanes)
    {
        const int Rows = 300;
        var drains = new DrainCounter();
        var store = new Store(1);
        IOutboxNotifier? notifier = null;
        var added = 1;
        // Every publish commits one more row and signals, then takes long enough for the wake to reach the drain.
        var publisher = new Publisher
        {
            Hold = async _ =>
            {
                if (Interlocked.Increment(ref added) <= Rows)
                {
                    store.Add(1);
                    notifier!.SignalNewMessages();
                }
                await Task.Delay(2);
            },
        };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = lanes; o.BatchSize = 10; }, logging: drains);
        notifier = provider.GetRequiredService<IOutboxNotifier>();
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForCompletedAsync(Rows);
        await worker.StopAsync(default);

        // 32 wakes taken in place per drain at most, so 300 rows need at least nine drains; before the limit it was one.
        Assert.InRange(drains.Count, 5, Rows + 5);
    }

    /// <summary>
    /// A backlog that never empties does not keep one drain running for good: after its row limit the drain hands back and
    /// the worker starts the next one, so the 32-bit totals of a drain cannot overflow.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ABacklogBeyondTheRowLimit_IsDrainedInSeveralDrains(int lanes)
    {
        const int Rows = 500;
        var drains = new DrainCounter();
        var store = new Store(Rows);
        await using var provider = Worker(store, new Publisher(), o => { o.ConcurrentBatches = lanes; o.BatchSize = 10; }, logging: drains);
        provider.GetRequiredService<OutboxPipeline>().DrainRowLimit = 50;
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForCompletedAsync(Rows);
        await worker.StopAsync(default);

        // A drain reads at most the limit plus one batch per lane: 50 + 4 x 10 rows.
        Assert.InRange(drains.Count, Rows / 90, Rows);
    }

    /// <summary>A stop interrupts the batch in flight, which releases its rows; no lane may read for them after the stop.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AfterAStop_NoLaneReadsAgain(int lanes)
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store(1) { MarkFirstRowWhenRemaining = 1 };
        var publisher = new Publisher { HoldMarked = never.Task };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = lanes; o.BatchSize = 2; });
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForReadsAsync(1);
        await publisher.WaitForHeldAsync();

        await worker.StopAsync(default);

        Assert.Equal(1, store.Reads);
    }

    /// <summary>
    /// A notifier whose wait fails ends the worker with that failure, with one lane and through the relay. The poll must not
    /// keep the failed worker alive until the host stops.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ANotifierFailure_EndsTheWorker(int lanes)
    {
        var notifier = new CountingNotifier();
        var store = new Store(1);
        await using var provider = Worker(store, new Publisher(), o => o.ConcurrentBatches = lanes, notifier: notifier);
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForCompletedAsync(1);

        notifier.Fail(new InvalidOperationException("notifier failed"));

        // ! StartAsync has set it.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ExecuteTask!.WaitAsync(Patience));
        Assert.Equal("notifier failed", failure.Message);
    }

    /// <summary>
    /// An error in one lane stops every read of the drain while another lane still hangs, also for a wake that arrives
    /// meanwhile; the wake is not lost, and the worker serves it after its error delay.
    /// </summary>
    [Fact]
    public async Task AnErrorWhileAnotherLaneHangs_StopsReads_AndTheWaitingWakeIsServedAfterwards()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new GraceClock();
        var notifier = new CountingNotifier();
        // The first save is the second lane's: the first lane's batch hangs in its publish.
        var store = new Store(1) { FailSaveAt = 1 };
        var publisher = new Publisher { Hold = position => position == 1 ? release.Task : Task.CompletedTask };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 10; }, clock, notifier);
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            await store.WaitForReadsAsync(1);
            var delivered = notifier.Waits;
            store.Add(1);
            notifier.SignalNewMessages();
            await notifier.WaitForWaitsAsync(delivered + 1);
            await clock.WaitForTimerWithinAsync(WakeGrace);
            clock.Advance(WakeGrace);
            await store.WaitForSavesAsync(1);

            delivered = notifier.Waits;
            store.Add(1);
            notifier.SignalNewMessages();
            await notifier.WaitForWaitsAsync(delivered + 1);
            clock.Advance(WakeGrace);
            await Task.Delay(100);
            Assert.Equal(2, store.Reads);
        }
        finally { release.TrySetResult(); }

        // The drain ends with the save's error once the hung batch returns; the worker waits out its error delay, then drains.
        await clock.WaitForTimerWithinAsync(OutboxBackgroundService.GetErrorDelay(1));
        clock.Advance(OutboxBackgroundService.GetErrorDelay(1));
        await store.WaitForCompletedAsync(2);
        await worker.StopAsync(default);
    }

    /// <summary>
    /// A wake that finds every lane busy is not lost: the first lane to come back partial reads once more instead of going
    /// idle, so the row committed with it goes out without another signal.
    /// </summary>
    [Fact]
    public async Task AWakeWhileEveryLaneIsBusy_IsServedWhenALaneFrees()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new Publisher { Hold = _ => release.Task };
        var store = new Store(1);
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 2; });
        var notifier = provider.GetRequiredService<IOutboxNotifier>();
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            // Lane one holds row 1 (partial). A wake starts lane two, which holds row 2 (partial). Both lanes are busy.
            await store.WaitForReadsAsync(1);
            store.Add(1);
            notifier.SignalNewMessages();
            await store.WaitForReadsAsync(2);

            store.Add(1);
            notifier.SignalNewMessages();
            await Task.Delay(200);
            Assert.Equal(2, store.Reads);
        }
        finally { release.TrySetResult(); }

        await store.WaitForCompletedAsync(3);
        await worker.StopAsync(default);
        Assert.Equal(0, store.Remaining);
    }

    [Fact]
    public async Task DispatchWave_WaitsForSiblingAfterBatchFailure()
    {
        var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new Publisher
        {
            Hold = position =>
            {
                if (position == 1)
                    return Task.CompletedTask;

                siblingStarted.SetResult();
                return releaseSibling.Task;
            }
        };
        var store = new Store(2) { FailSaveAt = 1 };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 1; });
        var dispatch = provider.GetRequiredService<OutboxPipeline>().DispatchAsync().AsTask();
        try
        {
            using var patience = new CancellationTokenSource(Patience);
            await siblingStarted.Task.WaitAsync(patience.Token);
            while (!store.Batches.Any(batch => batch.Disposed))
                await Task.Delay(5, patience.Token);

            Assert.False(dispatch.IsCompleted);
        }
        finally
        {
            releaseSibling.SetResult();
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch.WaitAsync(Patience));
        Assert.Equal("database rejected the outcome", error.Message);
        Assert.Equal(2, publisher.Published);
        Assert.All(store.Batches, batch => Assert.True(batch.Disposed));
    }

    [Fact]
    public async Task RetryLane_DrainsDueRows_WhileAFreshBacklogWaits_AndNeverTakesFreshRows()
    {
        var store = new Store(50) { Due = 25 };
        await using var provider = Worker(store, new Publisher(), o => { o.BatchSize = 10; o.RetryPollInterval = TimeSpan.FromMilliseconds(10); });
        var retries = provider.GetServices<IHostedService>().OfType<OutboxRetryService>().Single();

        await retries.StartAsync(default);
        await store.WaitForCompletedAsync(25);
        await retries.StopAsync(default);

        Assert.Equal(0, store.Due);
        Assert.Equal(50, store.Remaining);
    }

    [Fact]
    public async Task RetryLane_SurvivesAFailedBatch_AndKeepsPolling()
    {
        var store = new Store(0) { Due = 20, FailSaveAt = 1 };
        await using var provider = Worker(store, new Publisher(), o => { o.BatchSize = 10; o.RetryPollInterval = TimeSpan.FromMilliseconds(10); });
        var retries = provider.GetServices<IHostedService>().OfType<OutboxRetryService>().Single();

        await retries.StartAsync(default);
        // The first batch's save fails; after the error delay (2 s) the next poll takes the other ten.
        await store.WaitForCompletedAsync(10);
        Assert.False(retries.ExecuteTask!.IsCompleted);
        await retries.StopAsync(default);
    }

    [Fact]
    public async Task Drain_FailedLaneKeepsSiblingOutcomes()
    {
        var store = new Store(10) { FailSaveAt = 3 };
        await using var provider = Worker(store, new Publisher(), o => { o.ConcurrentBatches = 2; o.BatchSize = 1; });

        var result = await provider.GetRequiredService<OutboxPipeline>().DrainAsync(default);

        Assert.IsType<InvalidOperationException>(result.Error);
        Assert.True(result.Result.Acknowledged >= 2, $"Acknowledged {result.Result.Acknowledged}");
    }

    [Theory]
    [InlineData(100, 100, 0, 0, false, true)]
    [InlineData(99, 99, 0, 0, false, false)]
    [InlineData(1, 0, 1, 0, false, true)]
    // Retried rows leave the fresh lane for the due lane, which the retry worker polls.
    [InlineData(1, 0, 0, 1, false, false)]
    // A full batch of them means the lane moved on, so more may wait behind.
    [InlineData(100, 0, 0, 100, false, true)]
    // A full batch that published, failed and released nothing held only rows of unknown types. The next read would return
    // the same rows, so the drain stops instead of reading them in a tight loop; a process that knows the types takes them.
    [InlineData(100, 0, 0, 0, false, false)]
    // An outage is the worker's to wait out, so it does not ask for another read.
    [InlineData(1, 0, 0, 0, true, false)]
    public void MayHaveMore_StopsOnAPartialCleanBatch_AndOnAFullBatchWithoutProgress(
        int acquired, int acknowledged, int released, int retried, bool unavailable, bool expected)
    {
        var result = new OutboxDispatchResult(acquired, acknowledged, retried, released, unavailable);
        Assert.Equal(expected, OutboxPipeline.MayHaveMore(result, 100));
    }

    /// <summary>A batch cut short by the size of its rows counts as full, with the same limit: no progress, no further read.</summary>
    [Theory]
    [InlineData(2, 0, true)]
    [InlineData(0, 2, true)]
    [InlineData(0, 0, false)]
    public void MayHaveMore_AfterABatchCutShort_DependsOnItsProgress(int acknowledged, int retried, bool expected) =>
        Assert.Equal(expected, OutboxPipeline.MayHaveMore(new OutboxDispatchResult(2, acknowledged, retried) { CutShort = true }, 100));

    /// <summary>
    /// Reads that are full or cut short start the free lanes, but not after one whose rows were all released: otherwise each
    /// lane that ends starts another, and the drain reads on for as long as there are such rows.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARelayedDrainOverRowsOfUnknownTypes_EndsAfterAFewReads(bool cutShort)
    {
        var store = new UnknownRowsStore(cutShort);
        var services = new ServiceCollection().AddLogging().AddSingleton<IOutboxStore>(store)
            .AddSingleton<IOutboxPublisher>(new Publisher { UnknownTypeId = 987654 })
            .AddSingleton(Options.Create(new OutboxOptions { BatchSize = cutShort ? 10 : 2, ConcurrentBatches = 2 }))
            .AddSingleton<OutboxDispatcher>().AddSingleton<OutboxPipeline>();
        await using var provider = services.BuildServiceProvider();

        var drained = await provider.GetRequiredService<OutboxPipeline>().DrainAsync(new OutboxWakeRelay(new OutboxNotifier()), default);

        Assert.Null(drained.Error);
        Assert.Equal(0, drained.Result.Retried);
        // One read for each lane, and at most one more for each that was asked for before the first batch ended.
        Assert.InRange(store.Reads, 1, 4);
    }

    /// <summary>Two new rows at every read, each full or cut short; none after a hundred reads, so a drain that loops still ends.</summary>
    private sealed class UnknownRowsStore(bool cutShort) : IOutboxStore
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow.AddMinutes(-5);
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);

        public async ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            var read = Interlocked.Increment(ref _reads);
            await Task.Yield();
            if (read > 100) return new FakeOutboxReadBatch([]);
            return new FakeOutboxReadBatch([Row(2 * read), Row(2 * read + 1)]) { CutShort = cutShort };
        }

        private OutboxStoredMessage Row(int position) => new(OutboxMessageIds.New(_start.AddMilliseconds(position)), 1, new byte[1], 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None);

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    // Default intervals [5 s, 30 s, 2 min, 10 min, 30 min]: 5 attempts. The metric and the RetryAfter handed to the store
    // come from one rule, and the last interval is never waited.
    [Theory]
    [InlineData(0, 5_000)]
    [InlineData(3, 600_000)]
    [InlineData(4, null)]
    [InlineData(9, null)]
    public async Task FailedPublish_HandsTheStoreThePolicyDelay_AndCountsOnlyDeadLetters(int retryCount, int? delayMs)
    {
        using var metric = new Measured("outbox.messages_failed_permanently");
        var store = new Store(1) { RetryCount = retryCount };
        var dispatcher = new OutboxDispatcher(store, new Publisher { Fail = true }, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync();

        var failure = Assert.Single(Assert.Single(store.Batches).Failures!);
        Assert.Equal(retryCount, failure.RetryCount);
        Assert.Equal(delayMs is { } ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null, failure.RetryAfter);
        Assert.Equal(delayMs is null ? 1L : 0L, metric.Total);
    }

    [Fact]
    public void RetryAfter_NIntervalsAllowNAttempts()
    {
        TimeSpan[] intervals = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)];
        Assert.Equal(TimeSpan.FromSeconds(1), OutboxDispatcher.RetryAfter(0, intervals));
        Assert.Equal(TimeSpan.FromSeconds(2), OutboxDispatcher.RetryAfter(1, intervals));
        Assert.Null(OutboxDispatcher.RetryAfter(2, intervals));
        Assert.Null(OutboxDispatcher.RetryAfter(3, intervals));
        Assert.Null(OutboxDispatcher.RetryAfter(0, [TimeSpan.FromSeconds(1)]));
    }

    [Fact]
    public async Task Dispatch_RecordsAcquiredMessagesAndEveryPhaseOfTheTransaction()
    {
        using var acquired = new Measured("outbox.messages_acquired");
        using var read = new Measured("outbox.read_duration");
        using var save = new Measured("outbox.save_duration");
        using var rollback = new Measured("outbox.rollback_duration");
        using var transaction = new Measured("outbox.transaction_duration");
        var dispatcher = new OutboxDispatcher(new Store(2), new Publisher(), Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        Assert.Equal(2, (await dispatcher.DispatchAsync()).Acknowledged);

        Assert.Equal(2, acquired.Total);
        Assert.Equal(1, read.Count);
        Assert.Equal(1, save.Count);
        Assert.Equal(0, rollback.Count);
        Assert.Equal(1, transaction.Count);
    }

    [Fact]
    public async Task EmptyRead_RecordsOnlyTheRead()
    {
        using var acquired = new Measured("outbox.messages_acquired");
        using var read = new Measured("outbox.read_duration");
        using var save = new Measured("outbox.save_duration");
        var dispatcher = new OutboxDispatcher(new Store(0), new Publisher(), Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        Assert.Equal(default, await dispatcher.DispatchAsync());

        Assert.Equal(0, acquired.Count);
        Assert.Equal(1, read.Count);
        Assert.Equal(0, save.Count);
    }

    [Fact]
    public async Task OnlyFailures_StillSaveInOneCommit()
    {
        using var save = new Measured("outbox.save_duration");
        using var retried = new Measured("outbox.messages_retried");
        var store = new Store(2);
        var dispatcher = new OutboxDispatcher(store, new Publisher { Fail = true }, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        Assert.Equal(2, (await dispatcher.DispatchAsync()).Retried);

        Assert.Equal(1, save.Count);
        Assert.Equal(2, retried.Total);
        var batch = Assert.Single(store.Batches);
        Assert.Empty(batch.Confirmed!);
        Assert.Equal(2, batch.Failures!.Length);
    }

    /// <summary>The store's Retried counts both failures; the retry counter counts only the one that waits for another attempt.</summary>
    [Fact]
    public async Task DeadLetteredFailure_IsCountedAsFailedPermanently_NotAsRetried()
    {
        using var retried = new Measured("outbox.messages_retried");
        using var deadLettered = new Measured("outbox.messages_failed_permanently");
        var store = new Store(2);
        var publisher = new Publisher { Fail = true, RejectAt = position => position == 1 };
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        Assert.Equal(2, (await dispatcher.DispatchAsync()).Retried);

        Assert.Equal(1, retried.Total);
        Assert.Equal(1, deadLettered.Total);
        var failures = Assert.Single(store.Batches).Failures!;
        Assert.Single(failures, failure => failure.RetryAfter is null);
        Assert.Single(failures, failure => failure.RetryAfter is not null);
    }

    [Fact]
    public async Task UnknownType_IsCountedAndReleasedWithoutARetry_AndLeavesNoWorkBehind()
    {
        using var unknown = new Measured("outbox.unknown_type");
        var store = new Store(2);
        var dispatcher = new OutboxDispatcher(store, new Publisher { UnknownTypeId = 987654 }, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        var result = await dispatcher.DispatchAsync();

        Assert.Equal(new OutboxDispatchResult(2, 0, 0, 0, false), result);
        Assert.False(OutboxPipeline.MayHaveMore(result, new OutboxOptions().BatchSize));
        Assert.Equal(2, unknown.Total);
        var batch = Assert.Single(store.Batches);
        Assert.Empty(batch.Confirmed!);
        Assert.Empty(batch.Failures!);
    }

    [Fact]
    public async Task MassTransitPublisher_ReportsUnknownType_ForAnUnregisteredTypeId()
    {
        var publisher = new MassTransitOutboxPublisher(null!, null!);
        var message = new OutboxStoredMessage(Guid.NewGuid(), 987654, new byte[8], 0, OutboxContentFormat.Raw, OutboxContentEncoding.None);

        Assert.Equal(OutboxPublishStatus.UnknownType, (await publisher.PublishAsync(message)).Status);
    }

    [Fact]
    public async Task FailedSave_Throws_RecordsARollback_AndCountsNothingAsRetried()
    {
        using var rollback = new Measured("outbox.rollback_duration");
        using var retried = new Measured("outbox.messages_retried");
        var store = new Store(1) { FailSaveAt = 1 };
        var dispatcher = new OutboxDispatcher(store, new Publisher { Fail = true }, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await dispatcher.DispatchAsync());

        Assert.Equal(1, rollback.Count);
        Assert.Equal(0, retried.Total);
        Assert.True(Assert.Single(store.Batches).Disposed);
    }

    private static readonly TimeSpan WakeGrace = TimeSpan.FromMilliseconds(50);

    private static ServiceProvider Worker(Store store, Publisher publisher, Action<OutboxOptions>? configure = null,
        TimeProvider? clock = null, IOutboxNotifier? notifier = null, ILoggerProvider? logging = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            if (logging is null) return;
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(logging);
        });
        services.AddSingleton<IOutboxStore>(store);
        services.AddSingleton<IOutboxPublisher>(publisher);
        if (clock is not null) services.AddSingleton(clock);
        if (notifier is not null) services.AddSingleton(notifier);
        services.AddOutboxDispatcher();
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o => { o.PollInterval = TimeSpan.FromHours(1); o.PublishBatchTimeout = TimeSpan.FromMinutes(1); configure?.Invoke(o); });
        return services.BuildServiceProvider();
    }

    /// <summary>Counts the worker's "drain completed" lines, one per drain.</summary>
    private sealed class DrainCounter : ILoggerProvider, ILogger
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "LogIterationCompleted") Interlocked.Increment(ref _count);
        }
    }

    /// <summary>The default notifier, counting the waits the worker or its relay starts, and able to fail them.</summary>
    private sealed class CountingNotifier : IOutboxNotifier
    {
        private readonly OutboxNotifier _inner = new();
        private readonly TaskCompletionSource _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waits;
        public int Waits => Volatile.Read(ref _waits);

        public void SignalNewMessages() => _inner.SignalNewMessages();
        public void Fail(Exception failure) => _failed.TrySetException(failure);

        public async ValueTask WaitAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _waits);
            var wait = _inner.WaitAsync(ct).AsTask();
            await (await Task.WhenAny(_failed.Task, wait));
        }

        public async Task WaitForWaitsAsync(int count)
        {
            using var patience = new CancellationTokenSource(Patience);
            while (Waits < count) await Task.Delay(5, patience.Token);
        }
    }

    /// <summary>A clock the test moves: timestamps and timers only, which is all the drain's wake grace and the worker's delays use.</summary>
    private sealed class GraceClock : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ClockTimer> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_lock) return _ticks;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ClockTimer(this, callback, state);
            lock (_lock) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            ClockTimer[] due;
            lock (_lock)
            {
                _ticks += by.Ticks;
                due = [.. _timers.Where(timer => timer.Due <= _ticks)];
                foreach (var timer in due) timer.Due = null;
            }
            foreach (var timer in due) timer.Fire();
        }

        /// <summary>Waits until some timer is set to fire within <paramref name="within"/> of the clock's time.</summary>
        public async Task WaitForTimerWithinAsync(TimeSpan within)
        {
            using var patience = new CancellationTokenSource(Patience);
            while (true)
            {
                lock (_lock)
                {
                    if (_timers.Exists(timer => timer.Due <= _ticks + within.Ticks)) return;
                }
                await Task.Delay(5, patience.Token);
            }
        }

        private sealed class ClockTimer(GraceClock clock, TimerCallback callback, object? state) : ITimer
        {
            public long? Due { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._lock) Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._ticks + dueTime.Ticks;
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (clock._lock)
                {
                    Due = null;
                    clock._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Measured : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _total;
        private long _count;
        public long Total => Interlocked.Read(ref _total);
        public long Count => Interlocked.Read(ref _count);

        public Measured(string instrument)
        {
            _listener.InstrumentPublished = (published, listener) =>
            {
                if (published.Name == instrument) listener.EnableMeasurementEvents(published);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => { Interlocked.Add(ref _total, value); Interlocked.Increment(ref _count); });
            _listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref _count));
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class Publisher : IOutboxPublisher
    {
        private int _position;
        private int _published;
        public Func<int, Task>? Hold { get; init; }
        public bool Fail { get; init; }
        public int? UnknownTypeId { get; init; }
        /// <summary>Publications at these positions (from 1) report that they were never sent.</summary>
        public Func<int, bool>? NotSentAt { get; init; }
        /// <summary>Publications at these positions (from 1) are rejected, which dead-letters them.</summary>
        public Func<int, bool>? RejectAt { get; init; }
        /// <summary>Holds each row the store marked until this task completes.</summary>
        public Task? HoldMarked { get; init; }
        public int Published => Volatile.Read(ref _published);
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Completes when a publish waits on <see cref="HoldMarked"/>.</summary>
        public Task WaitForHeldAsync() => _held.Task.WaitAsync(Patience);

        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var position = Interlocked.Increment(ref _position);
            if (RejectAt?.Invoke(position) == true) return OutboxPublishResult.Rejected("rejected for good");
            if (Fail) throw new InvalidOperationException("rejected");
            if (UnknownTypeId is not null) return OutboxPublishResult.UnknownType;
            if (NotSentAt?.Invoke(position) == true) return OutboxPublishResult.NotSent;
            if (Hold is not null) await Hold(position);
            if (HoldMarked is not null && message.Content.Span[0] == 1)
            {
                _held.TrySetResult();
                await HoldMarked.WaitAsync(ct);
            }
            await Task.Yield();
            Interlocked.Increment(ref _published);
            return OutboxPublishResult.Published;
        }
    }

    private sealed class Store(int initial) : IOutboxStore
    {
        private int _remaining = initial;
        private int _due;
        private int _reads;
        private int _emptyReads;
        private int _completed;
        private int _saves;
        public int RetryCount { get; init; }
        public int FailSaveAt { get; init; }
        /// <summary>The read that finds this many rows left marks its first row (content byte 1), so it is one known batch.</summary>
        public int MarkFirstRowWhenRemaining { get; init; } = -1;
        public int Reads => Volatile.Read(ref _reads);
        /// <summary>Reads that found no row.</summary>
        public int EmptyReads => Volatile.Read(ref _emptyReads);
        public int Remaining => Volatile.Read(ref _remaining);
        /// <summary>
        /// Rows a save neither completed nor failed come back first at the next fresh read, as a database's would; rows get
        /// time-ordered ids, so those come back in id order before newer ones.
        /// </summary>
        public bool ReleasedComeBack { get; init; }
        /// <summary>Gives the rows ids of this age; null gives random ids.</summary>
        public TimeSpan? IdAge { get; init; }
        private readonly ConcurrentQueue<OutboxStoredMessage> _released = new();
        /// <summary>Rows only the due lane hands out.</summary>
        public int Due { get => Volatile.Read(ref _due); init => _due = value; }
        public ConcurrentQueue<FakeOutboxReadBatch> Batches { get; } = new();

        public void Add(int count) => Interlocked.Add(ref _remaining, count);
        public void ResetReads() => Interlocked.Exchange(ref _reads, 0);

        public async Task WaitForReadsAsync(int count)
        {
            using var patience = new CancellationTokenSource(Patience);
            while (Reads < count) await Task.Delay(5, patience.Token);
        }

        public async Task WaitForSavesAsync(int count)
        {
            using var patience = new CancellationTokenSource(Patience);
            while (Volatile.Read(ref _saves) < count) await Task.Delay(5, patience.Token);
        }

        public async Task WaitForCompletedAsync(int count)
        {
            using var patience = new CancellationTokenSource(Patience);
            while (Volatile.Read(ref _completed) < count) await Task.Delay(5, patience.Token);
        }

        /// <summary>Waits until no read has started for 100 ms.</summary>
        public async Task WaitForQuietReadsAsync()
        {
            using var patience = new CancellationTokenSource(Patience);
            var quiet = TimeSpan.FromMilliseconds(100);
            var reads = Reads;
            var since = TimeProvider.System.GetTimestamp();
            while (TimeProvider.System.GetElapsedTime(since) < quiet)
            {
                await Task.Delay(5, patience.Token);
                if (Reads == reads) continue;
                reads = Reads;
                since = TimeProvider.System.GetTimestamp();
            }
        }

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            ref var rowsLeft = ref lane == OutboxReadLane.Due ? ref _due : ref _remaining;
            var back = new List<OutboxStoredMessage>();
            while (lane == OutboxReadLane.Fresh && back.Count < batchSize && _released.TryDequeue(out var row)) back.Add(row);
            batchSize -= back.Count;
            int take, remaining;
            while (true)
            {
                remaining = Volatile.Read(ref rowsLeft);
                take = Math.Min(remaining, batchSize);
                if (Interlocked.CompareExchange(ref rowsLeft, remaining - take, remaining) == remaining) break;
            }
            if (take == 0) Interlocked.Increment(ref _emptyReads);
            var rows = new OutboxStoredMessage[back.Count + take];
            back.CopyTo(rows);
            for (var i = 0; i < take; i++)
            {
                var content = new byte[8];
                if (i == 0 && remaining == MarkFirstRowWhenRemaining) content[0] = 1;
                rows[back.Count + i] = new OutboxStoredMessage(IdAge is { } age ? OutboxMessageIds.New(DateTimeOffset.UtcNow - age) : ReleasedComeBack ? OutboxMessageIds.New() : Guid.NewGuid(), 1, content,
                    RetryCount, OutboxContentFormat.Raw, OutboxContentEncoding.None);
            }
            var batch = new FakeOutboxReadBatch(rows, (saved, _) =>
            {
                if (Interlocked.Increment(ref _saves) == FailSaveAt) throw new InvalidOperationException("database rejected the outcome");
                Interlocked.Add(ref _completed, saved.Confirmed!.Length);
                if (ReleasedComeBack)
                {
                    foreach (var row in rows)
                    {
                        if (!saved.Confirmed!.Contains(row.Id) && !saved.Failures!.Any(failure => failure.Id == row.Id)) _released.Enqueue(row);
                    }
                }
                return ValueTask.CompletedTask;
            });
            Batches.Enqueue(batch);
            return ValueTask.FromResult<IOutboxReadBatch>(batch);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => ValueTask.FromResult<IReadOnlyList<OutboxDeadLetter>>([]);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => ValueTask.FromResult(0);
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => default;
    }
}
