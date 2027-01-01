using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Princz.Outbox.Test.TestUtils;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>The isolation of a destination that hangs, without a database: the setting, the limit, and what one batch stores.</summary>
public sealed class OutboxIsolationTests
{
    private const int Hung = 9988, Healthy = 9989;

    // Section 6 of the design: every line of the table, for the combinations that exist.
    [Theory]
    [InlineData(null, false, false, null)]
    [InlineData(null, true, true, null)]
    [InlineData(0, false, false, null)]
    [InlineData(0, true, true, null)]
    [InlineData(1000, true, false, null)]
    [InlineData(1000, false, false, "does not implement IOutboxIsolatingPublisher")]
    [InlineData(1000, true, true, "BatchPublish has one time limit")]
    public async Task Setting_IsOffByItselfAndNeverIgnored(int? milliseconds, bool isolating, bool batchPublish, string? problem)
    {
        await using var provider = Host(milliseconds, isolating ? new ImitatedBroker() : new PlainPublisher(), new EarlyStore(), o => o.BatchPublish = batchPublish);
        var service = Service(provider);

        var error = await Record.ExceptionAsync(() => service.StartAsync(default));
        await service.StopAsync(default);

        if (problem is null) Assert.Null(error);
        else Assert.Contains(problem, Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoreWithoutTheEarlyClaim_FailsTheStart()
    {
        await using var provider = Host(1000, new ImitatedBroker(), new MemoryOutboxStore(0));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(provider).StartAsync(default));
        Assert.Contains("does not implement IOutboxEarlyClaimStore", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DispatcherWithoutTheWorkers_FailsTheStart_AndAProducerDoesNot()
    {
        await using var dispatcherOnly = Host(1000, new ImitatedBroker(), new EarlyStore(), workers: false);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(dispatcherOnly).StartAsync(default));
        Assert.Contains("AddOutboxProcessorBackgroundService", error.Message, StringComparison.Ordinal);

        await using var producer = Host(1000, null, new EarlyStore(), workers: false);
        await Service(producer).StartAsync(default);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(5000, true)]
    [InlineData(5001, false)]
    public void Validator_AllowsZeroOrAHundredMillisecondsToHalfABatch(int milliseconds, bool valid)
    {
        var options = new OutboxOptions { PublishBatchTimeout = TimeSpan.FromSeconds(10), DestinationTimeout = TimeSpan.FromMilliseconds(milliseconds) };
        Assert.Equal(valid, new OutboxOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public async Task WithoutARunningEarlyClaim_NothingIsPaused()
    {
        var broker = new ImitatedBroker();
        var store = new EarlyStore(Row(Healthy));
        var dispatcher = Dispatcher(store, broker, start: false);
        await dispatcher.DispatchAsync();
        // The plain call has no limit.
        Assert.Equal(Timeout.InfiniteTimeSpan, Assert.Single(broker.Sends).Limit);
    }

    [Fact]
    public async Task HangingDestination_IsPaused_ItsRowsArePutOffWithoutAnAttempt_AndTheOthersAreSent()
    {
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        var old = OutboxMessageIds.New(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(16));
        OutboxStoredMessage[] rows = [Row(Hung, retryCount: 2), Row(Hung, old), .. Rows(Hung, 20), .. Rows(Healthy, 20)];
        var store = new EarlyStore(rows);
        var dispatcher = Dispatcher(store, broker);

        var result = await dispatcher.DispatchAsync();

        Assert.Equal((42, 20, 22, 22, 0, false), (result.Acquired, result.Acknowledged, result.Retried, result.PutOff, result.Released, result.PublisherUnavailable));
        Assert.Equal(4, broker.SentTo(Hung, probes: false));
        var saved = store.Batches[0].Failures!.ToDictionary(f => f.Id);
        Assert.All(rows.Take(22), row =>
        {
            var failure = saved[row.Id];
            Assert.Equal($"Paused: type {Hung}", failure.Error);
            // The store writes the count plus one, so the stored count does not change.
            Assert.Equal(row.RetryCount - 1, failure.RetryCount);
            Assert.Equal(row.Id == old ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(15), failure.RetryAfter);
        });

        // Paused: nothing is sent any more, nothing waits, and a batch of only such rows does not look like an outage.
        store.Rows = Rows(Hung, 100);
        var started = Stopwatch.GetTimestamp();
        result = await dispatcher.DispatchAsync();
        Assert.True(Stopwatch.GetElapsedTime(started) < Limit, "A batch of a paused destination waited.");
        Assert.Equal((100, 100, false), (result.Acquired, result.PutOff, result.PublisherUnavailable));
        Assert.Equal(4, broker.SentTo(Hung, probes: false));
    }

    [Fact]
    public async Task SilentBroker_PausesNothing()
    {
        var broker = new ImitatedBroker { Everything = Way.BrokerSilent };
        var store = new EarlyStore(Rows(Hung, 10));
        var dispatcher = Dispatcher(store, broker);

        var result = await dispatcher.DispatchAsync();

        Assert.True(result.PublisherUnavailable);
        Assert.Equal((0, 10), (result.Retried, result.Released));
        Assert.False(dispatcher.Isolation!.Of(Hung).IsPaused);
    }

    [Fact]
    public async Task OneBadMessage_IsChargedInTheFreshLane_AndGetsTheWholeBatchInTheRetryLane()
    {
        var broker = new ImitatedBroker();
        var rows = Rows(Healthy, 10);
        broker.Messages[rows[0].Id] = Way.Hangs;
        var store = new EarlyStore(rows);
        var dispatcher = Dispatcher(store, broker, o => o.PublishBatchTimeout = TimeSpan.FromSeconds(2));

        var started = Stopwatch.GetTimestamp();
        var result = await dispatcher.DispatchAsync();
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1.5), "The fresh lane waited for one bad message.");
        Assert.Equal((9, 1, 0), (result.Acknowledged, result.Retried, result.PutOff));
        Assert.Equal((rows[0].Id, 0), (store.Batches[0].Failures![0].Id, store.Batches[0].Failures![0].RetryCount));

        started = Stopwatch.GetTimestamp();
        result = await dispatcher.DispatchAsync(OutboxReadLane.Due);
        Assert.True(Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(1.9), "The retry lane gave the message up at the limit.");
        // Charged although its count is still 0: with an answer to a later message, the silence is its own.
        Assert.Equal((9, 1, 0), (result.Acknowledged, result.Retried, result.PutOff));
        Assert.Equal(0, store.Batches[1].Failures![0].RetryCount);
        Assert.False(dispatcher.Isolation!.Of(Healthy).IsPaused);
    }

    [Fact]
    public async Task RowWhoseLimitNoLongerFits_WaitsForTheNextBatch()
    {
        var broker = new ImitatedBroker();
        broker.Set(Healthy, Way.Answers, TimeSpan.FromMilliseconds(150));
        // 4 at a time: the first ones go whatever the time, the next start at 150 ms and 300 ms, and then 0.2 s + 0.5 s no longer fit into 1 s.
        var store = new EarlyStore(Rows(Healthy, 40));
        var dispatcher = Dispatcher(store, broker, o =>
        {
            o.PublishBatchTimeout = TimeSpan.FromSeconds(1);
            o.IsolationTimes = Times with { Questions = TimeSpan.FromMilliseconds(500) };
        });

        var result = await dispatcher.DispatchAsync();

        Assert.InRange(result.Acknowledged, 4, 12);
        Assert.Equal(40 - result.Acknowledged, result.Released);
        Assert.Equal((0, false), (result.Retried, result.PublisherUnavailable));
    }

    [Fact]
    public async Task FirstSends_FitWithTheLongestLimit()
    {
        var broker = new ImitatedBroker();
        var store = new EarlyStore(Rows(Healthy, 4));
        var dispatcher = Dispatcher(store, broker, o =>
        {
            o.PublishBatchTimeout = TimeSpan.FromSeconds(2);
            o.DestinationTimeout = TimeSpan.FromSeconds(1);
            o.IsolationTimes = Times with { Questions = TimeSpan.FromSeconds(2) };
        });
        Assert.Equal(4, (await dispatcher.DispatchAsync()).Acknowledged);
    }

    [Fact]
    public async Task LateAnswer_StoresNothing_KeepsThePause_AndRaisesTheLimitAndTheProbe()
    {
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Answers, TimeSpan.FromMilliseconds(600));
        var row = Row(Hung);
        var store = new EarlyStore(row);
        var dispatcher = Dispatcher(store, broker);
        var isolation = dispatcher.Isolation!;
        var destination = isolation.Of(Hung);

        await dispatcher.DispatchAsync();
        Assert.True(destination.IsPaused);
        await isolation.WaitAsync(TimeSpan.FromSeconds(10), default); // The start of the pause.
        Assert.Equal(Limit, isolation.LimitOf(destination, probe: false));

        var started = Stopwatch.GetTimestamp();
        await isolation.WaitAsync(TimeSpan.FromSeconds(10), default); // The late answer.
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5), "The late answer did not wake the probe.");
        Assert.Equal(row.Id, Assert.Single(broker.Taken));
        Assert.Empty(store.Batches[0].Confirmed!);
        Assert.Single(store.Batches);
        Assert.True(destination.IsPaused);
        Assert.Equal(TimeSpan.FromMilliseconds(1800), isolation.LimitOf(destination, probe: false));

        // The probe that starts at once has the longer limit, so it is confirmed and ends the pause.
        store.Early.Enqueue([row]);
        await isolation.TurnAsync(dispatcher, default);
        Assert.False(destination.IsPaused);
        Assert.Equal(row.Id, Assert.Single(store.Batches[1].Confirmed!));
    }

    [Fact]
    public async Task LateAnswerBeforePutOffSave_DoesNotEndPauseBeforeRowsAreSaved()
    {
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Answers, TimeSpan.FromMilliseconds(400));
        var row = Row(Hung);
        var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new EarlyStore(row)
        {
            BeforeSave = async () =>
            {
                saveEntered.TrySetResult();
                await allowSave.Task;
            }
        };
        var dispatcher = Dispatcher(store, broker, o => o.IsolationTimes = Times with { Sweep = TimeSpan.FromMinutes(5) });
        var isolation = dispatcher.Isolation!;
        var destination = isolation.Of(Hung);

        var dispatch = dispatcher.DispatchAsync().AsTask();
        await saveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(destination.IsPaused);
        await isolation.WaitAsync(TimeSpan.FromSeconds(5), default); // The start of the pause.
        await isolation.WaitAsync(TimeSpan.FromSeconds(5), default); // The late answer arrives before SaveAsync commits.

        // Probe runs before SaveAsync has committed the put-off row, so the early claim comes back empty.
        await isolation.TurnAsync(dispatcher, default);
        Assert.True(destination.IsPaused, "An empty probe while the pausing batch is still saving must not end the pause and strand its rows.");

        // Once SaveAsync commits, the row is visible and the immediate re-probe confirms and ends the pause.
        store.Early.Enqueue([row]);
        allowSave.SetResult();
        await dispatch;

        await isolation.WaitAsync(TimeSpan.FromSeconds(5), default);
        await isolation.TurnAsync(dispatcher, default);
        Assert.False(destination.IsPaused);
        Assert.Equal(row.Id, Assert.Single(store.Batches[1].Confirmed!));
    }

    [Fact]
    public async Task PutOffSavedAfterPauseEnded_TriggersImmediateRelease()
    {
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        var row1 = Row(Hung);
        var row2 = Row(Hung);
        var store = new EarlyStore(row1);
        var dispatcher = Dispatcher(store, broker, o => o.IsolationTimes = Times with { Sweep = TimeSpan.FromMinutes(5) });
        var isolation = dispatcher.Isolation!;
        var destination = isolation.Of(Hung);

        await dispatcher.DispatchAsync();
        Assert.True(destination.IsPaused);

        // Second batch puts off row2, paused inside SaveAsync while a probe answers and ends the pause.
        var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Rows = [row2];
        store.BeforeSave = async () =>
        {
            saveEntered.TrySetResult();
            await allowSave.Task;
        };
        var batch2 = dispatcher.DispatchAsync().AsTask();
        await saveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        broker.Set(Hung, Way.Answers);
        destination.AnsweredLate(TimeSpan.FromMilliseconds(50));
        store.Early.Enqueue([row1]);
        await isolation.TurnAsync(dispatcher, default); // Probe confirms row1, ends pause, starts release.
        await isolation.TurnAsync(dispatcher, default); // Release sees empty (row2 not saved yet) and finishes.
        Assert.False(destination.IsPaused);

        // Now batch2 finishes saving row2 while the destination is already unpaused: release must run immediately without waiting for sweep.
        store.BeforeSave = null;
        store.Early.Enqueue([row2]);
        allowSave.SetResult();
        await batch2;

        await isolation.TurnAsync(dispatcher, default);
        Assert.Contains(store.Batches, b => b.Confirmed is { Length: 1 } c && c[0] == row2.Id);
    }

    [Fact]
    public async Task PutOffSavedBetweenProbePages_DoesNotEndPauseBeforeRowsAreSeen()
    {
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        var row1 = Row(Hung);
        var row2 = Row(Hung);
        var store = new EarlyStore(row1);
        var dispatcher = Dispatcher(store, broker, o => o.IsolationTimes = Times with { Sweep = TimeSpan.FromMinutes(5) });
        var isolation = dispatcher.Isolation!;
        var destination = isolation.Of(Hung);

        await dispatcher.DispatchAsync();
        Assert.True(destination.IsPaused);

        // Page 1 returns empty with a continuation cursor (simulating >100,000 waiting rows of another destination).
        destination.AnsweredLate(TimeSpan.FromMilliseconds(50));
        store.EarlyPages.Enqueue(([], new OutboxEarlyPosition(DateTime.UtcNow, OutboxMessageIds.New()), false));
        await isolation.TurnAsync(dispatcher, default);
        Assert.True(destination.IsPaused);

        // Between page 1 and page 2, another batch puts off and commits row2 at a position earlier than page 2's cursor.
        store.Rows = [row2];
        await dispatcher.DispatchAsync();

        // Page 2 reaches the end of the table without seeing row2: the pause must NOT end because PutOffVersion moved since page 1.
        store.EarlyPages.Enqueue(([], null, false));
        await isolation.TurnAsync(dispatcher, default);
        Assert.True(destination.IsPaused, "A put-off committed between pages of an empty probe walk must not end the pause and strand its rows.");

        // Immediate re-probe from the start now sees row2 and confirms it.
        broker.Set(Hung, Way.Answers);
        store.Early.Enqueue([row2]);
        await isolation.TurnAsync(dispatcher, default);
        Assert.False(destination.IsPaused);
        Assert.Contains(store.Batches, b => b.Confirmed is { Length: 1 } c && c[0] == row2.Id);
    }

    [Fact]
    public async Task ThrowingLoggerOnPauseStart_DoesNotLeakPendingPutOffCount()
    {
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        var store = new EarlyStore(Row(Hung));
        var logger = new ThrowingOnWarningLogger { ThrowOnce = true };
        var dispatcher = Dispatcher(store, broker, o => o.IsolationTimes = Times with { Sweep = TimeSpan.FromMinutes(5) },
            logger: logger);
        var isolation = dispatcher.Isolation!;
        var destination = isolation.Of(Hung);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchAsync().AsTask());
        Assert.True(destination.IsPaused);

        // Nothing was saved to the store. An empty probe must be able to end the pause instead of staying stuck on a leaked save count.
        destination.AnsweredLate(TimeSpan.FromMilliseconds(50));
        await isolation.TurnAsync(dispatcher, default);
        Assert.False(destination.IsPaused, "A throwing logger during PauseStarted must not leak _savingPutOff and prevent empty probes from ending the pause.");
    }

    [Fact]
    public async Task ThrowingClockOnPauseStart_DoesNotPauseOrLeakPendingPutOffCount()
    {
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        var store = new EarlyStore(Row(Hung));
        var clock = new ThrowingClock { ThrowNext = true };
        var dispatcher = Dispatcher(store, broker, o => o.IsolationTimes = Times with { Sweep = TimeSpan.FromMinutes(5) },
            timeProvider: clock);
        var isolation = dispatcher.Isolation!;
        var destination = isolation.Of(Hung);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchAsync().AsTask());
        Assert.False(destination.IsPaused);

        // Now allow the clock to work: pause starts normally, nothing was saved earlier, and an empty probe ends the pause cleanly.
        clock.ThrowNext = false;
        await dispatcher.DispatchAsync();
        Assert.True(destination.IsPaused);
        destination.AnsweredLate(TimeSpan.FromMilliseconds(50));
        await isolation.TurnAsync(dispatcher, default);
        Assert.False(destination.IsPaused);
    }

    [Fact]
    public async Task ThrowingSaveDurationListenerAfterCommit_StillTriggersImmediateRelease()
    {
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        var row1 = Row(Hung);
        var row2 = Row(Hung);
        var store = new EarlyStore(row1);
        var dispatcher = Dispatcher(store, broker, o => o.IsolationTimes = Times with { Sweep = TimeSpan.FromMinutes(5) });
        var isolation = dispatcher.Isolation!;
        var destination = isolation.Of(Hung);

        await dispatcher.DispatchAsync();
        Assert.True(destination.IsPaused);

        var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Rows = [row2];
        store.BeforeSave = async () =>
        {
            saveEntered.TrySetResult();
            await allowSave.Task;
        };

        var scope = new AsyncLocal<bool>();
        var throwOnSaveMetric = false;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == OutboxInstrumentation.MeterName && instrument.Name == "outbox.save_duration")
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
        {
            if (scope.Value && Volatile.Read(ref throwOnSaveMetric))
            {
                Volatile.Write(ref throwOnSaveMetric, false);
                throw new InvalidOperationException("save metric listener failed");
            }
        });
        listener.Start();

        scope.Value = true;
        var batch2 = dispatcher.DispatchAsync().AsTask();
        scope.Value = false;
        await saveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        broker.Set(Hung, Way.Answers);
        destination.AnsweredLate(TimeSpan.FromMilliseconds(50));
        store.Early.Enqueue([row1]);
        await isolation.TurnAsync(dispatcher, default); // Probe confirms row1, ends pause, starts release.
        await isolation.TurnAsync(dispatcher, default); // Release finishes before row2 commits.
        Assert.False(destination.IsPaused);

        // SaveAsync commits row2, then the OutboxSaveDuration metric listener throws. Immediate release must still run.
        store.BeforeSave = null;
        store.Early.Enqueue([row2]);
        Volatile.Write(ref throwOnSaveMetric, true);
        allowSave.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => batch2);

        await isolation.TurnAsync(dispatcher, default);
        Assert.Contains(store.Batches, b => b.Confirmed is { Length: 1 } c && c[0] == row2.Id);
    }

    [Fact]
    public void TryEndPauseIfEmpty_IsAtomicAgainstConcurrentPutOffSave()
    {
        var broker = new ImitatedBroker();
        var store = new EarlyStore();
        var dispatcher = Dispatcher(store, broker, o => o.IsolationTimes = Times with { Sweep = TimeSpan.FromMinutes(5) });
        var destination = dispatcher.Isolation!.Of(Hung);

        // Start a pause and finish the initial put-off save.
        Assert.False(destination.OwnFailure(destination.StartSend(), recordPutOff: true));
        destination.EndPutOff(saved: true);
        var versionBeforeProbe = destination.PutOffVersion;

        // Case A: a concurrent put-off starts and commits after the walk captured its version, before TryEndPauseIfEmpty runs.
        destination.BeginPutOff();
        destination.EndPutOff(saved: true);
        Assert.False(destination.TryEndPauseIfEmpty(versionBeforeProbe, out var probeNow));
        Assert.True(destination.IsPaused);
        Assert.True(probeNow);

        // Case B: TryEndPauseIfEmpty sees the current version and no in-flight saves, so it atomically ends the pause.
        // A save that runs after it immediately schedules a release instead of stranding rows.
        var latestVersion = destination.PutOffVersion;
        Assert.True(destination.TryEndPauseIfEmpty(latestVersion, out probeNow));
        Assert.False(destination.IsPaused);
        Assert.False(probeNow);

        destination.BeginPutOff();
        destination.EndPutOff(saved: true);
        Assert.True(destination.TakeReleaseAfterSave());
    }

    [Fact]
    public async Task SendThatTheClientNeverTook_IsReleased_AndReadsNothingAfterItsBatch()
    {
        // The client takes one message; the others wait for it and are taken back at the limit.
        var publisher = new BlockedClient();
        var store = new EarlyStore(Rows(Healthy, 4));
        var dispatcher = Dispatcher(store, publisher);

        var result = await dispatcher.DispatchAsync();

        Assert.Equal((1, 0, 3, false), (result.Acknowledged, result.Retried, result.Released, result.PublisherUnavailable));
        Assert.False(dispatcher.Isolation!.Of(Healthy).IsPaused);
        Assert.Equal(0, publisher.Waiting);
        Assert.True(store.Batches[0].Disposed);
    }

    [Fact]
    public async Task NameOfADestination_ComesFromTheOption_IsAskedOnce_AndIsStoredAsTheMarkIsCompared()
    {
        var asked = 0;
        var name = "orders\0" + new string('x', 3000);
        var broker = new ImitatedBroker();
        broker.Set(Hung, Way.Hangs);
        var store = new EarlyStore([Row(Hung), Row(Hung), Row(Healthy)]);
        var dispatcher = Dispatcher(store, broker, o => o.DestinationForType = type =>
        {
            asked++;
            return type == Hung ? name : null;
        });
        await dispatcher.DispatchAsync();
        await dispatcher.DispatchAsync();

        Assert.Equal(2, asked);
        var isolation = dispatcher.Isolation!;
        Assert.Equal(OutboxErrorText.ForStorage("Paused: " + name), isolation.Of(Hung).Mark);
        Assert.Equal(isolation.Of(Hung).Mark, OutboxErrorText.ForStorage(isolation.Of(Hung).Mark));
        Assert.All(store.Batches[0].Failures!, f => Assert.Equal(isolation.Of(Hung).Mark, f.Error));
        Assert.Equal($"Paused: type {Healthy}", isolation.Of(Healthy).Mark);
    }

    [Fact]
    public async Task NameThatThrows_EndsTheBatchAndChargesNobody()
    {
        var store = new EarlyStore(Rows(Healthy, 3));
        var dispatcher = Dispatcher(store, new ImitatedBroker(), static o => o.DestinationForType = static _ => throw new FormatException("bad map"));
        await Assert.ThrowsAsync<FormatException>(() => dispatcher.DispatchAsync().AsTask());
        Assert.All(store.Batches, static b => Assert.True(b.Failures is null or { Length: 0 }));
    }

    private static OutboxStoredMessage RowFor(string? queue) =>
        queue is null ? Row(Healthy) : Row(Healthy).WithMetadata(OutboxMetadata.Format(null, null, null, null, queue)!);

    /// <summary>One type, two queues and its subscribers: only the rows of the queue that hangs are put off, as often as they are read.</summary>
    [Fact]
    public async Task HangingQueue_PausesItsOwnRows_AndNoOtherRowsOfTheType()
    {
        const string Sick = "isolation.sick", Well = "isolation.well";
        OutboxQueues.Add(Sick, Well);
        var broker = new ImitatedBroker();
        broker.Queues[Sick] = Way.Hangs;
        OutboxStoredMessage[] rows = [.. Enumerable.Range(0, 60).Select(i => RowFor(i % 3 == 0 ? Sick : i % 3 == 1 ? Well : null))];
        var store = new EarlyStore(rows);
        var dispatcher = Dispatcher(store, broker);

        var result = await dispatcher.DispatchAsync();

        Assert.Equal((40, 20, 20), (result.Acknowledged, result.Retried, result.PutOff));
        Assert.Equal(rows.Where((_, i) => i % 3 != 0).Select(row => row.Id).Order(), broker.Taken.Order());
        Assert.Equal(rows.Where((_, i) => i % 3 == 0).Select(row => row.Id).Order(), store.Batches[0].Failures!.Select(failure => failure.Id).Order());
        Assert.All(store.Batches[0].Failures!, failure => Assert.Equal($"Paused: queue {Sick}", failure.Error));
        var isolation = dispatcher.Isolation!;
        Assert.Equal((true, false, false), (isolation.Of(Healthy, Sick).IsPaused, isolation.Of(Healthy, Well).IsPaused, isolation.Of(Healthy).IsPaused));
        // The queue is the destination, whatever the type of the message.
        Assert.Same(isolation.Of(Healthy, Sick), isolation.Of(Hung, Sick));

        var tried = broker.Sends.Count(sent => sent.Queue == Sick);
        result = await dispatcher.DispatchAsync();
        Assert.Equal((40, 20), (result.Acknowledged, result.PutOff));
        Assert.Equal(tried, broker.Sends.Count(sent => sent.Queue == Sick));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RowThatCannotReachItsQueue_IsNotSent_AndAddsNoDestination(bool sendsToQueues)
    {
        OutboxQueues.Add("isolation.known");
        var broker = new ImitatedBroker { SendsToQueues = sendsToQueues };
        var store = new EarlyStore(RowFor(sendsToQueues ? "isolation.unknown" : "isolation.known"), RowFor(null), RowFor(null));
        var dispatcher = Dispatcher(store, broker);

        var result = await dispatcher.DispatchAsync();

        Assert.Equal((2, 0, 0, false), (result.Acknowledged, result.Retried, result.PutOff, result.PublisherUnavailable));
        Assert.Equal(2, broker.Sends.Count);
        Assert.All(broker.Sends, sent => Assert.Null(sent.Queue));
        Assert.Equal([$"type {Healthy}"], dispatcher.Isolation!.Names);
    }

    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);
    private static readonly OutboxIsolationTimes Times = new() { ProbeLimit = Limit, Questions = TimeSpan.FromMilliseconds(300) };

    private static OutboxStoredMessage Row(int typeId, Guid? id = null, int retryCount = 0) =>
        new(id ?? OutboxMessageIds.New(), typeId, new byte[] { 1 }, retryCount, OutboxContentFormat.Raw, OutboxContentEncoding.None);

    private static OutboxStoredMessage[] Rows(int typeId, int count) => Enumerable.Range(0, count).Select(_ => Row(typeId)).ToArray();

    private static OutboxDispatcher Dispatcher(IOutboxStore store, IOutboxPublisher publisher, Action<OutboxOptions>? configure = null, bool start = true,
        ILogger<OutboxDispatcher>? logger = null, TimeProvider? timeProvider = null)
    {
        var options = new OutboxOptions
        {
            BatchSize = 100, PublishParallelism = 4, PublishBatchTimeout = TimeSpan.FromSeconds(10), DestinationTimeout = Limit, IsolationTimes = Times,
        };
        configure?.Invoke(options);
        var dispatcher = new OutboxDispatcher(store, publisher, Options.Create(options), logger ?? NullLogger<OutboxDispatcher>.Instance, timeProvider);
        if (start) dispatcher.Isolation!.Start();
        return dispatcher;
    }

    private static ServiceProvider Host(int? milliseconds, IOutboxPublisher? publisher, IOutboxStore store, Action<OutboxOptions>? configure = null, bool workers = true)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(store);
        if (publisher is not null) services.AddSingleton(publisher);
        services.AddOutboxDispatcher();
        if (workers) services.AddOutboxProcessorBackgroundService();
        services.Configure<OutboxOptions>(o =>
        {
            o.DestinationTimeout = milliseconds is { } value ? TimeSpan.FromMilliseconds(value) : null;
            configure?.Invoke(o);
        });
        return services.BuildServiceProvider();
    }

    private static IHostedService Service(IServiceProvider provider) => provider.GetServices<IHostedService>().OfType<OutboxIsolationService>().Single();

    private sealed class PlainPublisher : IOutboxPublisher
    {
        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => new(OutboxPublishResult.Published);
    }

    private sealed class ThrowingOnWarningLogger : ILogger<OutboxDispatcher>
    {
        internal bool ThrowOnce { get; set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("pause logger failed");
            }
        }
    }

    private sealed class ThrowingClock : TimeProvider
    {
        internal bool ThrowNext { get; set; }
        public override DateTimeOffset GetUtcNow() => ThrowNext ? throw new InvalidOperationException("clock failed") : DateTimeOffset.UtcNow;
    }

    /// <summary>A client whose buffer holds one message and never empties.</summary>
    private sealed class BlockedClient : IOutboxIsolatingPublisher
    {
        private readonly SemaphoreSlim _room = new(1);
        private int _waiting;
        internal int Waiting => Volatile.Read(ref _waiting);

        public ValueTask<OutboxPublishResult> PublishAsync(OutboxStoredMessage message, CancellationToken ct = default) => throw new NotSupportedException();

        public async ValueTask<OutboxPublishResult> PublishWithinAsync(OutboxStoredMessage message, OutboxSendLimit limit, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _waiting);
            var taken = await _room.WaitAsync(limit.Timeout, ct);
            Interlocked.Decrement(ref _waiting);
            return taken ? OutboxPublishResult.Published : OutboxPublishResult.NotSent;
        }
    }

    /// <summary>Hands out its rows on every read, and to the early claim the batches of <see cref="Early"/>.</summary>
    private sealed class EarlyStore(params OutboxStoredMessage[] rows) : IOutboxStore, IOutboxEarlyClaimStore
    {
        internal OutboxStoredMessage[] Rows { get; set; } = rows;
        internal Func<Task>? BeforeSave { get; set; }
        internal Queue<OutboxStoredMessage[]> Early { get; } = new();
        internal Queue<(OutboxStoredMessage[] Rows, OutboxEarlyPosition? Reached, bool Found)> EarlyPages { get; } = new();
        internal List<FakeOutboxReadBatch> Batches { get; } = [];

        private FakeOutboxReadBatch Batch(OutboxStoredMessage[] messages, bool hookSave = false)
        {
            var beforeSave = hookSave ? BeforeSave : null;
            var batch = new FakeOutboxReadBatch(messages, beforeSave is null ? null : (_, _) => new ValueTask(beforeSave()));
            if (messages.Length > 0) Batches.Add(batch);
            return batch;
        }

        public ValueTask<IOutboxReadBatch> ReadBatchAsync(int batchSize, OutboxReadLane lane = OutboxReadLane.Fresh, CancellationToken ct = default) =>
            new(Batch(Rows, hookSave: true));

        public ValueTask<int> CountPausedAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxEarlyClaim> ClaimEarlyAsync(int limit, string? mark, IReadOnlyCollection<string> exceptMarks, OutboxEarlyPosition? after,
            CancellationToken ct = default)
        {
            if (EarlyPages.TryDequeue(out var page))
                return new(new OutboxEarlyClaim(Batch(page.Rows), page.Reached, page.Found));
            return new(new OutboxEarlyClaim(Batch(Early.TryDequeue(out var next) ? next : []), null, false));
        }

        public ValueTask<IReadOnlyList<OutboxDeadLetter>> GetDeadLettersAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<int> ReplayAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<OutboxBacklog> GetBacklogAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
