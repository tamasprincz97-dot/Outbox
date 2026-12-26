using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxOldestPendingAgeTests
{
    [Fact]
    public async Task Refresh_CachesTheAge_AtMostEveryFiveSeconds()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
        var store = new OldestStore { Oldest = clock.Now.UtcDateTime.AddSeconds(-42) };
        await using var services = new ServiceCollection().BuildServiceProvider();
        var options = Microsoft.Extensions.Options.Options.Create(new OutboxOptions());
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, new OutboxNotifier(),
            new OutboxPipeline(services.GetRequiredService<IServiceScopeFactory>(), options), clock, store);

        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(42, OutboxInstrumentation.OldestPendingAgeSeconds);

        // Within 5 seconds the store is not asked again.
        store.Oldest = null;
        clock.Advance(TimeSpan.FromSeconds(1));
        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(1, store.Calls);
        Assert.Equal(43, OutboxInstrumentation.OldestPendingAgeSeconds);

        // Nothing pending reports 0.
        clock.Advance(TimeSpan.FromSeconds(5));
        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(2, store.Calls);
        Assert.Equal(0, OutboxInstrumentation.OldestPendingAgeSeconds);
    }

    [Fact]
    public async Task Refresh_FeedsTheDeadLetterGauge_FromTheSameBacklogQuery()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero));
        var store = new OldestStore { Oldest = clock.Now.UtcDateTime, DeadLetters = 7 };
        await using var services = new ServiceCollection().BuildServiceProvider();
        var options = Microsoft.Extensions.Options.Options.Create(new OutboxOptions());
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, new OutboxNotifier(),
            new OutboxPipeline(services.GetRequiredService<IServiceScopeFactory>(), options), clock, store);
        long? observed = null;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "outbox.dead_letters") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => observed = value);
        listener.Start();

        await worker.RefreshOldestPendingAgeAsync(default);
        listener.RecordObservableInstruments();

        Assert.Equal(7, observed);
        Assert.Equal(1, store.Calls);

        observed = null;
        store.Fail = true;
        clock.Advance(TimeSpan.FromSeconds(5));
        await worker.RefreshOldestPendingAgeAsync(default);
        listener.RecordObservableInstruments();
        Assert.Null(observed);
        Assert.Equal(5, OutboxInstrumentation.OldestPendingAgeSeconds);

        store.Fail = false;
        store.DeadLetters = null;
        clock.Advance(TimeSpan.FromSeconds(5));
        clock.Now -= TimeSpan.FromMinutes(1);
        await worker.RefreshOldestPendingAgeAsync(default);
        listener.RecordObservableInstruments();
        Assert.Null(observed);
        Assert.Equal(3, store.Calls);
    }

    [Fact]
    public async Task Refresh_RunsOnAPollTickThatComesSlightlyEarly()
    {
        // Otherwise a timer tick a millisecond early skips the refresh, and the backlog query runs every 10 s, not 5 s.
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var store = new OldestStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var options = Microsoft.Extensions.Options.Options.Create(new OutboxOptions());
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, new OutboxNotifier(),
            new OutboxPipeline(services.GetRequiredService<IServiceScopeFactory>(), options), clock, store);

        await worker.RefreshOldestPendingAgeAsync(default);
        clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromMilliseconds(1));
        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(2, store.Calls);
    }

    [Fact]
    public async Task Refresh_WakesTheWorker_OnlyAfterFindingAMessageOlderThan10Seconds()
    {
        // Only such a message can have been hidden by the store's fresh claim bound, and the query that found it may have
        // moved the bound below it. A younger one waits for the next wake, so a newer version keeps its time to take rows
        // of a type this process does not know.
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var store = new OldestStore { Oldest = clock.Now.UtcDateTime.AddSeconds(-11) };
        var notifier = new CountingNotifier();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var options = Microsoft.Extensions.Options.Options.Create(new OutboxOptions());
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, notifier,
            new OutboxPipeline(services.GetRequiredService<IServiceScopeFactory>(), options), clock, store);

        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(1, notifier.Wakes);

        // A young message, nothing pending, a failed query, and a cached refresh do not wake it.
        store.Oldest = clock.Now.UtcDateTime.AddSeconds(-5);
        clock.Advance(TimeSpan.FromSeconds(5));
        await worker.RefreshOldestPendingAgeAsync(default);
        store.Oldest = null;
        clock.Advance(TimeSpan.FromSeconds(5));
        await worker.RefreshOldestPendingAgeAsync(default);
        store.Oldest = clock.Now.UtcDateTime.AddMinutes(-1);
        store.Fail = true;
        clock.Advance(TimeSpan.FromSeconds(5));
        await worker.RefreshOldestPendingAgeAsync(default);
        store.Fail = false;
        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(4, store.Calls);
        Assert.Equal(1, notifier.Wakes);
        Assert.Equal(0, notifier.Signals);
    }

    [Fact]
    public async Task Worker_WakesItself_WithoutSignalingAsAProducer()
    {
        // A producer's signal may leave the process (NOTIFY); the worker's startup and poll wake-ups must not.
        var notifier = new CountingNotifier();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var options = Microsoft.Extensions.Options.Options.Create(new OutboxOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, notifier,
            new OutboxPipeline(services.GetRequiredService<IServiceScopeFactory>(), options));

        await worker.StartAsync(default);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Volatile.Read(ref notifier.Wakes) < 2) await Task.Delay(10, patience.Token);
        await worker.StopAsync(default);

        Assert.Equal(0, notifier.Signals);
    }

    private sealed class CountingNotifier : IOutboxNotifier
    {
        public int Signals;
        public int Wakes;
        public void SignalNewMessages() => Interlocked.Increment(ref Signals);
        public void Wake() => Interlocked.Increment(ref Wakes);
        public ValueTask WaitAsync(CancellationToken ct) => new(Task.Delay(Timeout.Infinite, ct));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        private long _timestamp;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan by)
        {
            Now += by;
            _timestamp += by.Ticks;
        }
    }

    private sealed class OldestStore : IOutboxStore
    {
        public DateTime? Oldest { get; set; }
        public int Calls { get; private set; }
        public long? DeadLetters { get; set; }
        public bool Fail { get; set; }
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default)
        {
            Calls++;
            return Fail
                ? ValueTask.FromException<OutboxBacklog>(new InvalidOperationException("Backlog unavailable."))
                : ValueTask.FromResult(new OutboxBacklog(Oldest, DeadLetters));
        }
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
