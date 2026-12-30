using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Princz.Outbox;

/// <summary>
/// The fresh lane: waits for a signal (a commit, the poll timer or startup), then drains fresh rows until nothing is left.
/// A broker outage and a worker error each pause with a growing delay on the registered clock before the next attempt.
/// Retries are <see cref="OutboxRetryService"/>'s.
/// </summary>
internal sealed class OutboxBackgroundService(
    IOptions<OutboxOptions> outboxOptions,
    ILogger<OutboxBackgroundService> logger,
    IOutboxNotifier notifier,
    OutboxPipeline pipeline,
    TimeProvider? timeProvider = null,
    IOutboxStore? store = null,
    OutboxDispatchState? dispatchState = null) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly OutboxOptions _options = outboxOptions.Value;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private long _totalIterations;
    private long _totalProcessedMessages;
    private int _consecutiveOutages;
    private volatile bool _draining;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OutboxLogger.LogStarting(logger);
        dispatchState?.WorkerStarted(_timeProvider.GetUtcNow());
        // The poll and the relay end with the worker: on a host stop, and also when the notifier's wait fails. Bound to
        // the host's token alone, the poll would keep a failed worker waiting in the finally until the host stops.
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var poll = PollAsync(ending.Token); // awaited in the finally
        notifier.Wake(); // drain any backlog left from before startup
        // With more than one lane, a drain takes the wakes that arrive while it runs, so an idle lane serves them during a
        // hung batch. One lane has nothing to serve them with, so it waits on the notifier directly.
        var relay = _options.ConcurrentBatches > 1 ? new OutboxWakeRelay(notifier) : null;
        var relaying = relay?.RunAsync(ending.Token) ?? Task.CompletedTask; // ends with the notifier's wait; awaited in the finally

        var consecutiveErrors = 0;
        try
        {
            while (true)
            {
                if (relay is null)
                {
                    await notifier.WaitAsync(stoppingToken);
                    OutboxDispatchTracing.RecordWorkerWake();
                }
                else await relay.WaitAsync();
                _draining = true;
                try
                {
                    // Drains until idle here, not in helper methods: this method's box lives as long as the worker, while a
                    // helper's pooled box is rented and returned on different threads every wake and often misses its cache.
                    bool mayHaveMore;
                    do
                    {
                        mayHaveMore = Record(await pipeline.DrainAsync(relay, stoppingToken));
                        // A drain stops at an outage without spending retries; wait before reading the same rows again.
                        if (_consecutiveOutages > 0)
                            await Task.Delay(GetPublisherOutageDelay(_consecutiveOutages), _timeProvider, stoppingToken);
                    } while ((mayHaveMore || _consecutiveOutages > 0) && !stoppingToken.IsCancellationRequested);
                    consecutiveErrors = 0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    OutboxLogger.LogProcessorTickFailed(logger, ex, ++consecutiveErrors);
                    // A stop cancels the delay, which ends the loop below.
                    await Task.Delay(GetErrorDelay(consecutiveErrors), _timeProvider, stoppingToken);
                    notifier.Wake(); // drain again without waiting for the poll
                }
                _draining = false;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            // Awaiting the poll keeps it from outliving the worker.
            await ending.CancelAsync();
            try { await poll; }
            catch (OperationCanceledException) when (ending.IsCancellationRequested) { }
            await relaying; // the relay keeps a notifier failure for the worker's wait and does not throw itself
            OutboxLogger.LogFinished(logger, _totalIterations, _totalProcessedMessages);
        }
    }

    /// <summary>Counts and logs one drain, tracks an outage, and rethrows the drain's error. Returns whether rows may be left.</summary>
    private bool Record(in OutboxDrainResult drained)
    {
        var (result, mayHaveMore, error) = drained;
        _totalProcessedMessages += result.Acknowledged;
        OutboxLogger.LogIterationCompleted(logger, ++_totalIterations, result.Acknowledged, _totalProcessedMessages);
        // A drain that published, charged or deferred rows before its outage shows that the broker answers, so the pause
        // starts again at one second instead of growing. Rows deferred for a missing destination end every drain this way,
        // and a growing pause would hold back the rows behind a long run of them.
        if (result.PublisherUnavailable && result.Acknowledged + result.Retried > 0) _consecutiveOutages = 0;
        TrackOutage(logger, ref _consecutiveOutages, result.PublisherUnavailable, clean: error is null);
        if (dispatchState is not null) TrackStateOutage(dispatchState, result, clean: error is null);
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return mayHaveMore;
    }

    /// <summary>
    /// Feeds <see cref="OutboxDispatchState.OutageSince"/>, which ends later than the count above: only on a drain that shows
    /// the broker working, or on an empty read after a quiet period. Its remarks give the rules.
    /// </summary>
    private void TrackStateOutage(OutboxDispatchState state, in OutboxDispatchResult result, bool clean)
    {
        var now = _timeProvider.GetUtcNow();
        // A charged batch (ChargeUnavailableAfter) reports no outage, and the result cannot tell it from one whose messages
        // all failed, so during an outage both count as the broker still being down. Rows put off for a paused destination were
        // mostly not even sent, so a drain of only such rows counts as an empty one.
        if (result.PublisherUnavailable || (result.Acquired > result.PutOff && result.Acknowledged == 0 && state.OutageSince is not null))
        {
            _lastUnavailableAt = now;
            if (result.PublisherUnavailable) state.OutageStarted(now);
        }
        // An empty read says little while another instance may hold the rows in a slow failing publish.
        else if (clean && (result.Acknowledged > 0 || now - _lastUnavailableAt >= _options.PublishBatchTimeout + TimeSpan.FromSeconds(OutageEndMarginSeconds)))
        {
            state.OutageEnded();
        }
    }

    private DateTimeOffset _lastUnavailableAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Counts and logs a batch that met an outage, or logs the end of one; shared with <see cref="OutboxRetryService"/>.
    /// Returns whether the batch met an outage.
    /// </summary>
    internal static bool TrackOutage(ILogger logger, ref int consecutiveOutages, bool unavailable, bool clean)
    {
        if (unavailable)
        {
            OutboxLogger.LogPublisherUnavailable(logger, ++consecutiveOutages);
            return true;
        }
        // A failed read says nothing about the broker, so only a clean batch ends an outage.
        if (consecutiveOutages > 0 && clean)
        {
            OutboxLogger.LogPublisherRecovered(logger, consecutiveOutages);
            consecutiveOutages = 0;
        }
        return false;
    }

    /// <summary>
    /// 2, 4, then 5 seconds after a worker error. One read then shows whether the database is back, which costs little, so a
    /// longer pause would only delay the first batch after it.
    /// </summary>
    internal static TimeSpan GetErrorDelay(int consecutiveErrors) =>
        TimeSpan.FromSeconds(Math.Min((long)ErrorDelayStepSeconds * consecutiveErrors, MaxErrorDelaySeconds));

    private const int ErrorDelayStepSeconds = 2;
    private const int MaxErrorDelaySeconds = 5;
    // How long after PublishBatchTimeout an empty read ends an outage (TrackStateOutage).
    private const int OutageEndMarginSeconds = 30;
    // 1 << 2 is the last doubled delay (4 s).
    private const int DoubledOutageDelays = 3;
    private const int MaxOutageDelaySeconds = 5;

    /// <summary>
    /// 1, 2, 4, then 5 seconds. After each pause one batch reads the same rows again, which costs little, so a longer pause
    /// would only delay the first batch after the broker is back.
    /// </summary>
    internal static TimeSpan GetPublisherOutageDelay(int consecutiveOutages) =>
        TimeSpan.FromSeconds(consecutiveOutages > DoubledOutageDelays ? MaxOutageDelaySeconds : 1 << (consecutiveOutages - 1));

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.PollInterval, _timeProvider);
        while (await timer.WaitForNextTickAsync(ct))
        {
            WakeByPoll();
            await RefreshOldestPendingAgeAsync(ct);
        }
    }

    // A worker that is draining finds its messages itself; only an idle one owes them to the poll.
    private void WakeByPoll()
    {
        if (!_draining) pipeline.WokenByPoll();
        notifier.Wake();
    }

    private static readonly TimeSpan OldestPendingRefreshInterval = TimeSpan.FromSeconds(5);
    // A poll tick may come a little early; it still refreshes, so at the default PollInterval every tick does.
    private static readonly TimeSpan OldestPendingRefreshEarly = TimeSpan.FromMilliseconds(500);
    // A row that the Npgsql store's fresh claim bound hid is more than its lag (10 s) old when a query finds it.
    private static readonly TimeSpan HiddenMessageAge = TimeSpan.FromSeconds(10);
    private long? _oldestPendingRefreshTimestamp;

    /// <summary>
    /// Feeds the outbox.oldest_pending_age and outbox.dead_letters gauges with one cheap query, at most every 5 seconds (a
    /// tick up to half a second early counts). When it finds a pending message older than 10 s it wakes the worker once
    /// more: the query may have moved the store's fresh claim bound below a row the previous bound hid, and the wake before
    /// it ran with the previous bound. A younger message cannot have been hidden; it waits for the next wake, so another
    /// version keeps its time to take rows of a type this process does not know.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask RefreshOldestPendingAgeAsync(CancellationToken ct)
    {
        if (store is null) return;
        var now = _timeProvider.GetTimestamp();
        if (_oldestPendingRefreshTimestamp is { } last &&
            _timeProvider.GetElapsedTime(last, now) < OldestPendingRefreshInterval - OldestPendingRefreshEarly)
        {
            return;
        }
        _oldestPendingRefreshTimestamp = now;
        // The poll loop waits for this query before its next wake, so a hung database may hold it up to this limit, not forever.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(OldestPendingRefreshInterval);
        try
        {
            var (oldest, deadLetters) = await store.GetBacklogAsync(limit.Token);
            OutboxInstrumentation.RecordOldestPending(oldest, _timeProvider);
            dispatchState?.OldestPendingObserved(oldest);
            OutboxInstrumentation.RecordDeadLetterCount(deadLetters);
            if (_timeProvider.GetUtcNow().UtcDateTime - oldest > HiddenMessageAge) WakeByPoll();
        }
        // Keep the last observed timestamp; the drain logs failures against the same database.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            OutboxInstrumentation.RecordDeadLetterCount(null);
        }
    }
}

/// <summary>Registered by AddOutboxProcessorBackgroundService: this process dispatches.</summary>
#pragma warning disable S2094 // A DI marker: its registration is the information.
internal sealed class OutboxWorkerMarker;
#pragma warning restore S2094
