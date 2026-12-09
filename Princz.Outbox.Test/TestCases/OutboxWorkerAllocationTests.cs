using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Allocation bounds of the worker loop and its helpers, measured in Release. The worker runs on the thread pool, so the
/// loop's bound counts the whole process; the collections run one at a time, and the smallest of several rounds is kept.
/// </summary>
/// <remarks>
/// The loop's store completes at once, so the one thread hop per wake is the notifier's, and a pooled box is rented and
/// returned on the same thread. The notifier's wait is a pooled waiter on an <c>AsyncWakeEvent</c> since 2026-12-09: a warm
/// wake measured 0-1.7 B on the cloud VM, against 97.7-98.0 B with the bounded channel it replaced. With a store that
/// suspends, a box can be returned to another thread's cache on every hop, and the pool then allocates now and then. On 2026-11-14 (Windows workstation, single runs, MeasureWakesAsync with suspend) that was 12-100 B per sparse wake,
/// 60-500 B per busy wake with one or two lanes, 2.6-3 KB with four lanes and 7-8 KB with eight, mostly the dispatcher's
/// boxes; before, 495-537 B, 716-1,823 B, 3.7-3.8 KB and 8.9-9.4 KB.
/// </remarks>
[Collection("Outbox worker allocation")]
public sealed class OutboxWorkerAllocationTests
{
    private const int Warmup = 200, Wakes = 500, Rounds = 3;

    /// <summary>
    /// The wait for a signal, the drain's state, its lanes and their chains are reused from wake to wake. A sparse wake reads
    /// one partial batch; a busy one reads a full batch, which starts the lanes, and then a full and a partial batch per lane.
    /// </summary>
#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    [InlineData(4, true, false)]
    public async Task WarmWakeAndDrain_StaysWithinTheCancelableWaitBudget(int concurrentBatches, bool busy, bool claimWithSave)
    {
        var perWake = await MeasureWakesAsync(concurrentBatches, busy, claimWithSave, suspend: false);
        // The notifier's wait allocates nothing warm; the bound catches the channel's cancelable wait (about 98 B) coming back,
        // a per-wake drain closure and a lane task allocation.
        Assert.True(perWake < 16, $"A warm wake allocated {perWake:F1} bytes.");
    }

    internal static async Task<double> MeasureWakesAsync(int concurrentBatches, bool busy, bool claimWithSave, bool suspend, int wakes = Wakes)
    {
        var options = Options.Create(new OutboxOptions
        {
            BatchSize = 2, PublishParallelism = 1, ConcurrentBatches = concurrentBatches, ClaimWithSave = claimWithSave,
            PollInterval = TimeSpan.FromHours(1),
        });
        var store = new WakeStore(suspend);
        var services = new ServiceCollection();
        services.AddSingleton(new OutboxDispatcher(store, new CompletedPublisher(), options, NullLogger<OutboxDispatcher>.Instance));
        await using var provider = services.BuildServiceProvider();
        var notifier = new OutboxNotifier();
        using var worker = new OutboxBackgroundService(options, NullLogger<OutboxBackgroundService>.Instance, notifier,
            new OutboxPipeline(provider.GetRequiredService<IServiceScopeFactory>(), options));

        // The worker's startup wake reads once.
        var expected = 1;
        await worker.StartAsync(CancellationToken.None);
        try
        {
            store.WaitForDisposes(expected);
            for (var i = 0; i < Warmup; i++) expected = Wake(notifier, store, expected, concurrentBatches, busy);

            var best = double.MaxValue;
            for (var round = 0; round < Rounds; round++)
            {
                var before = GC.GetTotalAllocatedBytes(precise: true);
                for (var i = 0; i < wakes; i++) expected = Wake(notifier, store, expected, concurrentBatches, busy);
                best = Math.Min(best, (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)wakes);
            }
            return best;
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    /// <summary>Wakes the worker and waits, without allocating, until every batch of the drain is disposed.</summary>
    private static int Wake(OutboxNotifier notifier, WakeStore store, int expected, int lanes, bool busy)
    {
        // A busy drain reads 1 + lanes full batches. With one lane (a wave): a first read, then each lane a full and a partial
        // one. With more (the worker's relayed drain): this store and publisher complete at once, so the first lane runs to
        // its end before the drain looks at its slots, reading every full batch and then one partial one, and the drain ends.
        store.SetFullReads(busy ? 1 + lanes : 0);
        expected += !busy ? 1 : lanes == 1 ? 1 + 2 * lanes : 2 + lanes;
        notifier.SignalNewMessages();
        store.WaitForDisposes(expected);
        return expected;
    }

    /// <summary>
    /// The default <see cref="IOutboxReadBatch.SaveAndReadNextAsync"/> of a store that does not override it reuses its box:
    /// only the call's synchronous part is measured, on the calling thread, which is where a box is rented when the save suspends.
    /// </summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task DefaultSaveAndReadNext_ReusesItsBox_WhenTheSaveSuspends()
    {
        IOutboxReadBatch batch = new WakeStore.Batch(new WakeStore(suspend: true), 1);
        for (var i = 0; i < 50; i++) await batch.SaveAndReadNextAsync(default, default, 2);

        long allocated = 0;
        for (var i = 0; i < 200; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var pending = batch.SaveAndReadNextAsync(default, default, 2);
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            await pending;
        }

        // Before the pooling builder, each call allocated a 200 B box.
        Assert.True(allocated / 200.0 < 24, $"A suspended default SaveAndReadNextAsync allocated {allocated / 200.0:F1} bytes.");
    }

    /// <summary>A value-type event is read through its interface without being boxed (56 B per enqueue before).</summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void CorrelationOf_ValueTypeEvent_AllocatesNothing()
    {
        var correlation = Guid.CreateVersion7();
        var message = new StructEvent(Guid.CreateVersion7(), correlation);
        Assert.Equal(correlation, OutboxEventId.CorrelationOf(message));
        Assert.Null(OutboxEventId.CorrelationOf(new UncorrelatedStructEvent(Guid.CreateVersion7())));

        var matched = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            if (OutboxEventId.CorrelationOf(message) == correlation) matched++;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1000, matched);
        Assert.True(allocated < 24, $"1000 reads of a struct event's correlation id allocated {allocated} bytes.");
    }

    private readonly record struct StructEvent(Guid OutboxMessageId, Guid? CorrelationId) : IOutboxEvent, IOutboxCorrelated;
    private readonly record struct UncorrelatedStructEvent(Guid OutboxMessageId) : IOutboxEvent;

    private sealed class CompletedPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
    }

    /// <summary>
    /// Hands out one of two reused batches, so the store allocates nothing: a full one while full reads are left, then a
    /// partial one. With suspend, every read and every save yields first, as a database call does.
    /// </summary>
    private sealed class WakeStore : IOutboxStore
    {
        private readonly bool _suspend;
        private readonly Batch _full, _partial;
        private int _fullReads;
        private int _disposes;

        public WakeStore(bool suspend)
        {
            _suspend = suspend;
            _full = new Batch(this, 2);
            _partial = new Batch(this, 1);
        }

        public void SetFullReads(int count) => Volatile.Write(ref _fullReads, count);

        public void WaitForDisposes(int count)
        {
            var started = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (Volatile.Read(ref _disposes) < count)
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
                    throw new TimeoutException($"{Volatile.Read(ref _disposes)} of {count} batches were disposed.");
                spin.SpinOnce();
            }
        }

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) =>
            _suspend ? ReadLaterAsync() : new(Next());

        private Batch Next() => Interlocked.Decrement(ref _fullReads) >= 0 ? _full : _partial;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
        private async ValueTask<IOutboxReadBatch> ReadLaterAsync()
        {
            await Task.Yield();
            return Next();
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();

        /// <summary>Holds no per-batch state, so lanes can share it. It does not override SaveAndReadNextAsync.</summary>
        internal sealed class Batch(WakeStore store, int count) : IOutboxReadBatch
        {
            private readonly OutboxStoredMessage[] _messages = Enumerable.Range(0, count)
                .Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();

            public IReadOnlyList<OutboxStoredMessage> Messages => _messages;

            public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
                CancellationToken ct = default)
            {
                var saved = new OutboxSavedOutcomes(confirmed.Length, failures.Length, _messages.Length - confirmed.Length - failures.Length);
                return store._suspend ? SaveLaterAsync(saved) : new(saved);
            }

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
            private static async ValueTask<OutboxSavedOutcomes> SaveLaterAsync(OutboxSavedOutcomes saved)
            {
                await Task.Yield();
                return saved;
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref store._disposes);
                return default;
            }
        }
    }
}

[CollectionDefinition("Outbox worker allocation", DisableParallelization = true)]
public sealed class OutboxWorkerAllocationCollection;
