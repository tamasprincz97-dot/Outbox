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
/// DI scope for each cycle. Each cycle limits only its own publications, so up to ConcurrentBatches × PublishParallelism
/// can be in flight per pipeline; every instance adds its own.
/// </summary>
public sealed class OutboxPipeline
{
    private readonly IOptions<OutboxOptions> _options;
    // Resolved on the first batch, not at startup, so building the pipeline does not build the publisher.
    private readonly Lazy<OutboxDispatcher> _dispatcher;

    public OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options)
    {
        _options = options;
        // PublicationOnly: a failed resolve (a publisher that cannot reach the broker yet) is retried on the next batch, not cached.
        _dispatcher = new Lazy<OutboxDispatcher>(() =>
        {
            using var scope = scopeFactory.CreateScope();
            // The dispatcher is a singleton owned by the root provider, so it outlives this scope.
            return scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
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
    /// already running still save their outcomes. With <see cref="OutboxOptions.ClaimWithSave"/>, a full batch's save inside a
    /// lane also claims the lane's next batch (<see cref="IOutboxReadBatch.SaveAndReadNextAsync"/>), so a draining lane pays
    /// one database round trip per batch.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxDrainResult> DrainAsync(CancellationToken ct)
    {
        var settings = _options.Value;
        var drainLock = new Lock();
        var total = default(OutboxDispatchResult);
        Exception? error = null;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<bool> TryDispatchNextBatchAsync(OutboxChainedRead? chain)
        {
            // The only stop for an outage or an error: a lane asks here before every read, so it never reads past one.
            lock (drainLock)
            {
                if (error is not null || total.PublisherUnavailable) return false;
            }
            try
            {
                var result = await _dispatcher.Value.DispatchAsync(OutboxReadLane.Fresh, chain, ct);
                lock (drainLock) total = Add(total, result);
                return MayHaveMore(result, settings.BatchSize);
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
            var chain = settings.ClaimWithSave ? new OutboxChainedRead() : null;
            try
            {
                while (await TryDispatchNextBatchAsync(chain)) { }
            }
            finally
            {
                // Claimed by the last save and never dispatched, because an outage, an error or a stop came first.
                if (chain?.Next is { } claimed)
                {
                    try { await claimed.DisposeAsync(); }
                    catch (Exception ex)
                    {
                        lock (drainLock) error ??= ex;
                    }
                }
            }
        }

        // One read first: a partial batch without releases needs no follow-up reads. After an outage the lanes
        // start but stop at the gate before reading.
        if (await TryDispatchNextBatchAsync(chain: null))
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
    /// retry worker polls. It looks only at rows: the drain stops on an outage itself. A full batch counts only if it made
    /// progress: one that published, failed and released nothing held only rows of unknown types, which the next read would
    /// return again, so the drain waits for the next signal or poll and leaves them to a process that knows them.
    /// </summary>
    internal static bool MayHaveMore(in OutboxDispatchResult result, int batchSize) =>
        result.Released > 0 || (result.Acquired >= batchSize && result.Acknowledged + result.Retried > 0);

    private static OutboxDispatchResult Add(in OutboxDispatchResult a, in OutboxDispatchResult b) => new(
        a.Acquired + b.Acquired, a.Acknowledged + b.Acknowledged, a.Retried + b.Retried,
        a.Released + b.Released, a.PublisherUnavailable || b.PublisherUnavailable);

    private async Task<OutboxDispatchResult> RunBatchTaskAsync(CancellationToken ct) => await RunBatchAsync(OutboxReadLane.Fresh, ct);

    /// <summary>Dispatches one batch with the singleton dispatcher.</summary>
    internal ValueTask<OutboxDispatchResult> RunBatchAsync(OutboxReadLane lane, CancellationToken ct) =>
        _dispatcher.Value.DispatchAsync(lane, ct);
}
