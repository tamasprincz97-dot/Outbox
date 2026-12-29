using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// Details of one dispatch that mutation testing found unchecked by the in-memory suites: the publisher's retry hint, the
/// stop after an unavailable alone publish, the batch span's lane and links, the counters, the logs, and the pooled state
/// an empty batch and the batch path give back. Measurements and spans are told apart from other tests' by an async-local
/// scope, because the meter and the activity source are process-wide.
/// </summary>
public sealed class OutboxDispatcherDetailTests
{
    private static readonly AsyncLocal<object?> Scope = new();

    [Fact]
    public async Task FailedWithRetryAfter_SavesTheHint_ZeroIncluded_AndANegativeHintFallsBackToTheInterval()
    {
        var store = new MemoryOutboxStore(3);
        var hints = new[] { TimeSpan.FromSeconds(7), TimeSpan.Zero, TimeSpan.FromSeconds(-1) };
        var publisher = new DelegatePublisher(m => OutboxPublishResult.Failed("busy", hints[m.Content.Span[0]]));

        var result = await Dispatcher(store, publisher).DispatchAsync();

        Assert.Equal(3, result.Retried);
        var failures = Assert.Single(store.Batches).Failures!;
        // RetryCount 0 waits the first configured interval, 5 s by default.
        Assert.Equal(new TimeSpan?[] { TimeSpan.FromSeconds(7), TimeSpan.Zero, TimeSpan.FromSeconds(5) },
            store.Messages.Select(m => Assert.Single(failures, f => f.Id == m.Id).RetryAfter));
    }

    [Fact]
    public async Task FailedText_ReachesTheStoreCappedAndRepaired()
    {
        var store = new MemoryOutboxStore(1);
        // A NUL, a lone surrogate half, and more text than a row keeps: what a publisher of the application's own may return.
        var text = "a\0b\uD800" + new string('x', 5000);

        await Dispatcher(store, new DelegatePublisher(_ => OutboxPublishResult.Failed(text))).DispatchAsync();

        var error = Assert.Single(Assert.Single(store.Batches).Failures!).Error;
        Assert.Equal("ab�" + new string('x', OutboxErrorText.MaxLength - 3), error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedMessages_AreRepublishedAloneOneByOne_UntilOneFindsThePublisherUnavailable(bool firstAloneUnavailable)
    {
        var store = new MemoryOutboxStore(3);
        var publisher = new InterruptingBatchPublisher(firstAloneUnavailable
            ? OutboxPublishResult.Unavailable("broker gone")
            : OutboxPublishResult.Published);

        var result = await Dispatcher(store, publisher, batchPublish: true, parallelism: 4).DispatchAsync();

        if (firstAloneUnavailable)
        {
            Assert.Equal(1, publisher.AloneCalls);
            Assert.True(result.PublisherUnavailable);
            Assert.Equal(0, result.Retried);
        }
        else
        {
            Assert.Equal(3, publisher.AloneCalls);
            Assert.Equal(3, result.Acknowledged);
        }
    }

    /// <summary>A missing destination does not stop the pass: the broker answered, so the next message may still go elsewhere.</summary>
    [Fact]
    public async Task InterruptedMessages_AreAllRepublishedAlone_WhenOneFindsItsDestinationMissing()
    {
        var store = new MemoryOutboxStore(3);
        var publisher = new InterruptingBatchPublisher(OutboxPublishResult.MissingDestination("No queue is bound for the message."));

        await Dispatcher(store, publisher, batchPublish: true, parallelism: 4).DispatchAsync();

        Assert.Equal(3, publisher.AloneCalls);
    }

    [Fact]
    public async Task Outage_IsCountedOnceInPublisherOutages()
    {
        var store = new MemoryOutboxStore(3);
        using var outages = new ScopedCounter("outbox.publisher_outages", Scope);

        var result = await InScope(() => Dispatcher(store, new DelegatePublisher(_ => OutboxPublishResult.Outage())).DispatchAsync());

        Assert.True(result.PublisherUnavailable);
        Assert.Equal(1, outages.Total);
    }

    [Theory]
    [InlineData(OutboxReadLane.Fresh, "fresh")]
    [InlineData(OutboxReadLane.Due, "due")]
    public async Task BatchSpan_IsTaggedWithItsLane(OutboxReadLane lane, string tag)
    {
        using var spans = new ScopedSpans(Scope);

        await InScope(() => Dispatcher(new MemoryOutboxStore(2), new DelegatePublisher(_ => OutboxPublishResult.Published)).DispatchAsync(lane));

        var span = Assert.Single(spans.Stopped);
        Assert.Equal(tag, span.GetTagItem("outbox.lane"));
        Assert.Equal(2, span.GetTagItem("messaging.batch.message_count"));
    }

    /// <summary>The list of links is reused per thread, so both batches are dispatched synchronously on this one.</summary>
    [Fact]
    public void BatchSpan_LinksOnlyItsOwnTraceParents_AfterATracedBatchOnTheSameThread()
    {
        var first = ActivityTraceId.CreateRandom();
        var second = ActivityTraceId.CreateRandom();
        var store = new QueueStore([Traced(first)], [Traced(second)]);
        var dispatcher = Dispatcher(store, new DelegatePublisher(_ => OutboxPublishResult.Published));
        using var spans = new ScopedSpans(Scope);
        Scope.Value = spans;
        try
        {
            var dispatch = dispatcher.DispatchAsync();
            Assert.True(dispatch.IsCompletedSuccessfully);
            dispatch = dispatcher.DispatchAsync();
            Assert.True(dispatch.IsCompletedSuccessfully);
        }
        finally { Scope.Value = null; }

        Assert.Equal(2, spans.Stopped.Count);
        Assert.Equal([first], spans.Stopped[0].Links.Select(l => l.Context.TraceId));
        Assert.Equal([second], spans.Stopped[1].Links.Select(l => l.Context.TraceId));
    }

    [Fact]
    public async Task UnknownType_IsCountedWithItsTypeIdAsTag()
    {
        var typeId = UniqueTypeId();
        using var unknown = new ScopedCounter("outbox.unknown_type", Scope, "outbox.type_id");

        await InScope(() => Dispatcher(new MemoryOutboxStore(1, typeId), new DelegatePublisher(_ => OutboxPublishResult.UnknownType)).DispatchAsync());

        Assert.Equal(1, unknown.Total);
        Assert.Equal([typeId], unknown.Tags);
    }

    [Fact]
    public async Task UnknownType_IsLoggedOncePerTypeId()
    {
        var typeId = UniqueTypeId();
        var logger = new ListLogger();
        var dispatcher = Dispatcher(new MemoryOutboxStore(2, typeId), new DelegatePublisher(_ => OutboxPublishResult.UnknownType), logger);

        await dispatcher.DispatchAsync();
        await dispatcher.DispatchAsync();

        var logged = Assert.Single(logger.Messages, m => m.Contains($"type id {typeId} ", StringComparison.Ordinal));
        Assert.StartsWith("Outbox rows with type id", logged, StringComparison.Ordinal);
    }

    /// <summary>
    /// A row in an encoding this version does not know was written by a newer one. No publisher sees it, since a consumer would
    /// get the body without a word about its encoding. It spends no retry, and its neighbours are published.
    /// </summary>
    [Theory]
    [InlineData(1, false, 101)]
    [InlineData(4, false, 102)]
    [InlineData(4, true, 103)]
    public async Task UnknownEncoding_IsNeverHandedToAPublisher_AndSpendsNoRetry(int parallelism, bool batchPublish, short encoding)
    {
        var typeId = UniqueTypeId();
        var store = new MemoryOutboxStore(4, typeId, i => i switch
        {
            1 => (OutboxContentEncoding)encoding,
            2 => (OutboxContentEncoding)(-1),
            3 => OutboxContentEncoding.ZstdDictionary,
            _ => OutboxContentEncoding.None,
        });
        var publisher = new SeenBatchPublisher();
        var logger = new ListLogger();
        using var unknown = new ScopedCounter("outbox.unknown_type", Scope, "outbox.type_id");
        var dispatcher = Dispatcher(store, publisher, logger, batchPublish: batchPublish, parallelism: parallelism);

        var fresh = await InScope(() => dispatcher.DispatchAsync());

        Assert.Equal([(byte)0, (byte)3], publisher.Seen.Order());
        Assert.Equal(2, fresh.Acknowledged);
        Assert.Equal(0, fresh.Retried);
        Assert.False(fresh.PublisherUnavailable);
        Assert.Equal(2, unknown.Total);

        await InScope(() => dispatcher.DispatchAsync(OutboxReadLane.Due));

        // Deferred like an unknown type, with a text that names the real reason.
        var failures = store.Batches[1].Failures!;
        Assert.Equal(2, failures.Length);
        Assert.All(failures, static failure => Assert.Equal(-1, failure.RetryCount));
        Assert.Contains(failures, failure => failure.Error == $"This version does not know payload encoding {encoding}.");
        Assert.Contains(failures, static failure => failure.Error == "This version does not know payload encoding -1.");
        // Both dispatches met the encoding. It is logged once in a process, so each case has its own, and never as a missing type.
        Assert.Single(logger.Messages, m => m.Contains($"payload encoding {encoding} ", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.Contains($"type id {typeId} ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Metadata of a higher version waits like an unknown type; invalid metadata is a dead letter at once. No publisher sees
    /// either, not even a publisher that takes the whole batch, and the neighbours are published.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task MetadataOfANewerVersion_SpendsNoRetry_AndInvalidMetadata_IsADeadLetterAtOnce(int parallelism, bool batchPublish)
    {
        var typeId = UniqueTypeId();
        var store = new MemoryOutboxStore(5, typeId);
        store.Messages[1] = store.Messages[1].WithMetadata("""{"v":2}""");
        store.Messages[2] = store.Messages[2].WithMetadata("{}");
        store.Messages[3] = store.Messages[3].WithOutsideId(Guid.NewGuid());
        var publisher = new SeenBatchPublisher();
        var logger = new ListLogger();
        using var unknown = new ScopedCounter("outbox.unknown_type", Scope, "outbox.type_id");
        var dispatcher = Dispatcher(store, publisher, logger, batchPublish: batchPublish, parallelism: parallelism);

        var fresh = await InScope(() => dispatcher.DispatchAsync());
        await InScope(() => dispatcher.DispatchAsync(OutboxReadLane.Due));

        Assert.Equal([(byte)0, (byte)0, (byte)3, (byte)3, (byte)4, (byte)4], publisher.Seen.Order());
        Assert.Equal(3, fresh.Acknowledged);
        Assert.False(fresh.PublisherUnavailable);
        Assert.Equal(2, unknown.Total);
        // Fresh: the newer row is only released. Due: it is put off, without a retry.
        var invalid = Assert.Single(store.Batches[0].Failures!);
        Assert.Equal((store.Messages[2].Id, "The row's metadata is not valid."), (invalid.Id, invalid.Error));
        Assert.Null(invalid.RetryAfter);
        var newer = Assert.Single(store.Batches[1].Failures!, failure => failure.Id == store.Messages[1].Id);
        Assert.Equal(-1, newer.RetryCount);
        Assert.Contains("newer format", newer.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Messages, m => m.Contains($"type id {typeId} ", StringComparison.Ordinal));
    }

    /// <summary>A new encoding must be added to the dispatcher too, or its rows would wait forever.</summary>
    [Fact]
    public void EveryNamedEncoding_IsKnown_AndItsNeighboursAreNot()
    {
        Assert.All(Enum.GetValues<OutboxContentEncoding>(), static encoding => Assert.True(OutboxDispatcher.Knows(encoding), $"{encoding}"));
        Assert.All(Enumerable.Range(short.MinValue, ushort.MaxValue + 1).Select(static value => (OutboxContentEncoding)value).Where(static value => !Enum.IsDefined(value)),
            static encoding => Assert.False(OutboxDispatcher.Knows(encoding), $"{encoding}"));
    }

    private sealed class SeenBatchPublisher : IOutboxBatchPublisher
    {
        public System.Collections.Concurrent.ConcurrentBag<byte> Seen { get; } = [];

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            Seen.Add(message.Content.Span[0]);
            return new(OutboxPublishResult.Published);
        }

        public ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results,
            int maxInFlight, CancellationToken ct = default)
        {
            for (var i = 0; i < messages.Count; i++)
            {
                Seen.Add(messages[i].Content.Span[0]);
                results.Span[i] = OutboxPublishResult.Published;
            }
            return default;
        }
    }

    /// <summary>
    /// A deferred row is counted in <c>outbox.messages_deferred</c>, not in <c>outbox.messages_retried</c>, and is saved with
    /// its count minus one, so the store's + 1 leaves the stored count as it was. The due lane always defers an unknown type.
    /// </summary>
    [Fact]
    public async Task DeferredRows_AreCountedAsDeferred_NotAsRetried_AndKeepTheirCount()
    {
        var typeId = UniqueTypeId();
        var store = new MemoryOutboxStore(3, typeId);
        using var deferred = new ScopedCounter("outbox.messages_deferred", Scope);
        using var retried = new ScopedCounter("outbox.messages_retried", Scope);

        var result = await InScope(() => Dispatcher(store, new DelegatePublisher(_ => OutboxPublishResult.UnknownType)).DispatchAsync(OutboxReadLane.Due));

        Assert.Equal(3, result.Retried);
        Assert.Equal(0, result.Released);
        Assert.Equal(3, deferred.Total);
        Assert.Equal(0, retried.Total);
        Assert.All(Assert.Single(store.Batches).Failures!, failure =>
        {
            Assert.Equal(-1, failure.RetryCount);
            Assert.Equal($"Type id {typeId} has no registered type or route in this process.", failure.Error);
            Assert.InRange(failure.RetryAfter!.Value, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15));
        });
    }

    /// <summary>
    /// The retried, dead-lettered and deferred counters carry each row's <c>outbox.type_id</c>, so an alert names the failing
    /// event; summed over the tag they count what they counted without it.
    /// </summary>
    [Fact]
    public async Task FailureCounters_AreTaggedWithEachRowsTypeId_AndSumToTheUntaggedCounts()
    {
        var (first, second) = (UniqueTypeId(), UniqueTypeId());
        OutboxPublishResult[] outcomes =
        [
            OutboxPublishResult.Failed("busy"), OutboxPublishResult.Rejected("poison"), OutboxPublishResult.UnknownType,
            OutboxPublishResult.Failed("busy"), OutboxPublishResult.Failed("busy"), OutboxPublishResult.Rejected("poison"),
            OutboxPublishResult.Rejected("poison"), OutboxPublishResult.UnknownType,
        ];
        var rows = outcomes.Select((_, i) => new OutboxStoredMessage(Guid.NewGuid(), i < 3 ? first : second, new[] { (byte)i }, 0,
            OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
        using var retried = new ScopedCounter("outbox.messages_retried", Scope, "outbox.type_id");
        using var deadLettered = new ScopedCounter("outbox.messages_failed_permanently", Scope, "outbox.type_id");
        using var deferred = new ScopedCounter("outbox.messages_deferred", Scope, "outbox.type_id");

        // The due lane defers every unknown type and charges every failure.
        var result = await InScope(() => Dispatcher(new QueueStore(rows), new DelegatePublisher(m => outcomes[m.Content.Span[0]]))
            .DispatchAsync(OutboxReadLane.Due));

        Assert.Equal(8, result.Retried);
        Assert.Equal((3L, 3L, 2L), (retried.Total, deadLettered.Total, deferred.Total));
        Assert.Equal($"{first}:1 {second}:2", retried.SumByTag);
        Assert.Equal($"{first}:1 {second}:2", deadLettered.SumByTag);
        Assert.Equal($"{first}:1 {second}:1", deferred.SumByTag);
    }

    /// <summary>A deferral waits as long as the row is old, from one to fifteen minutes.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(-60, 1)]
    [InlineData(5, 5)]
    [InlineData(60, 15)]
    public void DeferralDelay_IsTheRowsAge_BetweenOneAndFifteenMinutes(int ageMinutes, int expectedMinutes)
    {
        var now = DateTimeOffset.UtcNow;
        var id = OutboxMessageIds.New(now.AddMinutes(-ageMinutes));

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), OutboxDispatcher.DeferralDelay(id, now.ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task Rejected_IsLoggedWithTheMessageIdAndItsError()
    {
        var store = new MemoryOutboxStore(1);
        var logger = new ListLogger();

        await Dispatcher(store, new DelegatePublisher(_ => OutboxPublishResult.Rejected("poison")), logger).DispatchAsync();

        // The first line names the failure; the second says the message is dead-lettered.
        Assert.Equal([
            $"Failed to publish outbox message {store.Messages[0].Id}: the publisher reported Rejected: poison",
            $"Outbox message {store.Messages[0].Id} of type 1 is dead-lettered after 1 attempts: poison",
        ], logger.Messages);
    }

    [Fact]
    public async Task RepeatedOutageWithTheSameText_LogsOneWarning_AndAgainAfterAPublish()
    {
        var store = new MemoryOutboxStore(2, typeId: 41);
        var logger = new ListLogger();
        var outcome = OutboxPublishResult.Outage("RabbitMQ blocks publishing on this connection: low on memory");
        var dispatcher = Dispatcher(store, new DelegatePublisher(_ => outcome), logger);

        for (var batch = 0; batch < 3; batch++) Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning).Text;
        Assert.Contains("RabbitMQ blocks publishing on this connection: low on memory", warning, StringComparison.Ordinal);
        Assert.Contains(store.Messages[0].Id.ToString(), warning, StringComparison.Ordinal);
        Assert.Contains("type 41", warning, StringComparison.Ordinal);

        outcome = OutboxPublishResult.Published;
        await dispatcher.DispatchAsync();
        outcome = OutboxPublishResult.Outage("RabbitMQ blocks publishing on this connection: low on memory");
        await dispatcher.DispatchAsync();
        Assert.Equal(2, logger.Entries.Count(entry => entry.Level == LogLevel.Warning));
    }

    /// <summary>
    /// A fresh batch that meets a missing destination first and then an unavailable broker is a broker outage: the warning
    /// names the broker's reason, and the due lane is spared.
    /// </summary>
    [Fact]
    public async Task MissingDestinationBesideAnUnavailableBroker_LogsTheBrokersReason_AndSparesTheDueLane()
    {
        var store = new MemoryOutboxStore(2);
        var logger = new ListLogger();
        var first = store.Messages[0].Id;
        var dispatcher = Dispatcher(store, new DelegatePublisher(m => m.Id == first
            ? OutboxPublishResult.MissingDestination("no binding") : OutboxPublishResult.Unavailable("broker down")), logger);

        Assert.True((await dispatcher.DispatchAsync()).PublisherUnavailable);

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning).Text;
        Assert.Contains("broker down", warning, StringComparison.Ordinal);
        Assert.Contains(store.Messages[1].Id.ToString(), warning, StringComparison.Ordinal);

        // Both rows are now on their last attempt and find the broker down.
        store.Messages[0] = store.Messages[0] with { Id = Guid.NewGuid(), RetryCount = 4 };
        store.Messages[1] = store.Messages[1] with { RetryCount = 4 };
        var due = await dispatcher.DispatchAsync(OutboxReadLane.Due);
        Assert.True(due.PublisherUnavailable);
        Assert.Equal(0, due.Retried);
    }

    [Fact]
    public async Task DueRowOnItsLastAttempt_UnavailableAlone_LogsOneDeadLetterError()
    {
        var store = new MemoryOutboxStore(1, typeId: 42);
        // The default RetryIntervals allow five attempts; four have failed.
        store.Messages[0] = store.Messages[0] with { RetryCount = 4 };
        var logger = new ListLogger();

        await Dispatcher(store, new DelegatePublisher(_ => OutboxPublishResult.Unavailable("unroutable")), logger).DispatchAsync(OutboxReadLane.Due);

        var error = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error).Text;
        Assert.Equal($"Outbox message {store.Messages[0].Id} of type 42 is dead-lettered after 5 attempts: unroutable", error);
    }

    [Fact]
    public async Task EmptyBatch_IsDisposed_AndSavesNothing()
    {
        var store = new MemoryOutboxStore(0);

        var result = await Dispatcher(store, new DelegatePublisher(_ => throw new InvalidOperationException("Nothing to publish."))).DispatchAsync();

        Assert.Equal(default, result);
        var batch = Assert.Single(store.Batches);
        Assert.True(batch.Disposed);
        Assert.Equal(0, batch.SaveCalls);
    }

    /// <summary>
    /// The second of two publishes in flight also fails to be classified (the logger throws); the first error is the one
    /// that leaves the dispatch.
    /// </summary>
    [Fact]
    public async Task ClassificationErrors_OfPublishesInFlight_LeaveWithTheFirst()
    {
        var store = new MemoryOutboxStore(2);
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var publisher = new AsyncPublisher(async ct =>
        {
            if (Interlocked.Increment(ref entered) == 2) bothEntered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return OutboxPublishResult.Failed("failed");
        });
        var logger = new NumberedThrowingLogger();

        var dispatch = Dispatcher(store, publisher, logger, parallelism: 2).DispatchAsync().AsTask();
        try { await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { release.TrySetResult(); }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, logger.Calls);
        Assert.Equal("The logger failed (call 1).", error.Message);
        Assert.Equal(0, Assert.Single(store.Batches).SaveCalls);
    }

    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void WarmDispatch_OfAnEmptyBatch_AllocatesNothing()
    {
        var dispatcher = Dispatcher(new ReusableStore(0), new DelegatePublisher(_ => OutboxPublishResult.Published));
        for (var i = 0; i < 50; i++) _ = dispatcher.DispatchAsync().Result;

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++) _ = dispatcher.DispatchAsync().Result;
        var perBatch = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

        // The smallest object is 24 B, so this allows none per batch.
        Assert.True(perBatch < 24, $"A warm dispatch of an empty batch allocated {perBatch:F1} bytes.");
    }

    // The absolute bound holds for optimized code only; Debug builds allocate more in the async state machines.
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void WarmBatchPathDispatch_AllocatesNothing()
    {
        var store = new ReusableStore(100);
        var dispatcher = Dispatcher(store, new CompletedBatchPublisher(), batchPublish: true, parallelism: 4);
        for (var i = 0; i < 50; i++) _ = dispatcher.DispatchAsync().Result;

        var acknowledged = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++) acknowledged += dispatcher.DispatchAsync().Result.Acknowledged;
        var perBatch = (GC.GetAllocatedBytesForCurrentThread() - before) / 200.0;

        Assert.Equal(200 * 100, acknowledged);
        // The smallest object is 24 B, so this allows none per batch.
        Assert.True(perBatch < 24, $"A warm batch-path dispatch of 100 messages allocated {perBatch:F1} bytes.");
    }

    private static async Task<T> InScope<T>(Func<ValueTask<T>> dispatch)
    {
        var scope = new object();
        Scope.Value = scope;
        try { return await dispatch(); }
        finally { Scope.Value = null; }
    }

    // Type ids are logged once per process, so each test takes its own.
    private static int s_typeId = 700_000;
    private static int UniqueTypeId() => Interlocked.Increment(ref s_typeId);

    private static OutboxStoredMessage Traced(ActivityTraceId traceId) =>
        new(Guid.NewGuid(), 1, new byte[] { 0 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None,
            Encoding.UTF8.GetBytes($"00-{traceId}-{ActivitySpanId.CreateRandom()}-01"));

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, ILogger<OutboxDispatcher>? logger = null,
        bool batchPublish = false, int parallelism = 1) =>
        new(store, publisher, Options.Create(new OutboxOptions
        {
            PublishParallelism = parallelism, BatchPublish = batchPublish, PublishBatchTimeout = TimeSpan.FromSeconds(30),
        }), logger ?? NullLogger<OutboxDispatcher>.Instance);

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, bool batchPublish, int parallelism) =>
        Dispatcher(store, publisher, null, batchPublish, parallelism);

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, ILogger<OutboxDispatcher> logger, int parallelism) =>
        Dispatcher(store, publisher, logger, batchPublish: false, parallelism);

    private sealed class DelegatePublisher(Func<OutboxStoredMessage, OutboxPublishResult> publish) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(publish(message));
    }

    private sealed class AsyncPublisher(Func<CancellationToken, Task<OutboxPublishResult>> publish) : IOutboxPublisher
    {
        public async ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => await publish(ct);
    }

    /// <summary>Reports every message of the batch as interrupted; each alone publish reports <paramref name="alone"/>.</summary>
    private sealed class InterruptingBatchPublisher(OutboxPublishResult alone) : IOutboxBatchPublisher
    {
        public int AloneCalls;

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            throw new InvalidOperationException("The single path must not be used.");

        public ValueTask<OutboxPublishResult> PublishAloneAsync(OutboxStoredMessage message, CancellationToken ct = default)
        {
            AloneCalls++;
            return new(alone);
        }

        public ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results, int maxInFlight,
            CancellationToken ct = default)
        {
            results.Span[..messages.Count].Fill(OutboxPublishResult.Interrupted("the channel closed"));
            return default;
        }
    }

    private sealed class CompletedBatchPublisher : IOutboxBatchPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);

        public ValueTask PublishBatchAsync(IReadOnlyList<OutboxStoredMessage> messages, Memory<OutboxPublishResult> results, int maxInFlight,
            CancellationToken ct = default)
        {
            results.Span[..messages.Count].Fill(OutboxPublishResult.Published);
            return default;
        }
    }

    /// <summary>Hands out the given batches in order.</summary>
    private sealed class QueueStore(params OutboxStoredMessage[][] batches) : IOutboxStore
    {
        private int _next;

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) =>
            ValueTask.FromResult<IOutboxReadBatch>(new FakeOutboxReadBatch(batches[_next++]));

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>Hands out the same batch on every read, so the store itself allocates nothing.</summary>
    private sealed class ReusableStore(int count) : IOutboxStore, IOutboxReadBatch
    {
        private readonly OutboxStoredMessage[] _messages = Enumerable.Range(0, count)
            .Select(i => new OutboxStoredMessage(Guid.NewGuid(), 1, new byte[] { (byte)i }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None)).ToArray();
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

    /// <summary>Sums one counter's measurements made inside the scope, and keeps the given tag's values and the sum of each.</summary>
    private sealed class ScopedCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<object?> _tags = [];
        private readonly List<(object? Tag, long Value)> _tagged = [];
        private long _total;

        internal long Total => Interlocked.Read(ref _total);
        internal IReadOnlyList<object?> Tags { get { lock (_tags) return [.. _tags]; } }

        /// <summary>The sum of each tag value, ordered by the value: "value:sum value:sum".</summary>
        internal string SumByTag
        {
            get
            {
                lock (_tags)
                    return string.Join(" ", _tagged.GroupBy(t => t.Tag).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Sum(t => t.Value)}"));
            }
        }

        internal ScopedCounter(string instrument, AsyncLocal<object?> scope, string? tag = null)
        {
            _listener.InstrumentPublished = (published, listener) =>
            {
                if (published.Meter.Name == OutboxInstrumentation.MeterName && published.Name == instrument) listener.EnableMeasurementEvents(published);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                if (scope.Value is null) return;
                Interlocked.Add(ref _total, value);
                if (tag is null) return;
                foreach (var pair in tags)
                {
                    if (pair.Key != tag) continue;
                    lock (_tags)
                    {
                        _tags.Add(pair.Value);
                        _tagged.Add((pair.Value, value));
                    }
                }
            });
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>Keeps the dispatcher's spans that stopped inside the scope, in order.</summary>
    private sealed class ScopedSpans : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _stopped = [];

        internal IReadOnlyList<Activity> Stopped { get { lock (_stopped) return [.. _stopped]; } }

        internal ScopedSpans(AsyncLocal<object?> scope)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == OutboxInstrumentation.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (scope.Value is null) return;
                    lock (_stopped) _stopped.Add(activity);
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class ListLogger : ILogger<OutboxDispatcher>
    {
        private readonly List<(LogLevel Level, string Text)> _entries = [];
        internal IReadOnlyList<(LogLevel Level, string Text)> Entries { get { lock (_entries) return [.. _entries]; } }
        internal IReadOnlyList<string> Messages => [.. Entries.Select(entry => entry.Text)];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class NumberedThrowingLogger : ILogger<OutboxDispatcher>
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException($"The logger failed (call {Interlocked.Increment(ref _calls)}).");
    }
}
