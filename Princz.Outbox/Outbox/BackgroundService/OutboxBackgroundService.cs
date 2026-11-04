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
    OutboxNotifier? notifier = null) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly string _instanceId = $"{Environment.MachineName}-{Guid.NewGuid():N}";
    private readonly OutboxOptions _options = outboxOptions.Value;
    private readonly OutboxNotifier _notifier = notifier ?? new OutboxNotifier();
    private int _totalIterations;
    private int _totalProcessedMessages;
    private int _consecutiveOutages;

    public void SignalNewMessages() => _notifier.SignalNewMessages();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OutboxLogger.LogStarting(logger);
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
                    int acquired;
                    do
                    {
                        acquired = await ProcessBatchAsync(stoppingToken).ConfigureAwait(false);
                        if (_consecutiveOutages > 0)
                            await Task.Delay(TimeSpan.FromSeconds(Math.Min(1 << Math.Min(_consecutiveOutages - 1, 5), 30)), stoppingToken).ConfigureAwait(false);
                    } while (acquired > 0 && !stoppingToken.IsCancellationRequested);
                    consecutiveErrors = 0;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    OutboxLogger.LogProcessorTickFailed(logger, ex, ++consecutiveErrors);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(consecutiveErrors * 2, 30)), stoppingToken).ConfigureAwait(false);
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

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.OutboxProcessorFrequencySeconds));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            _notifier.SignalNewMessages();
    }

    private async Task<int> ProcessBatchAsync(CancellationToken cancellationToken)
    {
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        if (_options.ConcurrentBatches > 1)
        {
            OutboxLogger.LogStartingIteration(logger, ++_totalIterations);
            var result = await scope.ServiceProvider.GetRequiredService<OutboxPipeline>().DispatchAsync(_instanceId, cancellationToken).ConfigureAwait(false);
            _totalProcessedMessages += result.Published;
            OutboxLogger.LogIterationCompleted(logger, _totalIterations, result.Published, _totalProcessedMessages);
            if (result.PublisherUnavailable) OutboxLogger.LogPublisherUnavailable(logger, ++_consecutiveOutages);
            else if (_consecutiveOutages > 0)
            {
                OutboxLogger.LogPublisherRecovered(logger, _consecutiveOutages);
                _consecutiveOutages = 0;
            }
            return result.Acquired;
        }
        var processor = scope.ServiceProvider.GetRequiredService<OutboxProcessor>();
        OutboxLogger.LogStartingIteration(logger, ++_totalIterations);
        var published = await processor.Execute(_instanceId, cancellationToken).ConfigureAwait(false);
        _totalProcessedMessages += published;
        OutboxLogger.LogIterationCompleted(logger, _totalIterations, published, _totalProcessedMessages);
        if (processor.LastPublisherUnavailable)
            OutboxLogger.LogPublisherUnavailable(logger, ++_consecutiveOutages);
        else if (_consecutiveOutages > 0)
        {
            OutboxLogger.LogPublisherRecovered(logger, _consecutiveOutages);
            _consecutiveOutages = 0;
        }
        return processor.LastAcquiredCount;
    }
}

