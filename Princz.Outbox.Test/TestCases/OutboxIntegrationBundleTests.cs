using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>REVISION 5 behaviour that needs no database or broker: the error cap, the age histogram, the batch span, the
/// batch-size bound and the purge counter.</summary>
public sealed class OutboxIntegrationBundleTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);

    private static OutboxStoredMessage Row(Guid id, string? traceParent = null) =>
        new(id, 1, new byte[] { 1 }, 0, OutboxContentFormat.Raw, OutboxContentEncoding.None, traceParent is null ? default : System.Text.Encoding.UTF8.GetBytes(traceParent));

    [Fact]
    public async Task FailedPublish_StoresTypeAndMessageCappedAt2048_AndLogsTheFullException()
    {
        var store = new RowsStore(Row(OutboxMessageIds.New()));
        var logger = new RecordingLogger();
        var message = new string('m', 3000);
        var dispatcher = new OutboxDispatcher(store, new ThrowingPublisher(() => new InvalidOperationException(message)),
            Options.Create(new OutboxOptions()), logger);

        await dispatcher.DispatchAsync();

        var error = Assert.Single(store.Batch!.Failures!).Error;
        Assert.Equal(OutboxErrorText.MaxLength, error.Length);
        Assert.Equal(("System.InvalidOperationException: " + message)[..OutboxErrorText.MaxLength], error);
        Assert.DoesNotContain(" at ", error);
        // The stack trace is only in the log.
        var logged = Assert.Single(logger.Exceptions);
        Assert.Contains(" at ", logged.ToString());
    }

    [Fact]
    public async Task UnavailableResult_IsChargedWithThePublishersText()
    {
        var store = new RowsStore(Row(OutboxMessageIds.New()), Row(OutboxMessageIds.New()));
        var calls = 0;
        // One confirmed publish proves the broker reachable, so the unavailable one is charged with its text.
        var dispatcher = new OutboxDispatcher(store, new ResultPublisher(() => Interlocked.Increment(ref calls) == 1
                ? OutboxPublishResult.Published : OutboxPublishResult.Unavailable("queue full")),
            Options.Create(new OutboxOptions { PublishParallelism = 1 }), NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync();

        var failure = Assert.Single(store.Batch!.Failures!);
        Assert.Equal("queue full", failure.Error);
    }

    /// <summary>A long message is cut while the text is made: one string of the capped length, not a whole one and then a cut.</summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void LongErrorText_IsMadeAsOneCappedString()
    {
        var error = new InvalidOperationException(new string('m', 3000));
        Assert.Equal(OutboxErrorText.MaxLength, OutboxErrorText.Describe(error).Length);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var text = OutboxErrorText.Describe(error);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(("System.InvalidOperationException: " + error.Message)[..OutboxErrorText.MaxLength], text);
        // A string of 2048 characters takes 4,118 B; formatting the whole text first added one of 3,034 characters.
        Assert.InRange(allocated, 2 * OutboxErrorText.MaxLength, 2 * OutboxErrorText.MaxLength + 64);
    }

    [Fact]
    public void StoredError_IsCappedWithTheSameConstant()
    {
        Assert.Equal(2048, OutboxErrorText.MaxLength);
        Assert.Equal(OutboxErrorText.MaxLength, OutboxErrorText.ForStorage(new string('x', 5000)).Length);
    }

    [Fact]
    public void StoredError_RepairsInvalidUtf16AndReusesWellFormedText()
    {
        var valid = "broker responded \U0001F600";
        Assert.Same(valid, OutboxErrorText.ForStorage(valid));
        Assert.Equal("\U0001F600\uFFFDx\uFFFD", OutboxErrorText.ForStorage("\uD83D\0\uDE00\uDC00x\uD800"));

        var prefix = new string('x', OutboxErrorText.MaxLength - 1);
        Assert.Equal(prefix + "\uFFFD", OutboxErrorText.ForStorage(prefix + "\U0001F600"));
    }

    [Fact]
    public async Task AgeAtPublish_IsNowMinusTheIdTime_PerCompletedMessage()
    {
        var ages = new List<double>();
        using var listener = Listen("outbox.message_age_at_publish", ages);
        var store = new RowsStore(Row(OutboxMessageIds.New(Now.AddSeconds(-10))), Row(OutboxMessageIds.New(Now.AddSeconds(-20.5))));
        var dispatcher = new OutboxDispatcher(store, new ThrowingPublisher(() => null), Options.Create(new OutboxOptions()),
            NullLogger<OutboxDispatcher>.Instance, new FixedClock(Now));

        await dispatcher.DispatchAsync();

        Assert.Equal(new[] { 10.0, 20.5 }, ages.Order());
    }

    [Fact]
    public async Task AgeAtPublish_SkipsFailedMessages()
    {
        var ages = new List<double>();
        using var listener = Listen("outbox.message_age_at_publish", ages);
        var store = new RowsStore(Row(OutboxMessageIds.New(Now.AddSeconds(-10))));
        var dispatcher = new OutboxDispatcher(store, new ThrowingPublisher(() => new InvalidOperationException("no")),
            Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance, new FixedClock(Now));

        await dispatcher.DispatchAsync();

        Assert.Empty(ages);
    }

    [Fact]
    public async Task BatchSpan_LinksEveryStoredTraceparent_AndNothingElse()
    {
        var started = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OutboxInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (started) started.Add(activity); },
        };
        ActivitySource.AddActivityListener(listener);
        var first = ActivityTraceId.CreateRandom();
        var second = ActivityTraceId.CreateRandom();
        var store = new RowsStore(
            Row(OutboxMessageIds.New(), $"00-{first}-{ActivitySpanId.CreateRandom()}-01"),
            Row(OutboxMessageIds.New()),
            Row(OutboxMessageIds.New(), $"00-{second}-{ActivitySpanId.CreateRandom()}-01"));
        var dispatcher = new OutboxDispatcher(store, new ThrowingPublisher(() => null), Options.Create(new OutboxOptions()),
            NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync();

        var span = Assert.Single(started);
        Assert.Equal("outbox.dispatch", span.OperationName);
        Assert.Equal(new[] { first, second }.Select(id => id.ToHexString()).Order(),
            span.Links.Select(link => link.Context.TraceId.ToHexString()).Order());
        Assert.All(span.Links, link => Assert.True(link.Context.IsRemote));
        Assert.Equal(3, span.GetTagItem("messaging.batch.message_count"));
    }

    [Fact]
    public async Task WithoutAListener_NoBatchSpanIsCreated()
    {
        Assert.False(OutboxInstrumentation.ActivitySource.HasListeners());
        Activity.Current = null;
        Activity? seen = null;
        var store = new RowsStore(Row(OutboxMessageIds.New(), $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-01"));
        var dispatcher = new OutboxDispatcher(store, new ThrowingPublisher(() => { seen = Activity.Current; return null; }),
            Options.Create(new OutboxOptions()), NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync();

        Assert.Null(seen);
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    [InlineData(0, false)]
    public void BatchSize_IsBoundedByOneThousand(int batchSize, bool valid)
    {
        var result = new OutboxOptionsValidator().Validate(null, new OutboxOptions { BatchSize = batchSize });
        Assert.Equal(valid, result.Succeeded);
        if (!valid) Assert.Contains(nameof(OutboxOptions.BatchSize), result.FailureMessage);
    }

    [Fact]
    public async Task Cleanup_CountsPurgedRowsByKind()
    {
        var purged = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "outbox.messages_purged") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "kind") lock (purged) purged[(string)tag.Value!] = purged.GetValueOrDefault((string)tag.Value!) + value;
        });
        listener.Start();
        var service = new OutboxCleanupService(new FixedRetention(new OutboxPurged(3, 2, 1)), Options.Create(new OutboxOptions()),
            new FixedClock(Now), NullLogger<OutboxCleanupService>.Instance);

        await service.CleanupAsync();

        Assert.Equal(new Dictionary<string, long> { ["processed"] = 3, ["failed"] = 2, ["inbox"] = 1 }, purged);
    }

    private static MeterListener Listen(string instrument, List<double> values)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (published, l) =>
        {
            if (published.Name == instrument) l.EnableMeasurementEvents(published);
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => { lock (values) values.Add(value); });
        listener.Start();
        return listener;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixedRetention(OutboxPurged result) : IOutboxRetention
    {
        public ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore, int batchSize,
            CancellationToken ct = default) => ValueTask.FromResult(result);
    }

    /// <summary>Returns <paramref name="error"/>'s exception, or publishes when it returns null.</summary>
    private sealed class ThrowingPublisher(Func<Exception?> error) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) =>
            error() is { } exception ? ValueTask.FromException<OutboxPublishResult>(exception) : new(OutboxPublishResult.Published);
    }

    private sealed class ResultPublisher(Func<OutboxPublishResult> result) : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(result());
    }

    private sealed class RecordingLogger : ILogger<OutboxDispatcher>
    {
        public List<Exception> Exceptions { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) lock (Exceptions) Exceptions.Add(exception);
        }
    }

    /// <summary>Hands out its rows once, then empty batches.</summary>
    private sealed class RowsStore(params OutboxStoredMessage[] rows) : IOutboxStore
    {
        public FakeOutboxReadBatch? Batch { get; private set; }

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default)
        {
            var batch = new FakeOutboxReadBatch(Batch is null ? rows : []);
            Batch ??= batch;
            return ValueTask.FromResult<IOutboxReadBatch>(batch);
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
