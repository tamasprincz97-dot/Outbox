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
    public async Task Refresh_WritesThePendingAgeToItsOwnState()
    {
        var clock = new SettableClock(T0);
        var state = new OutboxDispatchState();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var options = Options.Create(new OutboxOptions());
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, new OutboxNotifier(),
            new OutboxPipeline(services.GetRequiredService<IServiceScopeFactory>(), options), clock,
            new BacklogStore(T0.UtcDateTime.AddSeconds(-42)), state);

        Assert.Equal(TimeSpan.Zero, state.OldestPendingAge);
        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(TimeSpan.FromSeconds(42), state.OldestPendingAge);
    }

    private static ServiceProvider Services(IOutboxStore store, IOutboxPublisher publisher, TimeProvider clock) =>
        new ServiceCollection().AddLogging().AddSingleton(store).AddSingleton(publisher).AddSingleton(clock)
            .AddOutboxDispatcher().BuildServiceProvider();

    private static async Task RunWorkerUntilAsync(IOutboxStore store, IOutboxPublisher publisher, OutboxDispatchState state, Func<bool> done,
        Action<IServiceCollection>? configure = null)
    {
        var collection = new ServiceCollection().AddLogging().AddSingleton(store).AddSingleton(publisher).AddSingleton(state);
        configure?.Invoke(collection);
        // A short poll, so a drain that ends without more work is followed by the next one quickly.
        collection.AddOutboxDispatcher().Configure<OutboxOptions>(o => o.PollInterval = TimeSpan.FromMilliseconds(200));
        var services = collection.BuildServiceProvider();
        await using var _ = services;
        var notifier = services.GetRequiredService<IOutboxNotifier>();
        using var worker = new OutboxBackgroundService(services.GetRequiredService<IOptions<OutboxOptions>>(),
            services.GetRequiredService<ILogger<OutboxBackgroundService>>(), notifier, services.GetRequiredService<OutboxPipeline>(),
            dispatchState: state);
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

    /// <summary>One message per read; records <see cref="OutboxDispatchState.OutageSince"/> as each read begins.</summary>
    private sealed class ScriptedStore(OutboxDispatchState state, int throwOnRead = 0) : IOutboxStore
    {
        private readonly MemoryOutboxStore _rows = new(1);
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public List<DateTimeOffset?> OutageSinceAtRead { get; } = [];

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            // The retry lane is not running in these tests (no OutboxRetryService), so every read is a fresh one.
            lock (OutageSinceAtRead) OutageSinceAtRead.Add(state.OutageSince);
            if (Interlocked.Increment(ref _reads) == throwOnRead) throw new InvalidOperationException("read failed");
            return _rows.ReadBatchAsync(batchSize, lane, ct);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class BacklogStore(DateTime oldest) : IOutboxStore
    {
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => ValueTask.FromResult(new OutboxBacklog(oldest, 0));
    }
}
