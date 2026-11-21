using CommunityToolkit.Diagnostics;
using System.Buffers;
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
    private OutboxPublishConcurrency? _idleConcurrency;
    private Drain? _idleDrain;

    /// <summary>Runs one finite wave of <see cref="OutboxOptions.ConcurrentBatches"/> cycles. The background worker uses a drain instead.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default)
    {
        var settings = options.Value;
        if (settings.ConcurrentBatches is < 1 or > 4) ThrowHelper.ThrowInvalidOperationException("ConcurrentBatches must be between 1 and 4.");
        if (settings.ConcurrentBatches == 1)
            return await RunBatchAsync(null, ct).ConfigureAwait(false);

        var count = settings.ConcurrentBatches;
        var batches = ArrayPool<ValueTask<OutboxDispatchResult>>.Shared.Rent(count);
        var publishConcurrency = RentConcurrency(settings.OutboxProcessorMaxParalleism);
        Exception? error = null;
        var total = default(OutboxDispatchResult);
        try
        {
            // Each batch can suspend on I/O. Start them before joining so no scheduling hop is needed.
#pragma warning disable CA2012 // Each rented slot is awaited exactly once below.
            for (var i = 0; i < count; i++)
                batches[i] = RunBatchAsync(publishConcurrency, ct);
#pragma warning restore CA2012

            for (var i = 0; i < count; i++)
            {
                try
                {
                    total = Add(total, await batches[i].ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    if (error is null || (error is OperationCanceledException && ex is not OperationCanceledException))
                        error = ex;
                }
            }
        }
        finally
        {
            batches.AsSpan(0, count).Clear();
            ArrayPool<ValueTask<OutboxDispatchResult>>.Shared.Return(batches);
            ReturnConcurrency(publishConcurrency);
        }

        if (error is not null)
            ExceptionDispatchInfo.Throw(error);

        return total;
    }

    /// <summary>
    /// Keeps up to <see cref="OutboxOptions.ConcurrentBatches"/> lanes reading while batches come back full, so a slow
    /// message delays only its own lane and sparse traffic costs one read. Every lane records its outcome before an error surfaces.
    /// </summary>
    internal ValueTask<OutboxDrainResult> DrainAsync(CancellationToken ct) =>
        (Interlocked.Exchange(ref _idleDrain, null) ?? new Drain(this)).RunAsync(options.Value, ct);

    private OutboxPublishConcurrency RentConcurrency(int parallelism)
    {
        var cached = Interlocked.Exchange(ref _idleConcurrency, null);
        if (cached?.Parallelism == parallelism)
            return cached;

        cached?.Dispose();
        return new OutboxPublishConcurrency(parallelism);
    }

    private void ReturnConcurrency(OutboxPublishConcurrency concurrency)
    {
        if (Interlocked.CompareExchange(ref _idleConcurrency, concurrency, null) is not null)
            concurrency.Dispose();
    }

    private sealed class Drain(OutboxPipeline pipeline)
    {
        private readonly Lock _gate = new();
        private OutboxDispatchResult _total;
        private int _remaining;
        private bool _stop;
        private bool _needsAnotherPass;
        private Exception? _firstError;
        private List<Exception>? _errors;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<OutboxDrainResult> RunAsync(OutboxOptions settings, CancellationToken ct)
        {
            _remaining = BatchesPerDrain - 1;
            try
            {
                // The first batch runs alone. Sparse traffic never needs the shared publish limiter.
                OutboxDispatchResult first;
                try
                {
                    first = await pipeline.RunBatchAsync(null, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return new OutboxDrainResult(default, false, ex);
                }

                if (RecordResult(first, settings.OutboxProcessorBatchSize))
                    await RunLanesAsync(settings, ct).ConfigureAwait(false);

                var error = _errors is { Count: > 0 } ? new AggregateException(_errors) : _firstError;
                return new OutboxDrainResult(_total, _needsAnotherPass || _remaining == 0, error);
            }
            finally
            {
                _total = default;
                _stop = false;
                _needsAnotherPass = false;
                _firstError = null;
                _errors?.Clear();
                Interlocked.CompareExchange(ref pipeline._idleDrain, this, null);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask RunLanesAsync(OutboxOptions settings, CancellationToken ct)
        {
            var concurrency = pipeline.RentConcurrency(settings.OutboxProcessorMaxParalleism);
            var count = settings.ConcurrentBatches;
            var lanes = ArrayPool<ValueTask>.Shared.Rent(count);
            try
            {
#pragma warning disable CA2012 // Each rented slot is awaited exactly once below.
                for (var i = 0; i < count; i++)
                    lanes[i] = RunLaneAsync(concurrency, settings.OutboxProcessorBatchSize, ct);
#pragma warning restore CA2012
                for (var i = 0; i < count; i++)
                    await lanes[i].ConfigureAwait(false);
            }
            finally
            {
                lanes.AsSpan(0, count).Clear();
                ArrayPool<ValueTask>.Shared.Return(lanes);
                pipeline.ReturnConcurrency(concurrency);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask RunLaneAsync(OutboxPublishConcurrency concurrency, int batchSize, CancellationToken ct)
        {
            try
            {
                while (TryStartBatch())
                {
                    var result = await pipeline.RunBatchAsync(concurrency, ct).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (!RecordResult(result, batchSize))
                            return;
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _stop = true;
                    if (_firstError is null)
                        _firstError = ex;
                    else
                    {
                        _errors ??= [];
                        if (_errors.Count == 0)
                            _errors.Add(_firstError);
                        _errors.Add(ex);
                    }
                }
            }
        }

        private bool TryStartBatch()
        {
            lock (_gate)
            {
                if (_stop || _remaining == 0)
                    return false;
                _remaining--;
                return true;
            }
        }

        private bool RecordResult(in OutboxDispatchResult result, int batchSize)
        {
            _total = Add(_total, result);
            _needsAnotherPass |= result.Released > 0 || result.Retried > 0 || result.PublisherUnavailable;
            _stop |= result.PublisherUnavailable;
            return !result.PublisherUnavailable && MayHaveMore(result, batchSize);
        }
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
