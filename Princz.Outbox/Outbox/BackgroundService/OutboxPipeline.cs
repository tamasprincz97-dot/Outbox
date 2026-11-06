using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Overlaps a bounded number of read/publish/save cycles, each with its own DI scope and transaction.
/// A shared gate caps total broker publications. Payload and row-lock ownership stay with each cycle.
/// </summary>
public sealed class OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options)
{
    // ponytail: bounds one drain so the worker still reports progress under sustained load; each boundary is one short barrier.
    private const int BatchesPerDrain = 64;

    /// <summary>Runs one finite wave of <see cref="OutboxOptions.ConcurrentBatches"/> cycles. The background worker uses a drain instead.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default)
    {
        var settings = options.Value;
        if (settings.ConcurrentBatches is < 1 or > 4) ThrowHelper.ThrowInvalidOperationException("ConcurrentBatches must be between 1 and 4.");
        if (settings.ConcurrentBatches == 1)
            return await RunBatchAsync(null, ct).ConfigureAwait(false);

        using var publishConcurrency = new OutboxPublishConcurrency(settings.OutboxProcessorMaxParalleism);
        var tasks = new Task<OutboxDispatchResult>[settings.ConcurrentBatches];
        for (var i = 0; i < tasks.Length; i++)
            tasks[i] = RunBatchAsync(publishConcurrency, ct).AsTask();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var total = default(OutboxDispatchResult);
        foreach (var result in results) total = Add(total, result);
        return total;
    }

    /// <summary>
    /// Keeps up to <see cref="OutboxOptions.ConcurrentBatches"/> lanes reading while batches come back full, so a slow
    /// message delays only its own lane and sparse traffic costs one read. Every lane records its outcome before an error surfaces.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxDrainResult> DrainAsync(CancellationToken ct)
    {
        var settings = options.Value;
        using var publishConcurrency = new OutboxPublishConcurrency(settings.OutboxProcessorMaxParalleism);
        var drainLock = new Lock();
        var total = default(OutboxDispatchResult);
        var remainingBatches = BatchesPerDrain;
        var needsAnotherPass = false;
        var stopStartingBatches = false;
        List<Exception>? errors = null;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<bool> TryDispatchNextBatchAsync()
        {
            lock (drainLock)
            {
                if (stopStartingBatches || remainingBatches == 0)
                    return false;

                remainingBatches--;
            }

            OutboxDispatchResult result;
            try
            {
                result = await RunBatchAsync(publishConcurrency, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (drainLock)
                {
                    (errors ??= []).Add(ex);
                    stopStartingBatches = true;
                }

                return false;
            }

            lock (drainLock)
            {
                total = Add(total, result);
                needsAnotherPass |= result.Released > 0 || result.Retried > 0 || result.PublisherUnavailable;
                stopStartingBatches |= result.PublisherUnavailable;
            }

            return !result.PublisherUnavailable && MayHaveMore(result, settings.OutboxProcessorBatchSize);
        }

        async Task RunLaneAsync()
        {
            while (await TryDispatchNextBatchAsync().ConfigureAwait(false))
            {
            }
        }

        // A partial batch without retries or releases needs no parallel follow-up reads.
        if (await TryDispatchNextBatchAsync().ConfigureAwait(false))
        {
            var lanes = new Task[settings.ConcurrentBatches];
            for (var i = 0; i < lanes.Length; i++)
                lanes[i] = RunLaneAsync();

            await Task.WhenAll(lanes).ConfigureAwait(false);
        }

        var error = errors switch
        {
            null => null,
            { Count: 1 } => errors[0],
            _ => new AggregateException(errors)
        };
        return new OutboxDrainResult(total, needsAnotherPass || remainingBatches == 0, error);
    }

    /// <summary>
    /// A partial batch means no other row was eligible and unlocked, so another read would come back empty. New commits signal
    /// the notifier. Released rows, zero-delay retries and an outage all still need another pass.
    /// </summary>
    internal static bool MayHaveMore(in OutboxDispatchResult result, int batchSize) =>
        result.Acquired >= batchSize || result.Released > 0 || result.Retried > 0 || result.PublisherUnavailable;

    private static OutboxDispatchResult Add(in OutboxDispatchResult a, in OutboxDispatchResult b) => new(
        a.Acquired + b.Acquired, a.Published + b.Published, a.Acknowledged + b.Acknowledged, a.Retried + b.Retried,
        a.Released + b.Released, a.PublisherUnavailable || b.PublisherUnavailable);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxDispatchResult> RunBatchAsync(OutboxPublishConcurrency? publishConcurrency, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        return await dispatcher.DispatchAsync(publishConcurrency, ct).ConfigureAwait(false);
    }
}
