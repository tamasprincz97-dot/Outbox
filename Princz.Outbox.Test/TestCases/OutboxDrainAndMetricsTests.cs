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
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxDrainAndMetricsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public void SingleDispatcherRegistration_StillValidatesEveryOption()
    {
        using var source = NpgsqlDataSource.Create("Host=unused");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNpgsqlOutboxServices(source, singleDispatcher: true);
        services.Configure<OutboxOptions>(o => o.RetryIntervals = []);
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxOptions>>().Value);
        Assert.Contains(nameof(OutboxOptions.RetryIntervals), error.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task OneMessageOnAnIdleWorker_CostsOneClaim(int concurrentBatches)
    {
        var store = new Store(0);
        await using var provider = Worker(store, new Publisher(), o => o.ConcurrentBatches = concurrentBatches);
        var worker = provider.GetServices<IHostedService>().Single();
        await worker.StartAsync(default);
        await store.WaitForClaimsAsync(1);
        await Task.Delay(100);
        store.ResetClaims();

        store.Add(1);
        provider.GetRequiredService<IOutboxNotifier>().SignalNewMessages();
        await store.WaitForCompletedAsync(1);
        await Task.Delay(200);
        await worker.StopAsync(default);

        Assert.Equal(1, store.Claims);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Backlog_DrainsWithoutAnotherSignal(int concurrentBatches)
    {
        var store = new Store(1050);
        var publisher = new Publisher();
        await using var provider = Worker(store, publisher, o => { o.ConcurrentBatches = concurrentBatches; o.OutboxProcessorBatchSize = 10; o.OutboxProcessorMaxParalleism = 8; });
        var worker = provider.GetServices<IHostedService>().Single();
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
        var drain = provider.GetRequiredService<OutboxPipeline>().DrainAsync("i", default);

        // A wave barrier would stop at the first wave containing the held message.
        await store.WaitForCompletedAsync(19);
        Assert.False(drain.IsCompleted);
        release.SetResult();

        Assert.Equal(20, (await drain).Result.Acknowledged);
    }

    [Fact]
    public async Task Drain_FailedLaneKeepsSiblingOutcomes()
    {
        var store = new Store(10) { FailCompleteAt = 3 };
        await using var provider = Worker(store, new Publisher(), o => { o.ConcurrentBatches = 2; o.OutboxProcessorBatchSize = 1; });

        var result = await provider.GetRequiredService<OutboxPipeline>().DrainAsync("i", default);

        Assert.IsType<InvalidOperationException>(result.Error);
        Assert.True(result.Result.Acknowledged >= 2, $"Acknowledged {result.Result.Acknowledged}");
    }

    [Fact]
    public void QueuedBatch_KeepsWorkerLooping()
    {
        var queue = new OutboxCommittedBatchQueue(Options.Create(new OutboxOptions()));
        queue.TryRead(out _, afterPolling: true);
        var partial = new OutboxDispatchResult(1, 1, 1, 0, 0);
        Assert.False(OutboxPipeline.MayHaveMore(partial, 100, queue));

        queue.TryReserve(1, 1)!.Enqueue(OutboxMessageBatch.CopyFrom(Row(0)), "commit/a", 0);

        Assert.True(OutboxPipeline.MayHaveMore(partial, 100, queue));
    }

    [Theory]
    [InlineData(100, 0, 0, false, true)]
    [InlineData(99, 0, 0, false, false)]
    [InlineData(1, 1, 0, false, true)]
    [InlineData(1, 0, 1, false, true)]
    [InlineData(1, 0, 0, true, true)]
    public void MayHaveMore_StopsOnlyOnAPartialCleanBatch(int acquired, int released, int retried, bool unavailable, bool expected)
    {
        var result = new OutboxDispatchResult(acquired, 0, 0, retried, 0, released, unavailable);
        Assert.Equal(expected, OutboxPipeline.MayHaveMore(result, 100, null));
    }

    [Fact]
    public async Task WorkerStop_StopsNewSavesTakingLeases()
    {
        var store = new Store(0);
        await using var provider = Worker(store, new Publisher(), registerQueue: true);
        var queue = provider.GetRequiredService<OutboxCommittedBatchQueue>();
        var worker = provider.GetServices<IHostedService>().Single();
        await worker.StartAsync(default);
        await store.WaitForClaimsAsync(1);
        queue.TryReserve(1, 1)!.Dispose();

        await worker.StopAsync(default);

        Assert.Null(queue.TryReserve(1, 1));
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

        await dispatcher.DispatchAsync("i");

        Assert.Equal(expected, metric.Total);
    }

    [Fact]
    public async Task QueueHit_RecordsNoClaimDuration()
    {
        using var metric = new Measured("outbox.claim_duration");
        var options = Options.Create(new OutboxOptions());
        var queue = new OutboxCommittedBatchQueue(options);
        queue.TryRead(out _, afterPolling: true);
        queue.TryReserve(1, 1)!.Enqueue(OutboxMessageBatch.CopyFrom(Row(0)), "commit/a", System.Diagnostics.Stopwatch.GetTimestamp());
        var dispatcher = new OutboxDispatcher(new Store(0), new Publisher(), options, NullLogger<OutboxDispatcher>.Instance, queue);

        Assert.Equal(1, (await dispatcher.DispatchAsync("i")).Acquired);

        Assert.Equal(0, metric.Count);
    }

    [Fact]
    public async Task NothingToComplete_RecordsNoCompleteDuration()
    {
        using var metric = new Measured("outbox.complete_duration");
        var dispatcher = new OutboxDispatcher(new Store(1), new Publisher { Fail = true }, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync("i");

        Assert.Equal(0, metric.Count);
    }

    [Fact]
    public async Task AgedClaim_RenewsWithTheBatchIds()
    {
        var store = new Store(2);
        var options = Options.Create(new OutboxOptions { LeaseDuration = TimeSpan.Zero + TimeSpan.FromTicks(1) });
        var dispatcher = new OutboxDispatcher(store, new Publisher(), options, NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync("i");

        Assert.True(store.RenewedByIds > 0);
        Assert.Equal(0, store.RenewedByToken);
    }

    private static OutboxLeasedMessage[] Row(int retryCount) => [new(Guid.NewGuid(), 1, new byte[8], retryCount)];

    private static ServiceProvider Worker(Store store, Publisher publisher, Action<OutboxOptions>? configure = null, bool registerQueue = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxStore>(store);
        services.AddSingleton<IOutboxPublisher>(publisher);
        if (registerQueue) services.AddSingleton<OutboxCommittedBatchQueue>();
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
        public int Published => Volatile.Read(ref _published);

        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            var position = Interlocked.Increment(ref _position);
            if (Fail) throw new InvalidOperationException("rejected");
            if (Hold is not null) await Hold(position);
            await Task.Yield();
            Interlocked.Increment(ref _published);
        }
    }

    private sealed class Store(int initial) : IOutboxStore
    {
        private int _remaining = initial;
        private int _claims;
        private int _completed;
        private int _completeCalls;
        private int _renewedByIds;
        private int _renewedByToken;
        public int RetryCount { get; init; }
        public int FailCompleteAt { get; init; }
        public int Claims => Volatile.Read(ref _claims);
        public int RenewedByIds => Volatile.Read(ref _renewedByIds);
        public int RenewedByToken => Volatile.Read(ref _renewedByToken);

        public void Add(int count) => Interlocked.Add(ref _remaining, count);
        public void ResetClaims() => Interlocked.Exchange(ref _claims, 0);

        public async Task WaitForClaimsAsync(int count)
        {
            using var patience = new CancellationTokenSource(Patience);
            while (Claims < count) await Task.Delay(5, patience.Token);
        }

        public async Task WaitForCompletedAsync(int count)
        {
            using var patience = new CancellationTokenSource(Patience);
            while (Volatile.Read(ref _completed) < count) await Task.Delay(5, patience.Token);
        }

        public ValueTask<OutboxMessageBatch> ClaimAsync(int batchSize, string token, TimeSpan lease, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _claims);
            int take;
            while (true)
            {
                var remaining = Volatile.Read(ref _remaining);
                take = Math.Min(remaining, batchSize);
                if (Interlocked.CompareExchange(ref _remaining, remaining - take, remaining) == remaining) break;
            }
            var rows = new OutboxLeasedMessage[take];
            for (var i = 0; i < take; i++) rows[i] = new OutboxLeasedMessage(Guid.NewGuid(), 1, new byte[8], RetryCount);
            return ValueTask.FromResult(OutboxMessageBatch.CopyFrom(rows));
        }

        public ValueTask<int> CompleteAsync(ReadOnlyMemory<Guid> ids, string token, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _completeCalls) == FailCompleteAt) throw new InvalidOperationException("database rejected the outcome");
            Interlocked.Add(ref _completed, ids.Length);
            return ValueTask.FromResult(ids.Length);
        }

        public ValueTask<int> RetryAsync(ReadOnlyMemory<OutboxRetry> failures, string token, TimeSpan[] intervals, CancellationToken ct = default) => ValueTask.FromResult(failures.Length);

        public ValueTask<int> RenewAsync(string token, TimeSpan lease, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _renewedByToken);
            return ValueTask.FromResult(0);
        }

        public ValueTask<int> RenewAsync(ReadOnlyMemory<Guid> ids, string token, TimeSpan lease, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _renewedByIds);
            return ValueTask.FromResult(ids.Length);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => ValueTask.FromResult<IReadOnlyList<OutboxDeadLetter>>([]);
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => ValueTask.FromResult(0);
    }
}
