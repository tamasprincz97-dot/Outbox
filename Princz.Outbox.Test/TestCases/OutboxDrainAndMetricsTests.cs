using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
            Assert.Equal(3, store.Reads);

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
    /// Full batches of rows this process cannot publish make no progress, and a drain stops on them instead of reading them in
    /// a tight loop. A full read fills the free slots before its publish, so after one wave of reads that made no progress the
    /// drain stops fanning out on full reads until a batch makes progress again.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task FullBatchesOfUnknownTypes_AreNotReadInALoop(int concurrentBatches)
    {
        var store = new Store(100_000);
        await using var provider = Worker(store, new Publisher { UnknownTypeId = 1 }, o => { o.ConcurrentBatches = concurrentBatches; o.BatchSize = 10; });
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        await store.WaitForReadsAsync(1);
        await Task.Delay(500);
        await worker.StopAsync(default);

        // The startup wake reads one wave at most: the first read, and the lanes its full read started.
        Assert.InRange(store.Reads, 1, concurrentBatches);
    }

    /// <summary>
    /// Wakes that arrive while a lane runs wait a short grace for a lane to free before a free slot serves them, so commits
    /// that come close together still share a read instead of costing one read each.
    /// </summary>
    [Fact]
    public async Task WakesCloseTogetherDuringAHang_ShareARead()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store(1);
        var publisher = new Publisher { Hold = position => position == 1 ? release.Task : Task.CompletedTask };
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.BatchSize = 10; });
        var notifier = provider.GetRequiredService<IOutboxNotifier>();
        var worker = provider.GetServices<IHostedService>().OfType<OutboxBackgroundService>().Single();
        await worker.StartAsync(default);
        try
        {
            await store.WaitForReadsAsync(1);
            for (var i = 0; i < 4; i++)
            {
                store.Add(1);
                notifier.SignalNewMessages();
                await Task.Delay(20);
            }
            await store.WaitForCompletedAsync(4);
            // Commits 20 ms apart fall within the grace: they share at most two reads after the first, not one read each.
            Assert.InRange(store.Reads, 2, 3);
        }
        finally { release.TrySetResult(); }

        await store.WaitForCompletedAsync(5);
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

    private static ServiceProvider Worker(Store store, Publisher publisher, Action<OutboxOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxStore>(store);
        services.AddSingleton<IOutboxPublisher>(publisher);
        services.AddOutboxDispatcher();
        services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o => { o.PollInterval = TimeSpan.FromHours(1); o.PublishBatchTimeout = TimeSpan.FromMinutes(1); configure?.Invoke(o); });
        return services.BuildServiceProvider();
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
        /// <summary>Holds each row the store marked until this task completes.</summary>
        public Task? HoldMarked { get; init; }
        public int Published => Volatile.Read(ref _published);

        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var position = Interlocked.Increment(ref _position);
            if (Fail) throw new InvalidOperationException("rejected");
            if (UnknownTypeId is not null) return OutboxPublishResult.UnknownType;
            if (Hold is not null) await Hold(position);
            if (HoldMarked is not null && message.Content.Span[0] == 1) await HoldMarked.WaitAsync(ct);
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
        private int _completed;
        private int _saves;
        public int RetryCount { get; init; }
        public int FailSaveAt { get; init; }
        /// <summary>The read that finds this many rows left marks its first row (content byte 1), so it is one known batch.</summary>
        public int MarkFirstRowWhenRemaining { get; init; } = -1;
        public int Reads => Volatile.Read(ref _reads);
        public int Remaining => Volatile.Read(ref _remaining);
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

        public async Task WaitForCompletedAsync(int count)
        {
            using var patience = new CancellationTokenSource(Patience);
            while (Volatile.Read(ref _completed) < count) await Task.Delay(5, patience.Token);
        }

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            ref var rowsLeft = ref lane == OutboxReadLane.Due ? ref _due : ref _remaining;
            int take, remaining;
            while (true)
            {
                remaining = Volatile.Read(ref rowsLeft);
                take = Math.Min(remaining, batchSize);
                if (Interlocked.CompareExchange(ref rowsLeft, remaining - take, remaining) == remaining) break;
            }
            var rows = new OutboxStoredMessage[take];
            for (var i = 0; i < take; i++)
            {
                var content = new byte[8];
                if (i == 0 && remaining == MarkFirstRowWhenRemaining) content[0] = 1;
                rows[i] = new OutboxStoredMessage(Guid.NewGuid(), 1, content, RetryCount, OutboxContentFormat.Raw, OutboxContentEncoding.None);
            }
            var batch = new FakeOutboxReadBatch(rows, (saved, _) =>
            {
                if (Interlocked.Increment(ref _saves) == FailSaveAt) throw new InvalidOperationException("database rejected the outcome");
                Interlocked.Add(ref _completed, saved.Confirmed!.Length);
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
