using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxDrainAndMetricsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public void SingleDispatcherRegistration_IsRejected()
    {
        using var source = NpgsqlDataSource.Create("Host=unused");
        var services = new ServiceCollection();

        var error = Assert.Throws<ArgumentException>(() => services.AddNpgsqlOutboxServices(source, singleDispatcher: true));

        Assert.Equal("singleDispatcher", error.ParamName);
        Assert.Empty(services);
    }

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
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = concurrentBatches; o.OutboxProcessorBatchSize = 10; o.OutboxProcessorMaxParalleism = 8; });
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
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.OutboxProcessorBatchSize = 1; });
        var drain = provider.GetRequiredService<OutboxPipeline>().DrainAsync(default);

        // A wave barrier would stop at the first wave containing the held message.
        await store.WaitForCompletedAsync(19);
        Assert.False(drain.IsCompleted);
        release.SetResult();

        Assert.Equal(20, (await drain).Result.Acknowledged);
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
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = 2; o.OutboxProcessorBatchSize = 1; });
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
        await using var provider = Worker(store, new Publisher(), o => { o.OutboxProcessorBatchSize = 10; o.RetryPollInterval = TimeSpan.FromMilliseconds(10); });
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
        await using var provider = Worker(store, new Publisher(), o => { o.OutboxProcessorBatchSize = 10; o.RetryPollInterval = TimeSpan.FromMilliseconds(10); });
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
        await using var provider = Worker(store, new Publisher(), o => { o.ConcurrentBatches = 2; o.OutboxProcessorBatchSize = 1; });

        var result = await provider.GetRequiredService<OutboxPipeline>().DrainAsync(default);

        Assert.IsType<InvalidOperationException>(result.Error);
        Assert.True(result.Result.Acknowledged >= 2, $"Acknowledged {result.Result.Acknowledged}");
    }

    [Theory]
    [InlineData(100, 0, 0, false, true)]
    [InlineData(99, 0, 0, false, false)]
    [InlineData(1, 1, 0, false, true)]
    // Retried rows leave the fresh lane for the due lane, which the retry worker polls.
    [InlineData(1, 0, 1, false, false)]
    // An outage is the worker's to wait out, so it does not ask for another read.
    [InlineData(1, 0, 0, true, false)]
    public void MayHaveMore_StopsOnlyOnAPartialCleanBatch(int acquired, int released, int retried, bool unavailable, bool expected)
    {
        var result = new OutboxDispatchResult(acquired, 0, retried, released, unavailable);
        Assert.Equal(expected, OutboxPipeline.MayHaveMore(result, 100));
    }

    [Theory]
    [InlineData("{\"a\":1}", "application/json")]
    [InlineData("[1]", "application/json")]
    [InlineData("PBOXMPK\0", "application/octet-stream")]
    [InlineData("", "application/octet-stream")]
    public void UnconfiguredContentType_DoesNotCallBinaryJson(string body, string expected) =>
        Assert.Equal(expected, RabbitMqOutboxPublisher.UnconfiguredContentType(System.Text.Encoding.UTF8.GetBytes(body)));

    [Theory]
    [InlineData(4, 1)]
    [InlineData(3, 0)]
    public async Task FailedPublish_CountsOnlyExhaustedMessagesAsPermanentFailures(int retryCount, long expected)
    {
        using var metric = new Measured("outbox.messages_failed_permanently");
        var store = new Store(1) { RetryCount = retryCount };
        var dispatcher = new OutboxDispatcher(store, new Publisher { Fail = true }, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync();

        Assert.Equal(expected, metric.Total);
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
        Assert.False(OutboxPipeline.MayHaveMore(result, new OutboxOptions().OutboxProcessorBatchSize));
        Assert.Equal(2, unknown.Total);
        var batch = Assert.Single(store.Batches);
        Assert.Empty(batch.Confirmed!);
        Assert.Empty(batch.Failures!);
    }

    [Fact]
    public void MassTransitPublisher_ThrowsUnknownType_ForAnUnregisteredTypeId()
    {
        var publisher = new MassTransitOutboxPublisher(null!, null!);
        var message = new OutboxStoredMessage(Guid.NewGuid(), 987654, new byte[8], 0);

        var error = Assert.Throws<OutboxUnknownMessageTypeException>(() => { _ = publisher.PublishAsync(message); });

        Assert.Equal(987654, error.TypeId);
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
        services.Configure<OutboxOptions>(o => { o.OutboxProcessorFrequencySeconds = 3600; o.PublishBatchTimeout = TimeSpan.FromMinutes(1); configure?.Invoke(o); });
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
        public int Published => Volatile.Read(ref _published);

        public async ValueTask PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var position = Interlocked.Increment(ref _position);
            if (Fail) throw new InvalidOperationException("rejected");
            if (UnknownTypeId is { } typeId) throw new OutboxUnknownMessageTypeException(typeId);
            if (Hold is not null) await Hold(position);
            await Task.Yield();
            Interlocked.Increment(ref _published);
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
            int take;
            while (true)
            {
                var remaining = Volatile.Read(ref rowsLeft);
                take = Math.Min(remaining, batchSize);
                if (Interlocked.CompareExchange(ref rowsLeft, remaining - take, remaining) == remaining) break;
            }
            var rows = new OutboxStoredMessage[take];
            for (var i = 0; i < take; i++) rows[i] = new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[8], RetryCount);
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
        public ValueTask<DateTime?> GetOldestPendingAsync(CancellationToken ct = default) => ValueTask.FromResult<DateTime?>(null);
    }
}
