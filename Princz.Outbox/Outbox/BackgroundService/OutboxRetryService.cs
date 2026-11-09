using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// The retry lane: every <see cref="OutboxOptions.RetryPollInterval"/>, dispatches the retries whose time has come, one batch
/// at a time, until a batch comes back short. It runs beside the fresh drain of <see cref="OutboxBackgroundService"/> with the
/// same dispatcher, so retries and dead letters are counted the same way, but neither stream waits behind the other
/// (experiment E1). A broker outage and an error pause it with the same delays as the fresh drain; nothing stops the host.
/// </summary>
/// <remarks>One batch at a time, so it holds at most one dispatch connection.</remarks>
internal sealed class OutboxRetryService(
    IOptions<OutboxOptions> options,
    ILogger<OutboxRetryService> logger,
    OutboxPipeline pipeline,
    TimeProvider? timeProvider = null) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        using var timer = new PeriodicTimer(settings.RetryPollInterval, _timeProvider);
        int outages = 0, errors = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    OutboxDispatchResult result;
                    do
                    {
                        result = await pipeline.RunBatchAsync(OutboxReadLane.Due, stoppingToken);
                        if (result.PublisherUnavailable)
                        {
                            // No retries were spent; wait before reading the same rows again.
                            OutboxLogger.LogPublisherUnavailable(logger, ++outages);
                            await Task.Delay(OutboxBackgroundService.GetPublisherOutageDelay(outages), _timeProvider, stoppingToken);
                        }
                        else if (outages > 0)
                        {
                            OutboxLogger.LogPublisherRecovered(logger, outages);
                            outages = 0;
                        }
                    } while (result.PublisherUnavailable || OutboxPipeline.MayHaveMore(result, settings.OutboxProcessorBatchSize));
                    errors = 0;
                }
                // A failed read says nothing about the broker, so it leaves the outage count alone.
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    OutboxLogger.LogProcessorTickFailed(logger, ex, ++errors);
                    await Task.Delay(OutboxBackgroundService.GetErrorDelay(errors), _timeProvider, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
