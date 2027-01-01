using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Princz.Outbox;

/// <summary>
/// With <see cref="OutboxOptions.DestinationTimeout"/> on, fails the start of a host that cannot support it, and then runs the
/// early claim: a loop of its own, so that neither the fresh lane nor the retry lane waits for a probe. Also warns at startup
/// when registered queue names cannot be served by the publisher.
/// </summary>
/// <remarks>One batch at a time, so it holds at most one dispatch connection. The dispatcher is otherwise built at the first batch,
/// where an error would only be logged and repeated.</remarks>
internal sealed class OutboxIsolationService(
    IOptions<OutboxOptions> options,
    ILogger<OutboxIsolationService> logger,
    OutboxPipeline pipeline,
    IServiceProvider services,
    OutboxDispatchState state,
    TimeProvider? timeProvider = null) : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private OutboxDispatcher? _dispatcher;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var isolates = options.Value.IsolatesDestinations;
        if (!isolates && !OutboxQueues.HasNames) return Task.CompletedTask;
        // A host without a publisher only writes, whatever settings it shares with its dispatchers.
        if (services.GetService<IOutboxPublisher>() is not { } publisher) return Task.CompletedTask;
        if (OutboxQueues.HasNames && !publisher.SendsToQueues) OutboxLogger.LogPublisherCannotSendToQueues(logger);
        if (!isolates) return Task.CompletedTask;
        if (services.GetService<OutboxWorkerMarker>() is null)
        {
            throw new InvalidOperationException($"{nameof(OutboxOptions)}.{nameof(OutboxOptions.DestinationTimeout)} needs the background workers, " +
                $"which bring back the rows of a paused destination. Call {nameof(OutboxServiceCollectionExtensions.AddOutboxProcessorBackgroundService)} or remove the setting.");
        }
        _dispatcher = pipeline.Dispatcher;
        // ! The setting is on, so the dispatcher has it; its constructor refuses what cannot support it.
        _dispatcher.Isolation!.Start();
        state.Isolation = _dispatcher.Isolation;
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // ! StartAsync set the dispatcher before it started this.
        var dispatcher = _dispatcher!;
        var isolation = dispatcher.Isolation!;
        var errors = 0;
        isolation.Show();
        try
        {
            while (true)
            {
                try
                {
                    var wait = await isolation.TurnAsync(dispatcher, stoppingToken);
                    errors = 0;
                    if (wait > TimeSpan.Zero) await isolation.WaitAsync(wait, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    OutboxLogger.LogProcessorTickFailed(logger, ex, ++errors);
                    await Task.Delay(OutboxBackgroundService.GetErrorDelay(errors), _timeProvider, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            isolation.Hide();
        }
    }
}
