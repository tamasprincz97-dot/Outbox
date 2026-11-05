using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Options;

namespace Princz.Outbox.Outbox.BackgroundService;

internal sealed class OutboxBackgroundService(
    IServiceScopeFactory serviceScopeFactory,
    IOptions<OutboxOptions> outboxOptions,
    ILogger<OutboxBackgroundService> logger,
    OutboxNotifier? notifier = null,
    OutboxPipeline? pipeline = null,
    OutboxCommittedBatchQueue? committedBatches = null,
    TimeProvider? timeProvider = null) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly string _instanceId = $"{Environment.MachineName}-{Guid.NewGuid():N}";
    private readonly OutboxOptions _options = outboxOptions.Value;
    private readonly OutboxNotifier _notifier = notifier ?? new OutboxNotifier();
    private readonly OutboxPipeline _pipeline = pipeline ?? new OutboxPipeline(serviceScopeFactory, outboxOptions, committedBatches);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private int _totalIterations;
    private int _totalProcessedMessages;
    private int _consecutiveOutages;

    public void SignalNewMessages() => _notifier.SignalNewMessages();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OutboxLogger.LogStarting(logger);
        // Not disposed on exit: cancellation can finish this method before later-run callbacks, and disposing here would drop this one.
        _ = stoppingToken.Register(static queue => ((OutboxCommittedBatchQueue?)queue)?.MarkDispatcherStopped(), committedBatches);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var poller = PollAsync(lifetime.Token);
        _notifier.SignalNewMessages();
        try
        {
            var consecutiveErrors = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                await _notifier.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    bool mayHaveMore;
                    do
                    {
                        mayHaveMore = await ProcessBatchAsync(stoppingToken).ConfigureAwait(false);
                        if (_consecutiveOutages > 0)
                            await Task.Delay(TimeSpan.FromSeconds(Math.Min(1 << Math.Min(_consecutiveOutages - 1, 5), 30)), _timeProvider, stoppingToken).ConfigureAwait(false);
                    } while (mayHaveMore && !stoppingToken.IsCancellationRequested);
                    consecutiveErrors = 0;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    OutboxLogger.LogProcessorTickFailed(logger, ex, ++consecutiveErrors);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(consecutiveErrors * 2, 30)), _timeProvider, stoppingToken).ConfigureAwait(false);
                    _notifier.SignalNewMessages();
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

    private async ValueTask PollAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.OutboxProcessorFrequencySeconds), _timeProvider);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            _notifier.SignalNewMessages();
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    private async ValueTask<bool> ProcessBatchAsync(CancellationToken cancellationToken)
    {
        OutboxLogger.LogStartingIteration(logger, ++_totalIterations);
        OutboxDispatchResult result;
        bool mayHaveMore;
        Exception? error = null;
        if (_options.ConcurrentBatches > 1)
        {
            (result, mayHaveMore, error) = await _pipeline.DrainAsync(_instanceId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            result = await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(_instanceId, cancellationToken).ConfigureAwait(false);
            mayHaveMore = OutboxPipeline.MayHaveMore(result, _options.OutboxProcessorBatchSize, committedBatches);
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
        return mayHaveMore;
    }
}

