using System.Collections.ObjectModel;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The consumer-side instruments, on a repository in memory: <c>inbox.messages_processed</c> counts the new messages of each
/// attempt that started the handler, <c>inbox.message_age_at_handler</c> records one age per new message.
/// </summary>
public class InboxMetricsTests(ITestOutputHelper output)
{
    private const string Processed = "inbox.messages_processed";
    private const string Age = "inbox.message_age_at_handler";
    private const string Duration = "inbox.handler_duration";
    private const string Unknown = "inbox.message_age_unknown";

    private static readonly Func<int, IInboxProcessingSession, CancellationToken, ValueTask> Succeed = static (_, _, _) => ValueTask.CompletedTask;
    private static readonly Func<int, IInboxBatchProcessingSession, CancellationToken, ValueTask> SucceedGroup = static (_, _, _) => ValueTask.CompletedTask;

    private static Guid MadeSecondsAgo(double seconds) => OutboxMessageIds.New(DateTimeOffset.UtcNow.AddSeconds(-seconds));

    [Fact]
    public async Task ProcessAsync_Success_CountsOne_AndRecordsTheAgeFromTheId()
    {
        using var metrics = new InboxMeasurements(Processed, Age);
        var repository = new FakeRepository();

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, MadeSecondsAgo(5), 1, Succeed, 0, NullLogger.Instance));

        Assert.Equal(new double[] { 1 }, metrics.Values(Processed));
        Assert.InRange(Assert.Single(metrics.Values(Age)), 5, 60);
    }

    // The age is taken before the handler runs, not after it or the commit.
    [Fact]
    public async Task Age_IsRecordedBeforeTheHandler_SingleAndGroup()
    {
        var repository = new FakeRepository();
        using var metrics = new InboxMeasurements(Age);

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, MadeSecondsAgo(5), 1,
            static (m, _, _) => { Assert.Single(m.Values(Age)); return ValueTask.CompletedTask; }, metrics, NullLogger.Instance));
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, [MadeSecondsAgo(5), MadeSecondsAgo(5)], 1,
            static (m, _, _) => { Assert.Equal(3, m.Values(Age).Length); return ValueTask.CompletedTask; }, metrics));
    }

    // Such a group learns its duplicates after its handlers have run; the numbers are those of an ordinary group.
    [Fact]
    public async Task RecordedGroup_CountsAsAGroupThatClaimedFirst()
    {
        using var metrics = new InboxMeasurements(Processed, Age, Duration, Unknown, "inbox.duplicates_detected");
        var started = Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency;

        await metrics.RecordAsync(() =>
        {
            // The last id is a random one, whose first bits read as a time far in the future.
            InboxProcessor.CountRecordedGroup([MadeSecondsAgo(5), MadeSecondsAgo(5), new("11111111-1111-4111-8111-111111111111")], duplicates: 2,
                DateTimeOffset.UtcNow.AddSeconds(-2), started);
            return Task.CompletedTask;
        });

        Assert.Equal(new double[] { 3 }, metrics.Values(Processed));
        Assert.Equal(new double[] { 2 }, metrics.Values("inbox.duplicates_detected"));
        Assert.InRange(Assert.Single(metrics.Values(Duration)), 2_000, 60_000);
        // Five seconds old now, so about three when the handlers started.
        Assert.Equal(2, metrics.Values(Age).Length);
        Assert.All(metrics.Values(Age), static age => Assert.InRange(age, 2.5, 4.9));
        Assert.Equal(new double[] { 1 }, metrics.Values(Unknown));
    }

    [Fact]
    public async Task RecordedGroup_OfDuplicatesOnly_CountsNoHandler()
    {
        using var metrics = new InboxMeasurements(Processed, Age, Duration, Unknown, "inbox.duplicates_detected");
        await metrics.RecordAsync(() =>
        {
            InboxProcessor.CountRecordedGroup([], duplicates: 2, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
            return Task.CompletedTask;
        });
        Assert.Equal(new double[] { 2 }, metrics.Values("inbox.duplicates_detected"));
        Assert.Empty(metrics.Values(Processed));
        Assert.Empty(metrics.Values(Duration));
    }

    [Fact]
    public void RecordedGroup_IsCommitted_SoAListenerThatThrowsIsIgnored()
    {
        var thread = Environment.CurrentManagedThreadId;
        var called = false;
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, l) => { if (instrument.Name == Processed) l.EnableMeasurementEvents(instrument); };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (Environment.CurrentManagedThreadId != thread) return;
            called = true;
            throw new InvalidOperationException("listener");
        });
        listener.Start();
        InboxProcessor.CountRecordedGroup([MadeSecondsAgo(1)], duplicates: 0, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
        Assert.True(called);
    }

    [Fact]
    public async Task ProcessAsync_FailingHandler_And_FailedCommit_AreCounted_WithTheirAges()
    {
        using var metrics = new InboxMeasurements(Processed, Age);
        var repository = new FakeRepository();

        await metrics.RecordAsync(() => Assert.ThrowsAsync<InvalidOperationException>(() => InboxProcessor.ProcessAsync(repository,
            MadeSecondsAgo(5), 1, static (_, _, _) => throw new InvalidOperationException("handler failed"), 0, NullLogger.Instance).AsTask()));
        repository.FailCommit = true;
        await metrics.RecordAsync(() => Assert.ThrowsAsync<InvalidOperationException>(() => InboxProcessor.ProcessAsync(repository,
            MadeSecondsAgo(5), 1, Succeed, 0, NullLogger.Instance).AsTask()));

        Assert.Equal(new double[] { 1, 1 }, metrics.Values(Processed));
        Assert.Equal(2, metrics.Values(Age).Length);
    }

    [Fact]
    public async Task ProcessAsync_Duplicate_CountsNothing_AndRecordsNoAge()
    {
        var repository = new FakeRepository();
        var id = MadeSecondsAgo(5);
        await InboxProcessor.ProcessAsync(repository, id, 1, Succeed, 0, NullLogger.Instance);
        using var metrics = new InboxMeasurements(Processed, Age);

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, id, 1, Succeed, 0, NullLogger.Instance));

        Assert.Empty(metrics.Values(Processed));
        Assert.Empty(metrics.Values(Age));
    }

    // A committed duplicate and a repeated id are not new: the group counts its two new messages and records two ages.
    [Fact]
    public async Task ProcessBatchAsync_WithADuplicateAndARepeatedId_CountsAndAgesEachNewMessageOnce()
    {
        var repository = new FakeRepository();
        var duplicate = MadeSecondsAgo(30);
        await InboxProcessor.ProcessAsync(repository, duplicate, 1, Succeed, 0, NullLogger.Instance);
        using var metrics = new InboxMeasurements(Processed, Age);
        var repeated = MadeSecondsAgo(10);
        var single = MadeSecondsAgo(20);

        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, [repeated, duplicate, single, repeated], 1, SucceedGroup, 0));

        Assert.Equal(new double[] { 2 }, metrics.Values(Processed));
        var ages = metrics.Values(Age).Order().ToArray();
        Assert.Equal(2, ages.Length);
        Assert.InRange(ages[0], 10, 19);
        Assert.InRange(ages[1], 20, 29);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessBatchAsync_WithLargeMixedGroup_RecordsOneAgePerClaimedId(bool wrapClaimedIds)
    {
        const int Groups = 1_024;
        var repository = new FakeRepository(wrapClaimedIds);
        var ids = new Guid[Groups * 4];
        for (var i = 0; i < ids.Length; i += 4)
        {
            var duplicate = MadeSecondsAgo(180);
            repository.Committed!.Add(duplicate);
            var repeated = MadeSecondsAgo(10);
            ids[i] = duplicate;
            ids[i + 1] = repeated;
            ids[i + 2] = MadeSecondsAgo(60);
            ids[i + 3] = repeated;
        }

        using var metrics = new InboxMeasurements(Processed, Age);
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, ids, 1, SucceedGroup, 0));

        Assert.Equal(new double[] { Groups * 2 }, metrics.Values(Processed));
        var ages = metrics.Values(Age);
        Assert.Equal(Groups * 2, ages.Length);
        Assert.Equal(Groups, ages.Count(age => age is >= 10 and < 60));
        Assert.Equal(Groups, ages.Count(age => age is >= 60 and < 180));
    }

    [Fact]
    public async Task ProcessBatchAsync_FailingHandler_CountsTheGroup_AndAllDuplicates_CountNothing()
    {
        var repository = new FakeRepository();
        var ids = new[] { MadeSecondsAgo(5), MadeSecondsAgo(5) };
        using var metrics = new InboxMeasurements(Processed, Age);

        await metrics.RecordAsync(() => Assert.ThrowsAsync<InvalidOperationException>(() => InboxProcessor.ProcessBatchAsync(repository, ids, 1,
            static (_, _, _) => throw new InvalidOperationException("handler failed"), 0).AsTask()));
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, ids, 1, SucceedGroup, 0));
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, ids, 1, SucceedGroup, 0));

        Assert.Equal(new double[] { 2, 2 }, metrics.Values(Processed));
        Assert.Equal(4, metrics.Values(Age).Length);
    }

    // Ids that other systems made may carry no time: a UUIDv4 is counted but gets no age.
    [Fact]
    public async Task ForeignIds_AreCounted_ButRecordNoAge()
    {
        var repository = new FakeRepository();
        using var metrics = new InboxMeasurements(Processed, Age);
        var beforeMinTimestamp = Guid.Parse("00000000-0001-4000-8000-000000000001");
        var farFuture = Guid.Parse("ffffffff-ffff-4fff-bfff-ffffffffffff");

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, beforeMinTimestamp, 1, Succeed, 0, NullLogger.Instance));
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, [farFuture, MadeSecondsAgo(5)], 1, SucceedGroup, 0));

        Assert.Equal(new double[] { 1, 2 }, metrics.Values(Processed));
        Assert.InRange(Assert.Single(metrics.Values(Age)), 5, 60);
    }

    // Up to a minute ahead is clock skew between the hosts, recorded as age 0; further ahead the id carries no time.
    [Fact]
    public async Task IdsFromTheFuture_RecordZeroWithinAMinute_AndNothingBeyond()
    {
        var repository = new FakeRepository();
        using var metrics = new InboxMeasurements(Processed, Age);

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, MadeSecondsAgo(-30), 1, Succeed, 0, NullLogger.Instance));
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, [MadeSecondsAgo(-120)], 1, SucceedGroup, 0));

        Assert.Equal(new double[] { 1, 1 }, metrics.Values(Processed));
        Assert.Equal(new double[] { 0 }, metrics.Values(Age));
    }

    // The counter must not depend on the duration histogram, which is skipped when nobody listens to it.
    [Fact]
    public async Task Counter_CountsWithoutAListenerOnTheDurationOrTheAge()
    {
        var repository = new FakeRepository();
        using var metrics = new InboxMeasurements(Processed);

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, MadeSecondsAgo(5), 1, Succeed, 0, NullLogger.Instance));
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, [MadeSecondsAgo(5), MadeSecondsAgo(5)], 1, SucceedGroup, 0));

        Assert.Equal(new double[] { 1, 2 }, metrics.Values(Processed));
    }

    // An id from another system says nothing about the time: with a sent time the age comes from it alone.
    [Fact]
    public async Task WithSentTime_TheAgeComesFromTheSentTime_NeverFromTheId()
    {
        var repository = new FakeRepository();
        using var metrics = new InboxMeasurements(Processed, Age, Unknown);
        var anHourAgo = MadeSecondsAgo(3_600);

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, anHourAgo, DateTimeOffset.UtcNow.AddSeconds(-5), 1,
            Succeed, 0, NullLogger.Instance));
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, [MadeSecondsAgo(3_600)],
            [DateTimeOffset.UtcNow.AddSeconds(-5)], 1, SucceedGroup, 0));

        Assert.Equal(new double[] { 1, 1 }, metrics.Values(Processed));
        Assert.All(metrics.Values(Age), age => Assert.InRange(age, 5, 60));
        Assert.Equal(2, metrics.Values(Age).Length);
        Assert.Empty(metrics.Values(Unknown));
    }

    // No sent time, or one more than a minute ahead: the message is counted as one without a known age, even when its id
    // carries a plausible time. A duplicate counts nothing.
    [Fact]
    public async Task WithoutAKnownSentTime_TheMessageIsCounted_AndRecordsNoAge()
    {
        var repository = new FakeRepository();
        using var metrics = new InboxMeasurements(Processed, Age, Unknown);
        var id = MadeSecondsAgo(5);

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, id, null, 1, Succeed, 0, NullLogger.Instance));
        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, MadeSecondsAgo(5), DateTimeOffset.UtcNow.AddMinutes(5), 1,
            Succeed, 0, NullLogger.Instance));
        repository.Committed!.Add(id);
        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, id, null, 1, Succeed, 0, NullLogger.Instance));

        Assert.Equal(new double[] { 1, 1 }, metrics.Values(Processed));
        Assert.Empty(metrics.Values(Age));
        Assert.Equal(new double[] { 1, 1 }, metrics.Values(Unknown));
    }

    // Each new message once, with the sent time at its own position: the repeat and the committed duplicate add nothing.
    [Fact]
    public async Task ProcessBatchAsync_WithSentTimes_AgesOrCountsEachNewMessageOnce()
    {
        var repository = new FakeRepository();
        var duplicate = Guid.NewGuid();
        repository.Committed!.Add(duplicate);
        var repeated = Guid.NewGuid();
        var withoutTime = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using var metrics = new InboxMeasurements(Processed, Age, Unknown);

        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository, [repeated, duplicate, withoutTime, repeated],
            [now.AddSeconds(-10), now.AddSeconds(-30), null, now.AddSeconds(-20)], 1, SucceedGroup, 0));

        Assert.Equal(new double[] { 2 }, metrics.Values(Processed));
        Assert.InRange(Assert.Single(metrics.Values(Age)), 10, 19);
        Assert.Equal(new double[] { 1 }, metrics.Values(Unknown));
    }

    [Fact]
    public async Task ProcessBatchAsync_SentTimes_MustMatchTheIds()
    {
        var repository = new FakeRepository();

        Assert.Throws<ArgumentNullException>("sentTimes", () =>
            InboxProcessor.ProcessBatchAsync(repository, [Guid.NewGuid()], null!, 1, SucceedGroup, 0));
        Assert.Throws<ArgumentException>("sentTimes", () =>
            InboxProcessor.ProcessBatchAsync(repository, [Guid.NewGuid()], [], 1, SucceedGroup, 0));
        Assert.Throws<ArgumentException>("messageId", () =>
            InboxProcessor.ProcessAsync(repository, Guid.Empty, DateTimeOffset.UtcNow, 1, Succeed, 0, NullLogger.Instance));
        await Task.CompletedTask;
    }

    // The present calls read the time from the id; an id without one is now counted too.
    [Fact]
    public async Task PresentCalls_CountIdsWithoutATime()
    {
        var repository = new FakeRepository();
        using var metrics = new InboxMeasurements(Age, Unknown);

        await metrics.RecordAsync(() => InboxProcessor.ProcessAsync(repository, Guid.Parse("00000000-0001-4000-8000-000000000001"), 1,
            Succeed, 0, NullLogger.Instance));
        await metrics.RecordAsync(() => InboxProcessor.ProcessBatchAsync(repository,
            [Guid.Parse("ffffffff-ffff-4fff-bfff-ffffffffffff"), MadeSecondsAgo(5)], 1, SucceedGroup, 0));

        Assert.Single(metrics.Values(Age));
        Assert.Equal(new double[] { 1, 1 }, metrics.Values(Unknown));
    }

    // OpenTelemetry's default limits start at 5, so in seconds a 100 ms target needs its own limits below it.
    [Fact]
    public void AgeHistograms_AdviseAscendingLimits_WithAtLeastFiveUpTo100Milliseconds()
    {
        foreach (var histogram in new[] { OutboxInstrumentation.MessageAgeAtPublish, OutboxInstrumentation.InboxMessageAgeAtHandler })
        {
            var limits = histogram.Advice?.HistogramBucketBoundaries;
            Assert.NotNull(limits);
            Assert.Equal(limits.Order(), limits);
            Assert.Equal(limits.Count, limits.Distinct().Count());
            Assert.Contains(0.1, limits);
            Assert.True(limits.Count(l => l <= 0.1) >= 5, $"{histogram.Name}: {string.Join(", ", limits)}");
            // The limits above 0.1 are documented in monitoring.md too; without them every slower age shares one bucket.
            Assert.Equal(new double[] { 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 1800 }, limits);
        }
    }

    /// <summary>
    /// A warm attempt on a repository that allocates nothing: the bytes the processor itself allocates, with no listener and
    /// with listeners on all three inbox instruments. The listeners must add nothing, per attempt and so per message.
    /// </summary>
#if DEBUG
    [Fact(Skip = "Allocation bound is measured on Release builds only.")]
#else
    [Fact]
#endif
    public void WarmAttempts_ListenersOnTheInboxInstruments_AddNoAllocation()
    {
        var quiet = Measure();
        (long Total, long Smallest)[] listened;
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = static (instrument, l) =>
            {
                if (instrument.Meter.Name == OutboxInstrumentation.MeterName && instrument.Name is Processed or Age or Duration)
                    l.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>(static (_, _, _, _) => { });
            listener.SetMeasurementEventCallback<double>(static (_, _, _, _) => { });
            listener.Start();
            listened = Measure();
        }

        output.WriteLine($"Bytes in 4 x 2,000 single attempts, groups of 4 new, groups with a repeated id (total, smallest pass): quiet {string.Join(", ", quiet)}; " +
            $"listened {string.Join(", ", listened)}.");
        // One pass without any allocation, and below one byte per attempt in all four: see Measure for why both.
        Assert.All(quiet.Concat(listened), x =>
        {
            Assert.Equal(0, x.Smallest);
            Assert.InRange(x.Total, 0, MeasuredAttempts - 1);
        });
    }

    private const int MeasuredPasses = 4;
    private const int MeasuredAttempts = MeasuredPasses * 2_000;

    private static (long Total, long Smallest)[] Measure()
    {
        const int Rounds = 2_000;
        var repository = new FakeRepository { Committed = null };
        var singles = Enumerable.Range(0, Rounds).Select(_ => MadeSecondsAgo(1)).ToArray();
        var groups = Enumerable.Range(0, Rounds).Select(_ => new[] { MadeSecondsAgo(1), MadeSecondsAgo(1), MadeSecondsAgo(1), MadeSecondsAgo(1) }).ToArray();
        var repeats = groups.Select(g => new[] { g[0], g[1], g[0], g[2] }).ToArray();
        var result = Enumerable.Repeat((Total: 0L, Smallest: long.MaxValue), 3).ToArray();
        for (var pass = 0; pass <= MeasuredPasses; pass++)
        {
            long[] bytes =
            [
                Loop(singles, static (r, id) => InboxProcessor.ProcessAsync(r, id, 1, Succeed, 0, NullLogger.Instance), repository),
                Loop(groups, static (r, ids) => InboxProcessor.ProcessBatchAsync(r, ids, 1, SucceedGroup, 0), repository),
                Loop(repeats, static (r, ids) => InboxProcessor.ProcessBatchAsync(r, ids, 1, SucceedGroup, 0), repository),
            ];
            // The first pass warms up. Of the four after it the sum must stay below one byte per attempt (8,000 B) and the
            // smallest must be 0. Something the runtime does once on this thread passes: CI once saw 3,856 B in one pass. A
            // list that keeps every id allocates only when it doubles, so its smallest pass can be 0, but the sum holds the
            // doubling. One small object in every 25th attempt stays below the sum (7,680 B), but no pass is 0.
            for (var i = 0; pass > 0 && i < bytes.Length; i++)
                result[i] = (result[i].Total + bytes[i], Math.Min(result[i].Smallest, bytes[i]));
        }
        return result;

        static long Loop<T>(T[] items, Func<FakeRepository, T, ValueTask> run, FakeRepository repository)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var item in items)
            {
                var task = run(repository, item);
                Assert.True(task.IsCompletedSuccessfully);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    /// <summary>
    /// Collects the named inbox measurements recorded inside <see cref="RecordAsync"/> only: the attempt records on its own
    /// async flow, so an AsyncLocal set here keeps out what other tests record on the shared meter.
    /// </summary>
    private sealed class InboxMeasurements : IDisposable
    {
        private static readonly AsyncLocal<InboxMeasurements?> Recording = new();
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, double Value)> _values = [];

        public InboxMeasurements(params string[] names)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == OutboxInstrumentation.MeterName && names.Contains(instrument.Name))
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>(static (instrument, value, _, _) => Add(instrument, value));
            _listener.SetMeasurementEventCallback<double>(static (instrument, value, _, _) => Add(instrument, value));
            _listener.Start();
        }

        private static void Add(Instrument instrument, double value)
        {
            if (Recording.Value is { } owner)
                lock (owner._values) owner._values.Add((instrument.Name, value));
        }

        public double[] Values(string name)
        {
            lock (_values) return _values.Where(x => x.Name == name).Select(x => x.Value).ToArray();
        }

        public async Task RecordAsync(Func<ValueTask> action)
        {
            Recording.Value = this;
            try { await action(); }
            finally { Recording.Value = null; }
        }

        public async Task RecordAsync(Func<Task> action)
        {
            Recording.Value = this;
            try { await action(); }
            finally { Recording.Value = null; }
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>
    /// Markers in memory: an id is a duplicate once a commit stored it. With <see cref="Committed"/> null it stores nothing and
    /// reuses its sessions and set, so it allocates nothing itself.
    /// </summary>
    private sealed class FakeRepository : IInboxRepository
    {
        private readonly HashSet<Guid> _new = [];
        private readonly IReadOnlySet<Guid> _claimedIds;
        private readonly Session _session;

        public FakeRepository(bool wrapClaimedIds = false)
        {
            _claimedIds = wrapClaimedIds ? new ReadOnlySet<Guid>(_new) : _new;
            _session = new Session(this);
        }

        public HashSet<Guid>? Committed { get; init; } = [];
        public bool FailCommit { get; set; }

        public ValueTask<IInboxProcessingSession?> BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default)
        {
            _new.Clear();
            if (Committed?.Contains(messageId) != true)
                _new.Add(messageId);
            return new(_new.Count == 0 ? null : _session);
        }

        public ValueTask<IInboxBatchProcessingSession?> BeginBatchProcessingAsync(Guid[] messageIds, int consumerId, CancellationToken ct = default)
        {
            _new.Clear();
            foreach (var id in messageIds)
            {
                if (Committed?.Contains(id) != true)
                    _new.Add(id);
            }
            return new(_new.Count == 0 ? null : _session);
        }

        public ValueTask ExecuteProcessingAsync<TState>(Func<TState, CancellationToken, ValueTask> attempt, TState state,
            CancellationToken ct = default) => attempt(state, ct);

        private sealed class Session(FakeRepository repository) : IInboxBatchProcessingSession
        {
            public IReadOnlySet<Guid> NewMessageIds => repository._claimedIds;
            public DbTransaction Transaction => throw new NotSupportedException();

            public ValueTask CommitAsync(CancellationToken ct = default)
            {
                if (repository.FailCommit)
                    throw new InvalidOperationException("commit failed");
                repository.Committed?.UnionWith(repository._new);
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
