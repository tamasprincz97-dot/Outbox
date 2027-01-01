using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxDispatcherAllocationTests(ITestOutputHelper output)
{
    private static readonly AsyncLocal<object?> DispatchScope = new();

    [Theory]
    [InlineData(1, 4)]
    [InlineData(3, 1)]
    public async Task SuccessfulDispatch_ThrowsNoCancellationExceptions(int count, int parallelism)
    {
        var store = new MemoryStore(count);
        var published = new List<byte>();
        var publisher = new DelegatePublisher(async (message, _) =>
        {
            await Task.Yield();
            published.Add(message.Content.Span[0]);
            return OutboxPublishResult.Published;
        });
        var cancellations = 0;
        var operation = new object();
        DispatchScope.Value = operation;
        EventHandler<FirstChanceExceptionEventArgs> capture = (_, args) =>
        {
            if (ReferenceEquals(DispatchScope.Value, operation) && args.Exception is OperationCanceledException)
                Interlocked.Increment(ref cancellations);
        };
        OutboxDispatchResult result;
        AppDomain.CurrentDomain.FirstChanceException += capture;
        try { result = await Dispatcher(store, publisher, parallelism).DispatchAsync(); }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= capture;
            DispatchScope.Value = null;
        }

        Assert.Equal(count, result.Acknowledged);
        Assert.Equal(Enumerable.Range(0, count).Select(i => (byte)i), published);
        Assert.Equal(0, cancellations);
        var batch = Assert.Single(store.Batches);
        Assert.Equal(store.Messages.Select(m => m.Id).Order(), batch.Confirmed!.Order());
        Assert.True(batch.Disposed);
    }

    [Fact]
    public async Task PayloadOwner_OutlivesEveryPublisher_AndIsDisposedOnlyAfterTheSave()
    {
        var entered = Signal();
        var release = Signal();
        var store = new MemoryStore(1);
        var publisher = new DelegatePublisher(async (message, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            // The payload is pooled memory owned by the batch, so it must still be intact here.
            Assert.Equal(0, message.Content.Span[0]);
            return OutboxPublishResult.Published;
        });
        var dispatch = Dispatcher(store, publisher).DispatchAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var batch = Assert.Single(store.Batches);
            Assert.Equal(0, batch.SaveCalls);
            Assert.False(batch.Disposed);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(1, (await dispatch.WaitAsync(TimeSpan.FromSeconds(5))).Acknowledged);
        var saved = Assert.Single(store.Batches);
        Assert.Equal(1, saved.SaveCalls);
        Assert.True(saved.Disposed);
    }

    [Fact]
    public async Task SequentialDispatch_KeepsIsolatedRetries()
    {
        var store = new MemoryStore(3);
        var attempts = new List<byte>();
        var publisher = new DelegatePublisher((message, _) =>
        {
            var index = message.Content.Span[0];
            attempts.Add(index);
            // Only the first attempt, which shared the channel with its siblings, is interrupted.
            return index == 0 && attempts.Count(a => a == 0) == 1
                ? new ValueTask<OutboxPublishResult>(OutboxPublishResult.Interrupted("shared channel closed"))
                : new(OutboxPublishResult.Published);
        });

        var result = await Dispatcher(store, publisher, parallelism: 1).DispatchAsync();

        // The interrupted message is republished alone after its siblings.
        Assert.Equal(new byte[] { 0, 1, 2, 0 }, attempts);
        Assert.Equal(3, result.Acknowledged);
        Assert.Equal(0, result.Released);
        Assert.Equal(0, result.Retried);
        Assert.False(result.PublisherUnavailable);
    }

    /// <summary>
    /// With an allocation-free store and publisher, a warm sequential dispatch allocates nothing: outcome arrays, state
    /// machines and the time-limit source are reused, with or without a host token to stop on, and also when destinations are isolated
    /// or the messages name a queue.
    /// Everything runs synchronously on this thread.
    /// </summary>
    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task WarmSequentialDispatch_AllocatesNothing(bool withHostToken, bool isolated, bool toAQueue)
    {
        OutboxQueues.Add("allocation.queue");
        using var host = new CancellationTokenSource();
        var ct = withHostToken ? host.Token : CancellationToken.None;
        var store = new ReusableStore(100, metadata: toAQueue ? OutboxMetadata.Format(null, null, null, null, "allocation.queue") : null);
        var dispatcher = !isolated ? Dispatcher(store, new CompletedPublisher(), parallelism: 1)
            : new OutboxDispatcher(store, new CompletedPublisher(),
                Options.Create(new OutboxOptions { PublishParallelism = 1, DestinationTimeout = TimeSpan.FromSeconds(1) }), NullLogger<OutboxDispatcher>.Instance);
        dispatcher.Isolation?.Start();
        for (var i = 0; i < 50; i++) await dispatcher.DispatchAsync(ct);

        // Asserting inside the window would measure xUnit's comparers, so only sums are taken there.
        var synchronous = 0;
        var acknowledged = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            var pending = dispatcher.DispatchAsync(ct);
            if (pending.IsCompletedSuccessfully) synchronous++;
            acknowledged += pending.Result.Acknowledged;
        }
        var perBatch = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

        Assert.Equal(200, synchronous);
        Assert.Equal(200 * 100, acknowledged);
        // The smallest object is 24 B, so this allows none per batch. Fresh time-limit sources measured 448 B.
        Assert.True(perBatch < 24, $"A warm dispatch of 100 messages allocated {perBatch:F1} bytes.");
    }

    /// <summary>
    /// Outcomes that recur on every read allocate nothing per message once warm: a failure the publisher gave no text gets a
    /// fixed one (the formatted text was built twice per message), and an unknown type's counter tag and deferral text are
    /// made once per type id.
    /// </summary>
    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [InlineData(OutboxPublishStatus.Failed)]
    [InlineData(OutboxPublishStatus.Rejected)]
    [InlineData(OutboxPublishStatus.Unavailable)]
    [InlineData(OutboxPublishStatus.UnknownType)]
    public async Task WarmDispatch_OfRecurringOutcomesWithoutText_AllocatesNothing(OutboxPublishStatus status)
    {
        var store = new ReusableStore(100);
        var reported = new OutboxPublishResult(status);
        // One message is published, so an unavailable one is charged as the failure it then is.
        var dispatcher = Dispatcher(store, new DelegatePublisher((message, _) =>
            new(message.Content.Span[0] == 0 ? OutboxPublishResult.Published : reported)), parallelism: 1);
        // A listener on the failure counters makes the dispatcher build their outbox.type_id tag, which must not allocate.
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (published, l) =>
        {
            if (published.Meter.Name == OutboxInstrumentation.MeterName && published.Name is "outbox.messages_retried"
                or "outbox.messages_failed_permanently" or "outbox.messages_deferred")
            {
                l.EnableMeasurementEvents(published);
            }
        };
        listener.SetMeasurementEventCallback<long>(static (_, _, _, _) => { });
        listener.Start();
        // A single 50-dispatch warm-up can finish before tiered compilation promotes this path.
        const int Limit = 24;
        var perBatch = await WarmAllocation.MeasureAsync(async () =>
        {
            for (var i = 0; i < 50; i++) await dispatcher.DispatchAsync();
            var acknowledged = 0;
            var retried = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 200; i++)
            {
                var result = dispatcher.DispatchAsync().Result;
                acknowledged += result.Acknowledged;
                retried += result.Retried;
            }
            var measured = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

            Assert.Equal(200, acknowledged);
            // Every outcome is charged, but an unknown type's rows fill most of a full read and are deferred: both count as retried.
            Assert.Equal(200 * 99, retried);
            return measured;
        }, Limit);

        // The smallest object is 24 B, so this allows none per batch.
        Assert.True(perBatch < Limit, $"A warm dispatch of 99 {status} outcomes allocated {perBatch:F1} bytes.");
    }

    /// <summary>
    /// A traced batch reuses its list of links: the span copies them when it starts. Parsing each traceparent and the span's
    /// own copy of the links still allocate, so the bound sits between the measured cost with the reused list and the cost
    /// with a list per batch.
    /// </summary>
    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public async Task WarmTracedDispatch_ReusesTheListOfLinks()
    {
        var stopped = 0;
        System.Diagnostics.Activity? last = null;
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == OutboxInstrumentation.ActivitySourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                stopped++;
                last = activity;
            },
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var dispatcher = Dispatcher(new ReusableStore(100, traced: true), new CompletedPublisher(), parallelism: 1);
        for (var i = 0; i < 50; i++) await dispatcher.DispatchAsync();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++) _ = dispatcher.DispatchAsync().Result;
        var perBatch = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

        Assert.Equal(250, stopped);
        Assert.Equal(100, last!.Links.Count());
        Assert.True(perBatch < LinkedBatchBound, $"A warm traced dispatch of 100 linked messages allocated {perBatch:F1} bytes.");
    }

    /// <summary>
    /// Neighbours with the same traceparent, the rows of one producer transaction, are parsed once and still get one link each;
    /// a batch of different traceparents costs what it did.
    /// </summary>
    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Theory(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Theory]
#endif
    [InlineData(1)]
    [InlineData(5)]
    public async Task WarmTracedDispatch_ParsesASharedTraceParentOnce_AndLinksEveryRow(int sharedBy)
    {
        System.Diagnostics.Activity? last = null;
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == OutboxInstrumentation.ActivitySourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => last = activity,
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var dispatcher = Dispatcher(new ReusableStore(100, traced: true, sharedBy), new CompletedPublisher(), parallelism: 1);
        for (var i = 0; i < 50; i++) await dispatcher.DispatchAsync();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++) _ = dispatcher.DispatchAsync().Result;
        var perRow = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0 / 100;

        Assert.Equal(Enumerable.Range(0, 100).Select(i => ReusableStore.TraceParentOf(i, sharedBy)),
            last!.Links.Select(link => $"00-{link.Context.TraceId}-{link.Context.SpanId}-01"));
        Assert.All(last.Links, link => Assert.True(link.Context.IsRemote));
        output.WriteLine($"Traced dispatch: {perRow:F1} bytes per row with {sharedBy} rows per traceparent");
        var bound = sharedBy == 1 ? DistinctRowBound : SharedRowBound;
        Assert.True(perRow < bound, $"A warm traced dispatch allocated {perRow:F1} bytes per row with {sharedBy} rows per traceparent.");
    }

    // Measured on .NET 10: 218.1 B per row before the change, for 100 different traceparents and for 5 neighbours per
    // traceparent alike; 218.1 B and 102.9 B after. The rule set before the change: at least 80 B less per row with 5
    // neighbours, and no more with 100 different (the bound allows less than one object per batch).
    private const double DistinctRowBound = 218.2, SharedRowBound = 218.1 - 80;

    // Measured on .NET 10: 21,512 B per batch with the reused list, 25,568 B with a list per batch (100 links of 40 B, and
    // the list). The difference is the list, so the bound sits halfway.
    private const double LinkedBatchBound = 23_500;

    [Fact]
    public async Task StoppingBeforeIsolation_SavesConfirmedMessagesAndReleasesInterruptedMessages()
    {
        using var stopping = new CancellationTokenSource();
        var store = new MemoryStore(2);
        var interrupted = 0;
        var publisher = new DelegatePublisher((message, _) =>
        {
            if (message.Content.Span[0] == 0)
            {
                if (++interrupted > 1) throw new InvalidOperationException("An isolated publish started during shutdown.");
                return new ValueTask<OutboxPublishResult>(OutboxPublishResult.Interrupted("shared channel closed"));
            }

            stopping.Cancel();
            return new(OutboxPublishResult.Published);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Dispatcher(store, publisher, parallelism: 1).DispatchAsync(stopping.Token).AsTask());

        var batch = Assert.Single(store.Batches);
        Assert.Equal(store.Messages[1].Id, Assert.Single(batch.Confirmed!));
        Assert.Empty(batch.Failures!);
        Assert.True(batch.Disposed);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, int parallelism = 4) =>
        new(store, publisher, Options.Create(new OutboxOptions { PublishParallelism = parallelism }), NullLogger<OutboxDispatcher>.Instance);

    private sealed class DelegatePublisher(Func<OutboxStoredMessage, CancellationToken, ValueTask<OutboxPublishResult>> publish) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => publish(message, ct);
    }

    private sealed class CompletedPublisher : IOutboxIsolatingPublisher
    {
        public bool SendsToQueues => true;
        public ValueTask<OutboxPublishResult> PublishWithinAsync(OutboxStoredMessage message, OutboxSendLimit limit, CancellationToken ct = default) => new(OutboxPublishResult.Published);
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
    }

    /// <summary>Hands out the same batch on every read, so the store itself allocates nothing.</summary>
    /// <remarks>A traced store gives each run of <paramref name="sharedBy"/> neighbours the same traceparent, in its own array.</remarks>
    private sealed class ReusableStore(int count, bool traced = false, int sharedBy = 1, string? metadata = null) : IOutboxStore, IOutboxReadBatch, IOutboxEarlyClaimStore
    {
        public ValueTask<int> CountPausedAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxEarlyClaim> ClaimEarlyAsync(int limit, string? mark, IReadOnlyCollection<string> exceptMarks, OutboxEarlyPosition? after,
            CancellationToken ct = default) => throw new NotSupportedException();
        // One trace id with a span id each, so a reuse that compared only the trace id would link the wrong span.
        private static readonly System.Diagnostics.ActivityTraceId TraceId = System.Diagnostics.ActivityTraceId.CreateRandom();
        private static readonly string[] TraceParents = Enumerable.Range(0, 100)
            .Select(_ => $"00-{TraceId}-{System.Diagnostics.ActivitySpanId.CreateRandom()}-01").ToArray();
        private readonly OutboxStoredMessage[] _messages = Enumerable.Range(0, count)
            .Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None,
                traced ? System.Text.Encoding.UTF8.GetBytes(TraceParents[i / sharedBy]) : default) { Metadata = metadata is null ? default : System.Text.Encoding.UTF8.GetBytes(metadata) }).ToArray();
        internal static string TraceParentOf(int index, int sharedBy) => TraceParents[index / sharedBy];
        public IReadOnlyList<OutboxStoredMessage> Messages => _messages;
        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) => new(this);
        public ValueTask<OutboxSavedOutcomes> SaveAsync(ReadOnlyMemory<Guid> confirmed, ReadOnlyMemory<OutboxRetry> failures,
            CancellationToken ct = default) =>
            new(new OutboxSavedOutcomes(confirmed.Length, failures.Length, _messages.Length - confirmed.Length - failures.Length));
        public ValueTask DisposeAsync() => default;
        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class MemoryStore(int count) : IOutboxStore
    {
        internal OutboxStoredMessage[] Messages { get; } = Enumerable.Range(0, count)
            .Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
        internal List<FakeOutboxReadBatch> Batches { get; } = [];

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            var batch = new FakeOutboxReadBatch(Messages);
            Batches.Add(batch);
            return ValueTask.FromResult<IOutboxReadBatch>(batch);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
