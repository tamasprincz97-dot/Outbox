using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Overlaps up to <see cref="OutboxOptions.ConcurrentBatches"/> read/publish/save cycles, each with its own transaction.
/// A singleton dispatcher serves every cycle; only a dispatcher registered per batch (scoped MassTransit publishing) gets a
/// DI scope for each cycle. Each cycle limits only its own publications, so up to ConcurrentBatches × OutboxProcessorMaxParalleism
/// can be in flight per pipeline; every instance adds its own.
/// </summary>
public sealed class OutboxPipeline
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<OutboxOptions> _options;
    // Resolved on the first batch, not at startup, so building the pipeline does not build the publisher.
    // null: the dispatcher is scoped (or its lifetime is unknown), so each batch gets a scope of its own.
    private readonly Lazy<OutboxDispatcher?> _singleton;

    public OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        // PublicationOnly: a failed resolve (a publisher that cannot reach the broker yet) is retried on the next batch, not cached.
        _singleton = new Lazy<OutboxDispatcher?>(() =>
        {
            using var scope = scopeFactory.CreateScope();
            // The singleton is owned by the root provider, so it outlives this scope.
            return scope.ServiceProvider.GetService<OutboxDispatchLifetime>() is { PerBatchScope: false }
                ? scope.ServiceProvider.GetRequiredService<OutboxDispatcher>()
                : null;
        }, LazyThreadSafetyMode.PublicationOnly);
    }

    /// <summary>Runs one wave of <see cref="OutboxOptions.ConcurrentBatches"/> cycles over fresh rows. The background worker uses a drain instead.</summary>
    public async ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default)
    {
        var batches = new Task<OutboxDispatchResult>[_options.Value.ConcurrentBatches];
        // The batches are async I/O, so they start here without a thread-pool hop. The async wrapper turns an error thrown
        // before the first await (resolving the dispatcher) into a faulted batch, so the other batches still finish.
        for (var i = 0; i < batches.Length; i++)
            batches[i] = RunBatchTaskAsync(ct);

        // Every batch saves its outcome before an error surfaces, and a failure outranks a cancellation.
        try { await Task.WhenAll(batches); }
        catch when (Array.Find(batches, static b => b.IsFaulted) is { } failed)
        {
            ExceptionDispatchInfo.Throw(failed.Exception!.InnerException!);
        }

        var total = default(OutboxDispatchResult);
        foreach (var batch in batches) total = Add(total, batch.Result);
        return total;
    }

    /// <summary>
    /// Keeps up to <see cref="OutboxOptions.ConcurrentBatches"/> lanes reading fresh rows while batches come back full, so a slow
    /// message delays only its own lane and sparse traffic costs one read. An outage or an error stops new reads; batches
    /// already running still save their outcomes.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxDrainResult> DrainAsync(CancellationToken ct)
    {
        var settings = _options.Value;
        var drainLock = new Lock();
        var total = default(OutboxDispatchResult);
        Exception? error = null;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<bool> TryDispatchNextBatchAsync()
        {
            // The only stop for an outage or an error: a lane asks here before every read, so it never reads past one.
            lock (drainLock)
            {
                if (error is not null || total.PublisherUnavailable) return false;
            }
            try
            {
                var result = await RunBatchAsync(OutboxReadLane.Fresh, ct);
                lock (drainLock) total = Add(total, result);
                return MayHaveMore(result, settings.OutboxProcessorBatchSize);
            }
            catch (Exception ex)
            {
                // A real failure outranks a cancellation, as in DispatchAsync.
                lock (drainLock)
                {
                    if (error is null || (error is OperationCanceledException && ex is not OperationCanceledException))
                        error = ex;
                }
                return false;
            }
        }

        async Task RunLaneAsync()
        {
            while (await TryDispatchNextBatchAsync()) { }
        }

        // One read first: a partial batch without releases needs no follow-up reads. After an outage the lanes
        // start but stop at the gate before reading.
        if (await TryDispatchNextBatchAsync())
        {
            var lanes = new Task[settings.ConcurrentBatches];
            for (var i = 0; i < lanes.Length; i++)
                lanes[i] = RunLaneAsync();
            await Task.WhenAll(lanes); // lanes report failures through `error`, never by throwing
        }

        // All lanes have finished, so total and error are no longer shared. An outage is the worker's to handle.
        return new OutboxDrainResult(total, total.Released > 0, error);
    }

    /// <summary>
    /// A partial batch means no other row of its lane was eligible and unlocked, so another read would come back empty. New
    /// commits signal the notifier. Released rows still need another pass; retried rows leave for the due lane, which the
    /// retry worker polls. It looks only at rows: the drain stops on an outage itself.
    /// </summary>
    internal static bool MayHaveMore(in OutboxDispatchResult result, int batchSize) =>
        result.Acquired >= batchSize || result.Released > 0;

    private static OutboxDispatchResult Add(in OutboxDispatchResult a, in OutboxDispatchResult b) => new(
        a.Acquired + b.Acquired, a.Acknowledged + b.Acknowledged, a.Retried + b.Retried,
        a.Released + b.Released, a.PublisherUnavailable || b.PublisherUnavailable);

    private async Task<OutboxDispatchResult> RunBatchTaskAsync(CancellationToken ct) => await RunBatchAsync(OutboxReadLane.Fresh, ct);

    /// <summary>Dispatches one batch with the singleton dispatcher, or in a scope of its own when the dispatcher is registered per batch.</summary>
    internal ValueTask<OutboxDispatchResult> RunBatchAsync(OutboxReadLane lane, CancellationToken ct) =>
        _singleton.Value is { } dispatcher ? dispatcher.DispatchAsync(lane, ct) : RunInScopeAsync(lane, ct);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OutboxDispatchResult> RunInScopeAsync(OutboxReadLane lane, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        return await dispatcher.DispatchAsync(lane, ct);
    }
}

/// <summary>Tells the pipeline whether the registered dispatcher is a singleton or needs a DI scope for every batch.</summary>
internal sealed record OutboxDispatchLifetime(bool PerBatchScope);
