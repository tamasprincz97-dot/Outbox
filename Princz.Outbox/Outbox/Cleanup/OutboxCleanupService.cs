using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Princz.Outbox;

/// <summary>
/// Background service that periodically purges old outbox and inbox records through the registered
/// <see cref="IOutboxRetention"/>, at start and then every <see cref="OutboxOptions.CleanupInterval"/> (5 min by default).
/// </summary>
public sealed class OutboxCleanupService(
    IOutboxRetention retention,
    IOptions<OutboxOptions> options,
    TimeProvider timeProvider,
    ILogger<OutboxCleanupService> logger)
    : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly OutboxOptions _options = options.Value;

    /// <summary>
    /// Maximum rows removed per DELETE statement. Bounding the batch keeps each statement's
    /// lock footprint and WAL growth small on large backlogs; the loop repeats until drained.
    /// </summary>
    private const int DeleteBatchSize = 1000;

    // An outage of an hour, the retries and a redelivery after 24 hours take about 25 hours.
    private static readonly TimeSpan ReplayMargin = TimeSpan.FromDays(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Here, because this service deletes the markers that a replayed message must still find.
        if (_options.InboxRetentionDuration - _options.EffectiveReplayWindow < ReplayMargin)
            OutboxLogger.LogReplayMarginShort(logger, _options.InboxRetentionDuration, _options.EffectiveReplayWindow);
        using var timer = new PeriodicTimer(_options.CleanupInterval, timeProvider);

        // Once at start, so partitions exist (and expired ones go) before the first period passes.
        for (var first = true; first || await timer.WaitForNextTickAsync(stoppingToken); first = false)
        {
            try { await CleanupAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { OutboxLogger.LogCleanupFailed(logger, ex); }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask CleanupAsync(CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var purged = await retention.PurgeAsync(
            now - _options.ProcessedRetentionDuration,
            now - _options.FailedRetentionDuration,
            now - _options.InboxRetentionDuration,
            DeleteBatchSize, ct);

        OutboxInstrumentation.MessagesPurged.Add(purged.Processed, new KeyValuePair<string, object?>("kind", "processed"));
        OutboxInstrumentation.MessagesPurged.Add(purged.Failed, new KeyValuePair<string, object?>("kind", "failed"));
        OutboxInstrumentation.MessagesPurged.Add(purged.Inbox, new KeyValuePair<string, object?>("kind", "inbox"));
        OutboxLogger.LogCleanupCompleted(logger, purged.Processed, purged.Failed, purged.Inbox, purged.PartitionsCreated, purged.PartitionsDropped);
    }
}

/// <summary>Registered by AddOutboxCleanupService: this process runs retention, and with it partition maintenance.</summary>
#pragma warning disable S2094 // A DI marker: its registration is the information.
internal sealed class OutboxCleanupMarker;
#pragma warning restore S2094
