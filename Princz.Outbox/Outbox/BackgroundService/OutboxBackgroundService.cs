using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Options;

namespace Princz.Outbox.Outbox.BackgroundService;

internal sealed class OutboxBackgroundService(
    IServiceScopeFactory serviceScopeFactory,
    IOptions<OutboxOptions> outboxOptions,
    ILogger<OutboxBackgroundService> logger,
    OutboxNotifier? notifier = null,
    OutboxPipeline? pipeline = null,
    TimeProvider? timeProvider = null) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly OutboxOptions _options = outboxOptions.Value;
    private readonly OutboxNotifier _notifier = notifier ?? new OutboxNotifier();
    private readonly OutboxPipeline _pipeline = pipeline ?? new OutboxPipeline(serviceScopeFactory, outboxOptions);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ResiliencePipeline _workerRetry = CreateWorkerRetry(timeProvider, logger);
    private readonly ResiliencePipeline<BatchProgress> _publisherRetry = CreatePublisherRetry(timeProvider);
    private int _totalIterations;
    private int _totalProcessedMessages;
    private int _consecutiveOutages;

    private readonly record struct BatchProgress(bool MayHaveMore, int ConsecutiveOutages);

    public void SignalNewMessages() => _notifier.SignalNewMessages();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OutboxLogger.LogStarting(logger);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var poller = PollAsync(lifetime.Token);
        _notifier.SignalNewMessages();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _notifier.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    await DrainUntilIdleAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    await RetryFailedDrainAsync(ex, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            OutboxLogger.LogOperationCancelled(logger);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await poller.ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            OutboxLogger.LogFinished(logger, _totalIterations, _totalProcessedMessages);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask DrainUntilIdleAsync(CancellationToken ct)
    {
        BatchProgress progress;
        do
        {
            progress = await ProcessBatchAsync(ct).ConfigureAwait(false);
            if (progress.ConsecutiveOutages > 0)
                progress = await RetryPublisherOutageAsync(progress, ct).ConfigureAwait(false);
        } while (progress.MayHaveMore && !ct.IsCancellationRequested);
    }

    private ValueTask RetryFailedDrainAsync(Exception firstError, CancellationToken ct)
    {
        // Give Polly the failure we already observed. Only a retry runs another drain.
        Exception? pendingError = firstError;
        return _workerRetry.ExecuteAsync(token =>
        {
            if (pendingError is { } error)
            {
                pendingError = null;
                return ValueTask.FromException(error);
            }

            return RunSignaledDrainAsync(token);
        }, ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask RunSignaledDrainAsync(CancellationToken ct)
    {
        _notifier.SignalNewMessages();
        await _notifier.WaitAsync(ct).ConfigureAwait(false);
        await DrainUntilIdleAsync(ct).ConfigureAwait(false);
    }

    private ValueTask<BatchProgress> RetryPublisherOutageAsync(BatchProgress firstOutage, CancellationToken ct)
    {
        // Reuse the first outage result so the first retry still waits before reading more rows.
        BatchProgress? pendingOutage = firstOutage;
        return _publisherRetry.ExecuteAsync(token =>
        {
            if (pendingOutage is { } outage)
            {
                pendingOutage = null;
                return ValueTask.FromResult(outage);
            }

            return ProcessBatchAsync(token);
        }, ct);
    }

    private static ResiliencePipeline CreateWorkerRetry(TimeProvider? timeProvider, ILogger logger) =>
        new ResiliencePipelineBuilder { TimeProvider = timeProvider }
            .AddRetry(new RetryStrategyOptions
            {
                Name = "outbox-worker-error",
                MaxRetryAttempts = int.MaxValue,
                BackoffType = DelayBackoffType.Linear,
                Delay = TimeSpan.FromSeconds(2),
                MaxDelay = TimeSpan.FromSeconds(30),
                ShouldHandle = static args => ValueTask.FromResult(
                    args.Outcome.Exception is not null && !args.Context.CancellationToken.IsCancellationRequested),
                OnRetry = args =>
                {
                    OutboxLogger.LogProcessorTickFailed(logger, args.Outcome.Exception!, args.AttemptNumber + 1);
                    return default;
                }
            })
            .Build();

    private static ResiliencePipeline<BatchProgress> CreatePublisherRetry(TimeProvider? timeProvider) =>
        new ResiliencePipelineBuilder<BatchProgress> { TimeProvider = timeProvider }
            .AddRetry(new RetryStrategyOptions<BatchProgress>
            {
                Name = "outbox-publisher-outage",
                MaxRetryAttempts = int.MaxValue,
                ShouldHandle = static args => ValueTask.FromResult(
                    args.Outcome.Exception is null && args.Outcome.Result.ConsecutiveOutages > 0),
                // Worker errors can interrupt this pipeline while the broker is still unavailable.
                DelayGenerator = static args => ValueTask.FromResult<TimeSpan?>(
                    GetPublisherOutageDelay(args.Outcome.Result.ConsecutiveOutages))
            })
            .Build();

    private static TimeSpan GetPublisherOutageDelay(int consecutiveOutages)
    {
        const int maxDelaySeconds = 30;
        return consecutiveOutages >= 6
            ? TimeSpan.FromSeconds(maxDelaySeconds)
            : TimeSpan.FromSeconds(1 << (consecutiveOutages - 1));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

    private async ValueTask PollAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.OutboxProcessorFrequencySeconds), _timeProvider);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            _notifier.SignalNewMessages();
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    private async ValueTask<BatchProgress> ProcessBatchAsync(CancellationToken cancellationToken)
    {
        OutboxLogger.LogStartingIteration(logger, ++_totalIterations);
        OutboxDispatchResult result;
        bool mayHaveMore;
        Exception? error = null;
        if (_options.ConcurrentBatches > 1)
        {
            (result, mayHaveMore, error) = await _pipeline.DrainAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            result = await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(cancellationToken).ConfigureAwait(false);
            mayHaveMore = OutboxPipeline.MayHaveMore(result, _options.OutboxProcessorBatchSize);
        }
        _totalProcessedMessages += result.Published;
        OutboxLogger.LogIterationCompleted(logger, _totalIterations, result.Published, _totalProcessedMessages);
        if (result.PublisherUnavailable)
            OutboxLogger.LogPublisherUnavailable(logger, ++_consecutiveOutages);
        else if (_consecutiveOutages > 0)
        {
            OutboxLogger.LogPublisherRecovered(logger, _consecutiveOutages);
            _consecutiveOutages = 0;
        }
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return new BatchProgress(mayHaveMore, _consecutiveOutages);
    }
}

