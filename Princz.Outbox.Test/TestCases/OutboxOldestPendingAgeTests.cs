using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Telemetry;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxOldestPendingAgeTests
{
    [Fact]
    public async Task Refresh_CachesTheAge_AtMostEveryFiveSeconds()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
        var store = new OldestStore { Oldest = clock.Now.UtcDateTime.AddSeconds(-42) };
        using var services = new ServiceCollection().BuildServiceProvider();
        var options = Microsoft.Extensions.Options.Options.Create(new OutboxOptions());
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, new OutboxNotifier(),
            new OutboxPipeline(services.GetRequiredService<IServiceScopeFactory>(), options), clock, store);

        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(42, OutboxInstrumentation.OldestPendingAgeSeconds);

        // Within 5 seconds the store is not asked again.
        store.Oldest = null;
        clock.Now += TimeSpan.FromSeconds(1);
        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(1, store.Calls);

        // Nothing pending reports 0.
        clock.Now += TimeSpan.FromSeconds(5);
        await worker.RefreshOldestPendingAgeAsync(default);
        Assert.Equal(2, store.Calls);
        Assert.Equal(0, OutboxInstrumentation.OldestPendingAgeSeconds);
    }

    [Fact]
    public async Task Refresh_FeedsTheDeadLetterGauge_FromTheSameBacklogQuery()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero));
        var store = new OldestStore { Oldest = clock.Now.UtcDateTime, DeadLetters = 7 };
        using var services = new ServiceCollection().BuildServiceProvider();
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
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class OldestStore : IOutboxStore
    {
        public DateTime? Oldest { get; set; }
        public int Calls { get; private set; }
        public long? DeadLetters { get; set; }
        public ValueTask<DateTime?> GetOldestPendingAsync(CancellationToken ct = default) { Calls++; return ValueTask.FromResult(Oldest); }
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) { Calls++; return ValueTask.FromResult(new OutboxBacklog(Oldest, DeadLetters)); }
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
