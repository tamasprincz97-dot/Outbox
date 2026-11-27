using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Princz.Outbox;

/// <summary>
/// Overlaps up to <see cref="OutboxOptions.ConcurrentBatches"/> read/publish/save cycles, each with its own transaction.
/// A singleton dispatcher serves every cycle; only a dispatcher registered per batch (scoped MassTransit publishing) gets a
/// DI scope for each cycle. Each cycle limits only its own publications, so up to ConcurrentBatches × PublishParallelism
/// can be in flight per pipeline; every instance adds its own.
/// </summary>
public sealed class OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options, OutboxDispatchState? dispatchState = null)
{
    private readonly IOptions<OutboxOptions> _options = options;
    // Written here, before the dispatcher is resolved, so a hand-built dispatcher or a failing resolve still shows progress.
    private readonly OutboxDispatchState? _dispatchState = dispatchState;
    // Resolved on the first batch, not at startup, so building the pipeline does not build the publisher.
    // PublicationOnly: a failed resolve (a publisher that cannot reach the broker yet) is retried on the next batch, not cached.
    private readonly Lazy<OutboxDispatcher> _dispatcher = new(() =>
    {
        using var scope = scopeFactory.CreateScope();
        // The dispatcher is a singleton owned by the root provider, so it outlives this scope.
        return scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
    }, LazyThreadSafetyMode.PublicationOnly);
    // The worker drains one at a time, so a drain's state waits here for the next; an overlapping drain makes its own.
    private Drain? _idleDrain;

    /// <summary>
    /// Runs one wave of <see cref="OutboxOptions.ConcurrentBatches"/> cycles over fresh rows. The background worker uses a drain
    /// instead. Await the returned value exactly once.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default)
    {
        var count = _options.Value.ConcurrentBatches;
        if (count == 1) return await RunBatchAsync(OutboxReadLane.Fresh, ct);

        var batches = ArrayPool<ValueTask<OutboxDispatchResult>>.Shared.Rent(count);
        var total = default(OutboxDispatchResult);
        Exception? failure = null;
        try
        {
            // The batches are async I/O, so they start here without a thread-pool hop. An error thrown before a batch's first
            // await (resolving the dispatcher) becomes that batch's failure, so the other batches still finish.
#pragma warning disable CA2012 // Each started batch is kept in the rented array and awaited exactly once, below.
            for (var i = 0; i < count; i++)
                batches[i] = StartBatch(ct);
#pragma warning restore CA2012

            // Every batch saves its outcome before an error surfaces, and a failure outranks a cancellation.
            for (var i = 0; i < count; i++)
            {
                try { total = Add(total, await batches[i]); }
                catch (Exception ex)
                {
                    if (failure is null || (failure is OperationCanceledException && ex is not OperationCanceledException))
                        failure = ex;
                }
            }
        }
        finally
        {
            batches.AsSpan(0, count).Clear();
            ArrayPool<ValueTask<OutboxDispatchResult>>.Shared.Return(batches);
        }
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        return total;
    }

    private ValueTask<OutboxDispatchResult> StartBatch(CancellationToken ct)
    {
        try { return RunBatchAsync(OutboxReadLane.Fresh, ct); }
        catch (Exception ex) { return ValueTask.FromException<OutboxDispatchResult>(ex); }
    }

    /// <summary>
    /// Keeps up to <see cref="OutboxOptions.ConcurrentBatches"/> lanes reading fresh rows while batches come back full, so a slow
    /// message delays only its own lane and sparse traffic costs one read. An outage or an error stops new reads; batches
    /// already running still save their outcomes. With <see cref="OutboxOptions.ClaimWithSave"/>, a full batch's save inside a
    /// lane also claims the lane's next batch (<see cref="IOutboxReadBatch.SaveAndReadNextAsync"/>), so a draining lane pays
    /// one database round trip per batch.
    /// </summary>
    internal ValueTask<OutboxDrainResult> DrainAsync(CancellationToken ct) =>
        (Interlocked.Exchange(ref _idleDrain, null) ?? new Drain(this)).RunAsync(ct);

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

    /// <summary>Dispatches one batch with the singleton dispatcher.</summary>
    internal ValueTask<OutboxDispatchResult> RunBatchAsync(OutboxReadLane lane, CancellationToken ct)
    {
        if (lane == OutboxReadLane.Fresh) _dispatchState?.FreshBatchStarted();
        return _dispatcher.Value.DispatchAsync(lane, ct);
    }

    /// <summary>
    /// One drain's shared state: its lanes add their outcomes and report errors under its lock. It keeps its lane and chain
    /// arrays for the next drain, so a warm drain allocates nothing of its own. A lane loops inside one method rather than
    /// calling an async helper per batch: a pooled box is returned on whichever thread the batch finished on, so every extra
    /// box per batch is another chance to miss the pool's per-thread cache.
    /// </summary>
    private sealed class Drain(OutboxPipeline pipeline)
    {
        private readonly Lock _lock = new();
        // ! RunAsync sets it before anything reads it.
        private OutboxOptions _settings = null!;
        private CancellationToken _ct;
        private OutboxDispatchResult _total;
        private Exception? _error;
        private ValueTask[] _lanes = [];
        private OutboxChainedRead?[] _chains = [];

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<OutboxDrainResult> RunAsync(CancellationToken ct)
        {
            _settings = pipeline._options.Value;
            _ct = ct;
            // One read first: a partial batch without releases needs no follow-up reads. After an outage the lanes
            // start but stop at the gate before reading.
            bool mayHaveMore;
            pipeline._dispatchState?.FreshBatchStarted();
            try { mayHaveMore = AddOutcomes(await pipeline._dispatcher.Value.DispatchAsync(OutboxReadLane.Fresh, null, _ct)); }
            catch (Exception ex)
            {
                RecordError(ex);
                mayHaveMore = false;
            }
            if (mayHaveMore)
            {
                var count = _settings.ConcurrentBatches;
                if (_lanes.Length != count)
                {
                    _lanes = new ValueTask[count];
                    _chains = new OutboxChainedRead?[count];
                }
#pragma warning disable CA2012 // Each lane is kept in the drain's array and awaited exactly once, below.
                for (var i = 0; i < count; i++)
                    _lanes[i] = RunLaneAsync(_settings.ClaimWithSave ? _chains[i] ??= new OutboxChainedRead() : null);
#pragma warning restore CA2012
                // Awaiting each lane once, in turn, waits for all of them; lanes report failures through _error.
                for (var i = 0; i < count; i++)
                {
                    try { await _lanes[i]; }
                    catch (Exception ex) { RecordError(ex); }
                    _lanes[i] = default;
                }
            }

            // All lanes have finished, so the state is no longer shared. An outage is the worker's to handle.
            var result = new OutboxDrainResult(_total, _total.Released > 0, _error);
            _total = default;
            _error = null;
            _ct = default;
            Volatile.Write(ref pipeline._idleDrain, this);
            return result;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask RunLaneAsync(OutboxChainedRead? chain)
        {
            try
            {
                while (MayRead())
                {
                    OutboxDispatchResult result;
                    pipeline._dispatchState?.FreshBatchStarted();
                    try { result = await pipeline._dispatcher.Value.DispatchAsync(OutboxReadLane.Fresh, chain, _ct); }
                    catch (Exception ex)
                    {
                        RecordError(ex);
                        break;
                    }
                    if (!AddOutcomes(result)) break;
                }
            }
            finally
            {
                // Claimed by the last save and never dispatched, because an outage, an error or a stop came first.
                if (chain?.Next is { } claimed)
                {
                    chain.Next = null;
                    try { await claimed.DisposeAsync(); }
                    catch (Exception ex)
                    {
                        lock (_lock) _error ??= ex;
                    }
                }
            }
        }

        // The only stop for an outage or an error: a lane asks here before every read, so it never reads past one.
        private bool MayRead()
        {
            lock (_lock) return _error is null && !_total.PublisherUnavailable;
        }

        /// <summary>Adds a batch's outcomes to the drain's total and says whether its lane should read again.</summary>
        private bool AddOutcomes(in OutboxDispatchResult result)
        {
            lock (_lock) _total = Add(_total, result);
            return MayHaveMore(result, _settings.BatchSize);
        }

        // A real failure outranks a cancellation, as in DispatchAsync.
        private void RecordError(Exception ex)
        {
            lock (_lock)
            {
                if (_error is null || (_error is OperationCanceledException && ex is not OperationCanceledException))
                    _error = ex;
            }
        }
    }
}
