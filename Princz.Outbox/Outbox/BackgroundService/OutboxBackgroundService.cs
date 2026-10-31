using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Threading.Channels;

namespace Princz.Outbox.Outbox.BackgroundService
{
    internal sealed class OutboxBackgroundService(
        IServiceScopeFactory serviceScopeFactory,
        IOptions<OutboxOptions> outboxOptions,
        ILogger<OutboxBackgroundService> logger) : Microsoft.Extensions.Hosting.BackgroundService
    {
        /// <summary>
        /// Stable per-process identity for lease ownership.
        /// Format: {MachineName}-{random guid without dashes}.
        /// </summary>
        private static readonly string _instanceId =
            $"{Environment.MachineName}-{Guid.NewGuid():N}";

        private readonly OutboxOptions _outboxOptions = outboxOptions.Value;

        /// <summary>
        /// Bounded channel (capacity 1, drop-oldest) used to wake the loop immediately
        /// when new messages are committed rather than waiting for the next timer tick.
        /// </summary>
        private readonly Channel<DateTimeOffset> _wakeupChannel = Channel.CreateBounded<DateTimeOffset>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

        private int _totalIterations;
        private int _totalProcessedMessages;

        /// <summary>
        /// Signal the background service that new messages are available.
        /// Call this after a UoW commit to trigger immediate processing instead of
        /// waiting for the next PeriodicTimer tick.
        /// Non-blocking — if the channel is already full the signal is silently dropped.
        /// </summary>
        public void SignalNewMessages() =>
            _wakeupChannel.Writer.TryWrite(DateTimeOffset.UtcNow);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            OutboxLogger.LogStarting(logger);

            try
            {
                using var timer = new PeriodicTimer(
                    TimeSpan.FromSeconds(_outboxOptions.OutboxProcessorFrequencySeconds));

                int consecutiveErrors = 0;

                while (!stoppingToken.IsCancellationRequested)
                {
                    // Wait for either a wakeup signal or the periodic timer — whichever fires first
                    await WaitForTriggerAsync(timer, stoppingToken);

                    if (stoppingToken.IsCancellationRequested)
                        break;

                    // Per-iteration isolation: a single bad iteration must not kill the service
                    try
                    {
                        await ProcessBatchAsync(stoppingToken);
                        consecutiveErrors = 0;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        consecutiveErrors++;
                        OutboxLogger.LogProcessorTickFailed(logger, ex, consecutiveErrors);
                        var backoff = TimeSpan.FromSeconds(Math.Min(consecutiveErrors * 2, 30));
                        await Task.Delay(backoff, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                OutboxLogger.LogOperationCancelled(logger);
            }
            catch (Exception ex)
            {
                OutboxLogger.LogError(logger, ex);
            }
            finally
            {
                OutboxLogger.LogFinished(logger, _totalIterations, _totalProcessedMessages);
            }
        }

        private async Task ProcessBatchAsync(CancellationToken cancellationToken)
        {
            using var scope = serviceScopeFactory.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<OutboxProcessor>();

            var iterationCount = Interlocked.Increment(ref _totalIterations);
            OutboxLogger.LogStartingIteration(logger, iterationCount);

            var processed = await processor.Execute(_instanceId, cancellationToken);
            var total = Interlocked.Add(ref _totalProcessedMessages, processed);

            OutboxLogger.LogIterationCompleted(logger, iterationCount, processed, total);
        }

        /// <summary>
        /// Returns when either the wakeup channel has an item or the periodic timer fires.
        /// Drains any pending wakeup signals before returning.
        /// </summary>
        private async Task WaitForTriggerAsync(PeriodicTimer timer, CancellationToken cancellationToken)
        {
            var timerTask = timer.WaitForNextTickAsync(cancellationToken).AsTask();
            var wakeupTask = _wakeupChannel.Reader.WaitToReadAsync(cancellationToken).AsTask();

            await Task.WhenAny(timerTask, wakeupTask);

            // Drain any buffered wakeup signals so they don't accumulate
            while (_wakeupChannel.Reader.TryRead(out _)) { }
        }
    }
}
