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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OutboxLogger.LogStarting(logger);
        dispatchState?.WorkerStarted(_timeProvider.GetUtcNow());
        var poll = PollAsync(stoppingToken); // ends only when the host stops; awaited in the finally
        notifier.Wake(); // drain any backlog left from before startup

        var consecutiveErrors = 0;
        try
        {
            while (true)
            {
                await notifier.WaitAsync(stoppingToken);
                try
                {
                    // Drains until idle here, not in helper methods: this method's box lives as long as the worker, while a
                    // helper's pooled box is rented and returned on different threads every wake and often misses its cache.
                    bool mayHaveMore;
                    do
                    {
                        mayHaveMore = Record(await pipeline.DrainAsync(stoppingToken));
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
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            // The loop above ends only on a stop, which also ends the poll; awaiting it keeps it from outliving the worker.
            try { await poll; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            OutboxLogger.LogFinished(logger, _totalIterations, _totalProcessedMessages);
        }
    }

    /// <summary>Counts and logs one drain, tracks an outage, and rethrows the drain's error. Returns whether rows may be left.</summary>
    private bool Record(in OutboxDrainResult drained)
    {
        var (result, mayHaveMore, error) = drained;
        _totalProcessedMessages += result.Acknowledged;
        OutboxLogger.LogIterationCompleted(logger, ++_totalIterations, result.Acknowledged, _totalProcessedMessages);
        if (result.PublisherUnavailable)
        {
            OutboxLogger.LogPublisherUnavailable(logger, ++_consecutiveOutages);
            dispatchState?.OutageStarted(_timeProvider.GetUtcNow());
        }
        // A failed read says nothing about the broker, so only a clean drain ends an outage.
        else if (_consecutiveOutages > 0 && error is null)
        {
            OutboxLogger.LogPublisherRecovered(logger, _consecutiveOutages);
            _consecutiveOutages = 0;
        }
        // The state's outage ends only when a drain shows the broker working: a drain whose messages were charged instead
        // (ChargeUnavailableAfter) or all failed proves nothing, so the worker's own count may end before it.
        if (error is null && !result.PublisherUnavailable && (result.Acknowledged > 0 || result.Acquired == 0)) dispatchState?.OutageEnded();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return mayHaveMore;
    }

    /// <summary>Linear backoff after a worker error: 2, 4 ... 30 seconds.</summary>
    internal static TimeSpan GetErrorDelay(int consecutiveErrors) =>
        TimeSpan.FromSeconds(Math.Min(ErrorDelayStepSeconds * consecutiveErrors, MaxDelaySeconds));

    private const int ErrorDelayStepSeconds = 2;
    private const int MaxDelaySeconds = 30;
    // 1 << 4 is the last doubled delay (16 s).
    private const int OutageDelayDoublings = 5;

    /// <summary>1, 2, 4, 8, 16, then 30 seconds.</summary>
    internal static TimeSpan GetPublisherOutageDelay(int consecutiveOutages) =>
        TimeSpan.FromSeconds(consecutiveOutages > OutageDelayDoublings ? MaxDelaySeconds : 1 << (consecutiveOutages - 1));

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.PollInterval, _timeProvider);
        while (await timer.WaitForNextTickAsync(ct))
        {
            notifier.Wake();
            await RefreshOldestPendingAgeAsync(ct);
        }
    }

    private static readonly TimeSpan OldestPendingRefreshInterval = TimeSpan.FromSeconds(5);
    private DateTimeOffset _oldestPendingRefreshedAt = DateTimeOffset.MinValue;

    /// <summary>Feeds the outbox.oldest_pending_age and outbox.dead_letters gauges with one cheap query, at most every 5 seconds.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask RefreshOldestPendingAgeAsync(CancellationToken ct)
    {
        if (store is null) return;
        var now = _timeProvider.GetUtcNow();
        if (now - _oldestPendingRefreshedAt < OldestPendingRefreshInterval) return;
        _oldestPendingRefreshedAt = now;
        // The poll loop waits for this query before its next wake, so a hung database may hold it up to this limit, not forever.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(OldestPendingRefreshInterval);
        try
        {
            var (oldest, deadLetters) = await store.GetBacklogAsync(limit.Token);
            var ageSeconds =
                oldest is { } written ? Math.Max(0, (now.UtcDateTime - written).TotalSeconds) : 0;
            OutboxInstrumentation.OldestPendingAgeSeconds = ageSeconds;
            dispatchState?.PendingAgeRefreshed(TimeSpan.FromSeconds(ageSeconds));
            if (deadLetters is { } count) OutboxInstrumentation.DeadLetterCount = count;
        }
        // ponytail: a failed refresh keeps the last value and is not logged; the drain hits the same database and logs it.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { }
    }
}
