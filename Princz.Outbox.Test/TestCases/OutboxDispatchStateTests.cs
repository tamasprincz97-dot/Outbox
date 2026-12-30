using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>What the pipeline and the worker write to <see cref="OutboxDispatchState"/>, which the health checks read.</summary>
public class OutboxDispatchStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FreshDispatch_RecordsEachBatchStart()
    {
        var clock = new SettableClock(T0);
        await using var services = Services(new MemoryOutboxStore(1), new ScriptedPublisher(), clock);
        var state = services.GetRequiredService<OutboxDispatchState>();
        var pipeline = services.GetRequiredService<OutboxPipeline>();

        await pipeline.DispatchAsync();
        Assert.Equal(T0, state.LastFreshBatchStartedAt);

        clock.Now = T0.AddSeconds(7);
        await pipeline.DispatchAsync();
        Assert.Equal(T0.AddSeconds(7), state.LastFreshBatchStartedAt);
    }

    /// <summary>Every read comes back full, so the drain starts its lanes; the clock moves on with each read.</summary>
    [Fact]
    public async Task DrainLanes_RecordTheirBatchStarts()
    {
        var clock = new SettableClock(T0);
        var store = new ChainingStore(clock, rows: 2);
        await using var services = DrainServices(store, clock, o => o.ConcurrentBatches = 4);
        var pipeline = services.GetRequiredService<OutboxPipeline>();
        pipeline.DrainRowLimit = 8;

        await pipeline.DrainAsync(CancellationToken.None);
        Assert.True(store.Reads > 1);
        Assert.True(services.GetRequiredService<OutboxDispatchState>().LastFreshBatchStartedAt > T0);
    }

    /// <summary>
    /// One lane with ClaimWithSave: the first read at T0 (clock to T0+1 s), the lane's read at T0+1 s (to T0+2 s), whose save
    /// claims the next batch (to T0+3 s), which starts without a read at T0+3 s and reaches the row limit.
    /// </summary>
    [Fact]
    public async Task ChainedBatch_RecordsItsStart()
    {
        var clock = new SettableClock(T0);
        var store = new ChainingStore(clock, rows: 2);
        await using var services = DrainServices(store, clock, o => o.ClaimWithSave = true);
        var pipeline = services.GetRequiredService<OutboxPipeline>();
        pipeline.DrainRowLimit = 6;

        await pipeline.DrainAsync(CancellationToken.None);
        Assert.Equal(2, store.Reads);
        Assert.True(store.Chained >= 1);
        Assert.Equal(T0.AddSeconds(3), services.GetRequiredService<OutboxDispatchState>().LastFreshBatchStartedAt);
    }

    [Fact]
    public async Task RetryLaneDispatch_LeavesTheFreshBatchStartAlone()
    {
        await using var services = Services(new MemoryOutboxStore(1), new ScriptedPublisher(), new SettableClock(T0));
        await services.GetRequiredService<OutboxPipeline>().RunBatchAsync(OutboxReadLane.Due, default);
        Assert.Null(services.GetRequiredService<OutboxDispatchState>().LastFreshBatchStartedAt);
    }

    [Fact]
    public async Task EmptyFreshDispatch_StillRecordsTheStart()
    {
        await using var services = Services(new MemoryOutboxStore(0), new ScriptedPublisher(), new SettableClock(T0));
        await services.GetRequiredService<OutboxPipeline>().DispatchAsync();
        Assert.Equal(T0, services.GetRequiredService<OutboxDispatchState>().LastFreshBatchStartedAt);
    }

    [Fact]
    public async Task AFailingDispatcherResolve_StillRecordsTheStart()
    {
        var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(new SettableClock(T0))
            .AddSingleton<OutboxDispatcher>(_ => throw new InvalidOperationException("broker not reachable yet"))
            .AddOutboxDispatcher().BuildServiceProvider();
        await using var _ = services;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await services.GetRequiredService<OutboxPipeline>().DispatchAsync());
        Assert.Equal(T0, services.GetRequiredService<OutboxDispatchState>().LastFreshBatchStartedAt);
    }

    [Fact]
    public async Task HandBuiltDispatcher_StillMovesTheFreshBatchStart()
    {
        var state = new OutboxDispatchState();
        var store = new ScriptedStore(state);
        var publisher = new ScriptedPublisher();
        // Registered before AddOutboxDispatcher, so its TryAdd keeps this one, which knows nothing of the state.
        await RunWorkerUntilAsync(store, publisher, state, () => state.LastFreshBatchStartedAt is not null && store.Reads >= 1,
            services => services.AddSingleton(_ => new OutboxDispatcher(store, publisher, Options.Create(new OutboxOptions()),
                NullLogger<OutboxDispatcher>.Instance)));
        Assert.NotNull(state.LastFreshBatchStartedAt);
    }

    [Fact]
    public async Task Outage_SetsSinceOnce_AndARecoveryClearsIt()
    {
        var state = new OutboxDispatchState();
        // Two drains in outage (1 s, then 2 s of pause), then one that publishes.
        var publisher = new ScriptedPublisher(outages: 2);
        var store = new ScriptedStore(state);
        await RunWorkerUntilAsync(store, publisher, state, () => store.Reads >= 3 && state.OutageSince is null);

        Assert.Null(store.OutageSinceAtRead[0]);
        Assert.NotNull(store.OutageSinceAtRead[1]);
        Assert.Equal(store.OutageSinceAtRead[1], store.OutageSinceAtRead[2]);
        Assert.Null(state.OutageSince);
    }

    [Fact]
    public async Task ReadErrorDuringAnOutage_KeepsOutageSince()
    {
        var state = new OutboxDispatchState();
        // Read 1 publishes into an outage, read 2 throws, read 3 publishes.
        var publisher = new ScriptedPublisher(outages: 1);
        var store = new ScriptedStore(state, throwOnRead: 2);
        await RunWorkerUntilAsync(store, publisher, state, () => store.Reads >= 3 && state.OutageSince is null);

        Assert.NotNull(store.OutageSinceAtRead[1]);
        Assert.Equal(store.OutageSinceAtRead[1], store.OutageSinceAtRead[2]);
    }

    [Fact]
    public async Task ADrainThatAcknowledgesNothing_KeepsOutageSince()
    {
        // As with ChargeUnavailableAfter: the broker is still down, but the drain's messages are charged instead of an outage.
        var state = new OutboxDispatchState();
        var publisher = new ScriptedPublisher(outages: 1, failures: 1);
        var store = new ScriptedStore(state);
        await RunWorkerUntilAsync(store, publisher, state, () => store.Reads >= 3 && state.OutageSince is null);

        Assert.NotNull(store.OutageSinceAtRead[1]);
        Assert.Equal(store.OutageSinceAtRead[1], store.OutageSinceAtRead[2]);
    }

    [Fact]
    public async Task AnEmptyReadSoonAfterAnOutage_KeepsOutageSince_UntilTheQuietPeriodHasPassed()
    {
        // Read 1 meets the outage; every later read is empty, as when another instance holds the rows.
        var clock = new SettableClock(T0);
        var state = new OutboxDispatchState();
        var store = new ScriptedStore(state, rowsOnlyOnFirstRead: true);
        var advanced = false;
        await RunWorkerUntilAsync(store, new ScriptedPublisher(outages: 1), state, () =>
        {
            if (!advanced && store.Reads >= 3)
            {
                Assert.Equal(T0, state.OutageSince);
                // Past PublishBatchTimeout (30 s) + the margin (30 s).
                clock.Now = T0.AddSeconds(61);
                advanced = true;
            }
            return advanced && state.OutageSince is null;
        }, clock: clock);
    }

    [Fact]
    public async Task DrainsOfOnlyAPausedDestination_EndTheOutageLikeEmptyOnes()
    {
        // Read 1 meets the outage; after it the broker answers, but the only destination hangs, so nothing is acknowledged.
        var clock = new SettableClock(T0);
        var state = new OutboxDispatchState();
        var store = new ScriptedStore(state);
        var broker = new ImitatedBroker { Everything = Way.BrokerSilent };
        var advanced = false;
        await RunWorkerUntilAsync(store, broker, state, () =>
        {
            if (state.OutageSince is not null) broker.Everything = Way.Hangs;
            if (!advanced && store.Reads >= 4)
            {
                Assert.Equal(T0, state.OutageSince);
                clock.Now = T0.AddSeconds(61);
                advanced = true;
            }
            return advanced && state.OutageSince is null;
        }, services => services.AddSingleton(sp =>
        {
            var dispatcher = new OutboxDispatcher(store, broker, sp.GetRequiredService<IOptions<OutboxOptions>>(), NullLogger<OutboxDispatcher>.Instance);
            dispatcher.Isolation!.Start();
            return dispatcher;
        }).Configure<OutboxOptions>(static o => o.DestinationTimeout = OutboxOptions.ShortestDestinationTimeout), clock);
        Assert.InRange(broker.Sends.Count, 2, 4);
    }

    [Fact]
    public async Task Worker_SetsWorkerStartedAt_AndThePipelineAloneDoesNot()
    {
        await using (var services = Services(new MemoryOutboxStore(1), new ScriptedPublisher(), new SettableClock(T0)))
        {
            await services.GetRequiredService<OutboxPipeline>().DispatchAsync();
            Assert.Null(services.GetRequiredService<OutboxDispatchState>().WorkerStartedAt);
        }

        var state = new OutboxDispatchState();
        var store = new ScriptedStore(state);
        await RunWorkerUntilAsync(store, new ScriptedPublisher(), state, () => store.Reads >= 1);
        Assert.NotNull(state.WorkerStartedAt);
    }

    [Fact]
    public void Registration_GivesOneStateToThePipelineAndTheWorker()
    {
        var services = new ServiceCollection().AddOutboxDispatcher().AddOutboxProcessorBackgroundService();
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(OutboxDispatchState));
    }

    [Fact]
    public async Task Refresh_WritesTheOldestPendingTimestampToItsOwnState()
    {
        var clock = new SettableClock(T0);
        var state = new OutboxDispatchState();
        var written = T0.UtcDateTime.AddSeconds(-42);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var options = Options.Create(new OutboxOptions());
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, new OutboxNotifier(),
            new OutboxPipeline(services.GetRequiredService<IServiceScopeFactory>(), options), clock, new BacklogStore(written), state);

        Assert.Null(state.OldestPendingWrittenAt);
        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(T0.AddSeconds(-42), state.OldestPendingWrittenAt);
    }

    private static ServiceProvider Services(IOutboxStore store, IOutboxPublisher publisher, TimeProvider clock) =>
        new ServiceCollection().AddLogging().AddSingleton(store).AddSingleton(publisher).AddSingleton(clock)
            .AddOutboxDispatcher().BuildServiceProvider();

    private static ServiceProvider DrainServices(IOutboxStore store, TimeProvider clock, Action<OutboxOptions> configure) =>
        new ServiceCollection().AddLogging().AddSingleton(store).AddSingleton<IOutboxPublisher>(new ScriptedPublisher())
            .AddSingleton(clock).AddOutboxDispatcher()
            .Configure<OutboxOptions>(o =>
            {
                o.BatchSize = 2;
                configure(o);
            })
            .BuildServiceProvider();

    private static async Task RunWorkerUntilAsync(IOutboxStore store, IOutboxPublisher publisher, OutboxDispatchState state, Func<bool> done,
        Action<IServiceCollection>? configure = null, TimeProvider? clock = null)
    {
        var collection = new ServiceCollection().AddLogging().AddSingleton(store).AddSingleton(publisher).AddSingleton(state);
        if (clock is not null) collection.AddSingleton(clock);
        configure?.Invoke(collection);
        // A short poll, so a drain that ends without more work is followed by the next one quickly.
        collection.AddOutboxDispatcher().Configure<OutboxOptions>(o => o.PollInterval = TimeSpan.FromMilliseconds(200));
        var services = collection.BuildServiceProvider();
        await using var _ = services;
        var notifier = services.GetRequiredService<IOutboxNotifier>();
        using var worker = new OutboxBackgroundService(services.GetRequiredService<IOptions<OutboxOptions>>(),
            services.GetRequiredService<ILogger<OutboxBackgroundService>>(), notifier, services.GetRequiredService<OutboxPipeline>(),
            clock, dispatchState: state);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!done())
            {
                Assert.True(DateTime.UtcNow < deadline, "the worker did not reach the expected state within 20 s");
                await Task.Delay(20);
            }
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Returns <c>Outage</c> for the first <paramref name="outages"/> publishes, <c>Failed</c> for the next <paramref name="failures"/>, then <c>Published</c>.</summary>
    private sealed class ScriptedPublisher(int outages = 0, int failures = 0) : IOutboxPublisher
    {
        private int _calls;
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _calls);
            return new(call <= outages ? OutboxPublishResult.Outage("down")
                : call <= outages + failures ? OutboxPublishResult.Failed("charged") : OutboxPublishResult.Published);
        }
    }

    /// <summary>
    /// One message per read (none after the first with <paramref name="rowsOnlyOnFirstRead"/>); records
    /// <see cref="OutboxDispatchState.OutageSince"/> as each read begins.
    /// </summary>
    private sealed class ScriptedStore(OutboxDispatchState state, int throwOnRead = 0, bool rowsOnlyOnFirstRead = false) : IOutboxStore, IOutboxEarlyClaimStore
    {
        public ValueTask<int> CountPausedAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxEarlyClaim> ClaimEarlyAsync(int limit, string? mark, IReadOnlyCollection<string> exceptMarks, OutboxEarlyPosition? after,
            CancellationToken ct = default) => throw new NotSupportedException();

        private readonly MemoryOutboxStore _rows = new(1);
        private readonly MemoryOutboxStore _none = new(0);
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public List<DateTimeOffset?> OutageSinceAtRead { get; } = [];

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            // The retry lane is not running in these tests (no OutboxRetryService), so every read is a fresh one.
            lock (OutageSinceAtRead) OutageSinceAtRead.Add(state.OutageSince);
            var read = Interlocked.Increment(ref _reads);
            if (read == throwOnRead) throw new InvalidOperationException("read failed");
            return (rowsOnlyOnFirstRead && read > 1 ? _none : _rows).ReadBatchAsync(batchSize, lane, ct);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>
    /// Every read and every chained claim returns the same full batch of <paramref name="rows"/> and moves the clock on by a
    /// second, so the recorded start shows which batch started last.
    /// </summary>
    private sealed class ChainingStore(SettableClock clock, int rows) : IOutboxStore
    {
        private readonly OutboxStoredMessage[] _messages = new MemoryOutboxStore(rows).Messages;
        private int _reads;
        private int _chained;
        public int Reads => Volatile.Read(ref _reads);
        public int Chained => Volatile.Read(ref _chained);

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            return ValueTask.FromResult<IOutboxReadBatch>(Next());
        }

        private Batch Next()
        {
            lock (clock) clock.Now = clock.Now.AddSeconds(1);
            return new Batch(this);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();

        private sealed class Batch(ChainingStore store) : IOutboxReadBatch
        {
            private readonly FakeOutboxReadBatch _inner = new(store._messages);
            public IReadOnlyList<OutboxStoredMessage> Messages => _inner.Messages;

            public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
                CancellationToken ct = default) => _inner.SaveAsync(confirmed, failures, ct);

            public async ValueTask<OutboxSavedAndNext> SaveAndReadNextAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
                int batchSize, CancellationToken ct = default)
            {
                var saved = await _inner.SaveAsync(confirmed, failures, ct);
                Interlocked.Increment(ref store._chained);
                return new OutboxSavedAndNext(saved, store.Next());
            }

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }

    private sealed class BacklogStore(DateTime oldest) : IOutboxStore
    {
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => ValueTask.FromResult(new OutboxBacklog(oldest, 0));
    }
}
