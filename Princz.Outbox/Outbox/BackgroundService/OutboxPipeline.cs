using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Overlaps a bounded number of read/publish/save cycles, each with its own transaction. A singleton dispatcher serves every
/// cycle; only a dispatcher registered per batch (scoped MassTransit publishing) gets a DI scope for each cycle.
/// Each cycle limits only its own publications, so up to ConcurrentBatches × OutboxProcessorMaxParalleism can be in flight.
/// Payload and row-lock ownership stay with each cycle.
/// </summary>
public sealed class OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options)
{
    // ponytail: bounds one drain so the worker still reports progress under sustained load; each boundary is one short barrier.
    private const int BatchesPerDrain = 64;
    private OutboxDispatcher? _singleton;
    private bool? _perBatchScope;

    /// <summary>Runs one finite wave of <see cref="OutboxOptions.ConcurrentBatches"/> cycles. The background worker uses a drain instead.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default)
    {
        var settings = options.Value;
        if (settings.ConcurrentBatches is < 1 or > 4) ThrowHelper.ThrowInvalidOperationException("ConcurrentBatches must be between 1 and 4.");
        if (settings.ConcurrentBatches == 1)
            return await RunBatchAsync(ct).ConfigureAwait(false);

        var batches = new (OutboxDispatchResult Result, Exception? Error)[settings.ConcurrentBatches];
        // Capture batch failures inside the loop so every batch records its outcome before an error surfaces.
        await Parallel.ForAsync(0, batches.Length, new ParallelOptions { MaxDegreeOfParallelism = batches.Length }, async (index, _) =>
        {
            try
            {
                batches[index].Result = await RunBatchAsync(ct).ConfigureAwait(false);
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

                var result = await RunBatchAsync(ct).ConfigureAwait(false);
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

    /// <summary>Dispatches one batch with the singleton dispatcher, or in a scope of its own when the dispatcher is registered per batch.</summary>
    internal ValueTask<OutboxDispatchResult> RunBatchAsync(CancellationToken ct)
    {
        if (_singleton is { } dispatcher) return dispatcher.DispatchAsync(ct);
        return _perBatchScope == true ? RunInScopeAsync(ct) : ResolveAndRunAsync(ct);
    }

    private ValueTask<OutboxDispatchResult> ResolveAndRunAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        // Without a dispatch registration, keep the old per-batch scope: the dispatcher's lifetime is unknown.
        var perBatch = scope.ServiceProvider.GetService<OutboxDispatchLifetime>()?.PerBatchScope ?? true;
        if (perBatch)
        {
            _perBatchScope = true;
            return RunInScopeAsync(ct);
        }
        // The dispatcher is a singleton owned by the root provider, so it outlives this short scope. A race only resolves it twice.
        _singleton = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        return _singleton.DispatchAsync(ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxDispatchResult> RunInScopeAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        return await dispatcher.DispatchAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Tells the pipeline whether the registered dispatcher is a singleton or needs a DI scope for every batch.</summary>
internal sealed record OutboxDispatchLifetime(bool PerBatchScope);
