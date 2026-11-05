using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Princz.Outbox.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>What one drain achieved. Results already recorded stay valid when <paramref name="Error"/> is set.</summary>
internal readonly record struct OutboxDrainResult(OutboxDispatchResult Result, bool MayHaveMore, Exception? Error);

/// <summary>
/// Overlaps a bounded number of claim/publish/complete cycles, each with its own DI scope.
/// A shared gate caps total broker publications. Payload ownership and renewal stay with each cycle.
/// Single-dispatcher stores cannot run overlapping cycles.
/// </summary>
public sealed class OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options, OutboxCommittedBatchQueue? committedBatches = null)
{
    // ponytail: bounds one drain so the worker still reports progress under sustained load; each boundary is one short barrier.
    private const int BatchesPerDrain = 64;

    /// <summary>Runs one finite wave of <see cref="OutboxOptions.ConcurrentBatches"/> cycles. The background worker uses a drain instead.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(string instanceId, CancellationToken ct = default)
    {
        var settings = options.Value;
        if (settings.ConcurrentBatches is < 1 or > 4) ThrowHelper.ThrowInvalidOperationException("ConcurrentBatches must be between 1 and 4.");
        using var gate = new SemaphoreSlim(settings.OutboxProcessorMaxParalleism);
        using var isolation = new SemaphoreSlim(1);
        var tasks = new Task<OutboxDispatchResult>[settings.ConcurrentBatches];
        for (var i = 0; i < tasks.Length; i++) tasks[i] = RunBatchAsync(instanceId, gate, isolation, ct).AsTask();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var total = default(OutboxDispatchResult);
        foreach (var result in results) total = Add(total, result);
        return total;
    }

    /// <summary>
    /// Keeps up to <see cref="OutboxOptions.ConcurrentBatches"/> lanes claiming while batches come back full, so a slow
    /// message delays only its own lane and sparse traffic costs one claim. Every lane records its outcome before an error surfaces.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxDrainResult> DrainAsync(string instanceId, CancellationToken ct)
    {
        var settings = options.Value;
        using var gate = new SemaphoreSlim(settings.OutboxProcessorMaxParalleism);
        using var isolation = new SemaphoreSlim(1);
        var sync = new object();
        var total = default(OutboxDispatchResult);
        var remaining = BatchesPerDrain;
        var more = false;
        var stop = false;
        List<Exception>? errors = null;
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

        async ValueTask<bool> StepAsync()
        {
            lock (sync)
            {
                if (stop || remaining == 0) return false;
                remaining--;
            }
            OutboxDispatchResult result;
            try { result = await RunBatchAsync(instanceId, gate, isolation, ct).ConfigureAwait(false); }
            catch (Exception ex)
            {
                lock (sync) { (errors ??= []).Add(ex); stop = true; }
                return false;
            }
            lock (sync)
            {
                total = Add(total, result);
                more |= result.Released > 0 || result.Retried > 0 || result.PublisherUnavailable;
                stop |= result.PublisherUnavailable;
            }
            return !result.PublisherUnavailable && MayHaveMore(result, settings.OutboxProcessorBatchSize, committedBatches);
        }

        async Task LaneAsync() { while (await StepAsync().ConfigureAwait(false)) { } }

        // Lanes start only after a claim proves there is a backlog.
        if (await StepAsync().ConfigureAwait(false))
        {
            var lanes = new Task[settings.ConcurrentBatches];
            for (var i = 0; i < lanes.Length; i++) lanes[i] = LaneAsync();
            await Task.WhenAll(lanes).ConfigureAwait(false);
        }
        more |= remaining == 0 || committedBatches?.HasQueued == true;
        var error = errors is null ? null : errors.Count == 1 ? errors[0] : new AggregateException(errors);
        return new OutboxDrainResult(total, more, error);
    }

    /// <summary>
    /// A partial batch means the table had no more eligible rows, so another claim would come back empty. New commits signal
    /// the notifier and expired leases wait for the poll. Released rows, zero-delay retries, an outage and queued batches all still need another pass.
    /// </summary>
    internal static bool MayHaveMore(in OutboxDispatchResult result, int batchSize, OutboxCommittedBatchQueue? queue) =>
        result.Acquired >= batchSize || result.Released > 0 || result.Retried > 0 || result.PublisherUnavailable || queue?.HasQueued == true;

    private static OutboxDispatchResult Add(in OutboxDispatchResult a, in OutboxDispatchResult b) => new(
        a.Acquired + b.Acquired, a.Published + b.Published, a.Acknowledged + b.Acknowledged, a.Retried + b.Retried,
        a.LostClaims + b.LostClaims, a.Released + b.Released, a.PublisherUnavailable || b.PublisherUnavailable);
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]

    private async ValueTask<OutboxDispatchResult> RunBatchAsync(string instanceId, SemaphoreSlim gate, SemaphoreSlim isolation, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IOutboxStore>();
        if (store is NpgsqlSingleDispatcherOutboxStore && options.Value.ConcurrentBatches > 1)
            ThrowHelper.ThrowInvalidOperationException("Single-dispatcher mode requires ConcurrentBatches=1.");
        var publisher = new LimitedPublisher(services.GetRequiredService<IOutboxPublisher>(), gate, isolation, options.Value.OutboxProcessorMaxParalleism);
        var dispatcher = new OutboxDispatcher(store, publisher, options,
            services.GetRequiredService<ILogger<OutboxDispatcher>>(), services.GetService<OutboxCommittedBatchQueue>());
        return await dispatcher.DispatchAsync(instanceId, ct).ConfigureAwait(false);
    }

    private sealed class LimitedPublisher(IOutboxPublisher inner, SemaphoreSlim gate, SemaphoreSlim isolation, int parallelism) : IOutboxPublisher
    {
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask PublishAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            try { await gate.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException ex) { OutboxThrowHelper.ThrowPublishDeferred(ex); }
            try { await inner.PublishAsync(message, ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        }
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

        public async ValueTask PublishIsolatedAsync(OutboxLeasedMessage message, CancellationToken ct = default)
        {
            var acquired = 0;
            var isolated = false;
            try
            {
                try
                {
                    await isolation.WaitAsync(ct).ConfigureAwait(false);
                    isolated = true;
                    for (; acquired < parallelism; acquired++) await gate.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) { OutboxThrowHelper.ThrowPublishDeferred(ex); }
                await inner.PublishIsolatedAsync(message, ct).ConfigureAwait(false);
            }
            finally
            {
                if (acquired > 0) gate.Release(acquired);
                if (isolated) isolation.Release();
            }
        }
    }
}
