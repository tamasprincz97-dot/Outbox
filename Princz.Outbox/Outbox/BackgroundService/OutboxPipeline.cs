using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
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
        var batches = new (OutboxDispatchResult Result, Exception? Error)[settings.ConcurrentBatches];
        // Capture batch failures inside the loop so the other batches can finish using the shared limiter.
        await Parallel.ForAsync(0, batches.Length, new ParallelOptions { MaxDegreeOfParallelism = batches.Length }, async (index, _) =>
        {
            try
            {
                batches[index].Result = await RunBatchAsync(publishConcurrency, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                batches[index].Error = ex;
            }
        }).ConfigureAwait(false);

        Exception? error = null;
        var total = default(OutboxDispatchResult);
        foreach (var batch in batches)
        {
            total = Add(total, batch.Result);
            if (batch.Error is not null && (error is null || (error is OperationCanceledException && batch.Error is not OperationCanceledException)))
                error = batch.Error;
        }

        if (error is not null)
            ExceptionDispatchInfo.Throw(error);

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
            try
            {
                lock (drainLock)
                {
                    if (stopStartingBatches || remainingBatches == 0)
                        return false;

                    remainingBatches--;
                }

                var result = await RunBatchAsync(publishConcurrency, ct).ConfigureAwait(false);
                lock (drainLock)
                {
                    total = Add(total, result);
                    needsAnotherPass |= result.Released > 0 || result.Retried > 0 || result.PublisherUnavailable;
                    stopStartingBatches |= result.PublisherUnavailable;
                }

                return !result.PublisherUnavailable && MayHaveMore(result, settings.OutboxProcessorBatchSize);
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
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        async ValueTask RunLaneAsync()
        {
            while (await TryDispatchNextBatchAsync().ConfigureAwait(false))
            {
            }
        }

        // A partial batch without retries or releases needs no parallel follow-up reads.
        if (await TryDispatchNextBatchAsync().ConfigureAwait(false))
        {
            // Each lane reports batch failures through the drain state and completes successfully.
            await Parallel.ForAsync(0, settings.ConcurrentBatches,
                new ParallelOptions { MaxDegreeOfParallelism = settings.ConcurrentBatches },
                (_, _) => RunLaneAsync()).ConfigureAwait(false);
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
