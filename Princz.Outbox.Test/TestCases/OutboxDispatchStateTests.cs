using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>What the fresh lane writes to <see cref="OutboxDispatchState"/>, which the health checks read.</summary>
public class OutboxDispatchStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FreshDispatch_RecordsEachBatchStart()
    {
        var clock = new SettableClock(T0);
        var state = new OutboxDispatchState();
        var dispatcher = Dispatcher(new MemoryOutboxStore(1), new ScriptedPublisher(), state, clock);

        await dispatcher.DispatchAsync();
        Assert.Equal(T0, state.LastFreshBatchStartedAt);

        clock.Now = T0.AddSeconds(7);
        await dispatcher.DispatchAsync();
        Assert.Equal(T0.AddSeconds(7), state.LastFreshBatchStartedAt);
    }

    [Fact]
    public async Task RetryLaneDispatch_LeavesTheFreshBatchStartAlone()
    {
        var state = new OutboxDispatchState();
        await Dispatcher(new MemoryOutboxStore(1), new ScriptedPublisher(), state, new SettableClock(T0)).DispatchAsync(OutboxReadLane.Due);
        Assert.Null(state.LastFreshBatchStartedAt);
    }

    [Fact]
    public async Task EmptyFreshDispatch_StillRecordsTheStart()
    {
        var state = new OutboxDispatchState();
        await Dispatcher(new MemoryOutboxStore(0), new ScriptedPublisher(), state, new SettableClock(T0)).DispatchAsync();
        Assert.Equal(T0, state.LastFreshBatchStartedAt);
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
    public async Task Worker_SetsWorkerStartedAt_AndTheDispatcherAloneDoesNot()
    {
        var state = new OutboxDispatchState();
        Assert.Null(state.WorkerStartedAt);
        await Dispatcher(new MemoryOutboxStore(1), new ScriptedPublisher(), state, new SettableClock(T0)).DispatchAsync();
        Assert.Null(state.WorkerStartedAt);

        var store = new ScriptedStore(state);
        await RunWorkerUntilAsync(store, new ScriptedPublisher(), state, () => store.Reads >= 1);
        Assert.NotNull(state.WorkerStartedAt);
    }

    [Fact]
    public void Registration_GivesOneStateToTheDispatcherAndTheWorker()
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

    private sealed class BacklogStore(DateTime oldest) : IOutboxStore
    {
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => ValueTask.FromResult(new OutboxBacklog(oldest, 0));
    }

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, OutboxDispatchState state, TimeProvider clock) =>
        new(store, publisher, Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance, clock, state);

    private static async Task RunWorkerUntilAsync(IOutboxStore store, IOutboxPublisher publisher, OutboxDispatchState state, Func<bool> done)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(store)
            .AddSingleton(publisher)
            .AddSingleton(state)
            .AddOutboxDispatcher()
            .BuildServiceProvider();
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

    /// <summary>Returns <c>Outage</c> for the first <paramref name="outages"/> publishes, then <c>Published</c>.</summary>
    private sealed class ScriptedPublisher(int outages = 0) : IOutboxPublisher
    {
        private int _calls;
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            new(Interlocked.Increment(ref _calls) <= outages ? OutboxPublishResult.Outage("down") : OutboxPublishResult.Published);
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
}
