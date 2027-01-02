using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Princz.Outbox;

/// <summary>
/// Overlaps up to <see cref="OutboxOptions.ConcurrentBatches"/> read/publish/save cycles, each with its own transaction.
/// A singleton dispatcher serves every cycle. Each cycle limits only its own publications, so up to ConcurrentBatches × PublishParallelism
/// can be in flight per pipeline. The retry lane adds one batch of its own, and every instance adds its own.
/// </summary>
public sealed class OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options, TimeProvider? timeProvider = null,
    OutboxDispatchState? dispatchState = null) : IDisposable
{
    /// <summary>The constructor of earlier versions, kept so callers compiled against it still bind.</summary>
    public OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options) : this(scopeFactory, options, null, null)
    {
    }

    /// <summary>The constructor of earlier versions, kept so callers compiled against it still bind.</summary>
    public OutboxPipeline(IServiceScopeFactory scopeFactory, IOptions<OutboxOptions> options, TimeProvider? timeProvider)
        : this(scopeFactory, options, timeProvider, null)
    {
    }

    private readonly IOptions<OutboxOptions> _options = options;
    // Times the wake grace of a drain with more than one lane, so a test can drive it, and stamps fresh batch starts.
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Rows after which a drain stops reading and hands back to the worker, which drains again at once. A drain's totals are
    /// 32-bit, and under traffic that never pauses nothing else ends a drain: its lanes read on while batches come back full
    /// or, with more than one lane, while a slow batch keeps the drain open. Set lower only by tests.
    /// </summary>
    internal int DrainRowLimit { get; set; } = 1 << 30;
    // Resolved on the first batch, not at startup, so building the pipeline does not build the publisher.
    // PublicationOnly: a failed resolve (a publisher that cannot reach the broker yet) is retried on the next batch, not cached.
    private readonly Lazy<OutboxDispatcher> _dispatcher = new(() =>
    {
        // Compare two scopes once so a scoped or transient override is rejected even with scope validation disabled.
        using var scope = scopeFactory.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        using var otherScope = scopeFactory.CreateScope();
        if (!ReferenceEquals(dispatcher, otherScope.ServiceProvider.GetRequiredService<OutboxDispatcher>()))
        {
            throw new InvalidOperationException("OutboxDispatcher must be registered as a singleton. Use AddOutboxDispatcher or register a singleton dispatcher.");
        }
        return dispatcher;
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
    internal ValueTask<OutboxDrainResult> DrainAsync(CancellationToken ct) => DrainAsync(null, ct);

    /// <summary>
    /// The background worker's drain: with a <paramref name="relay"/> and more than one lane, each lane holds a slot only
    /// until it ends, a full read fills the free slots before its batch publishes, and a wake that arrives during the drain
    /// is served by a free slot, so a hung batch delays only its own lane instead of every row committed during the hang.
    /// </summary>
    internal ValueTask<OutboxDrainResult> DrainAsync(OutboxWakeRelay? relay, CancellationToken ct) =>
        (Interlocked.Exchange(ref _idleDrain, null) ?? new Drain(this)).RunAsync(relay, ct);

    /// <summary>Releases the idle drain's grace timer. Call after the worker has stopped, as the host does.</summary>
    public void Dispose() => Interlocked.Exchange(ref _idleDrain, null)?.Dispose();

    /// <summary>
    /// A partial batch means no other row of its lane was eligible and unlocked, so another read would come back empty. New
    /// commits signal the notifier. Released rows still need another pass; retried rows leave for the due lane, which the
    /// retry worker polls. It looks only at rows: the drain stops on an outage itself. A full batch counts only if it made
    /// progress (published, failed or deferred a row): otherwise the next read would return the same rows, such as a full
    /// read of unknown types released at its first read, so the drain waits for the next signal or poll and leaves them to a
    /// process that knows them meanwhile. A batch cut short by the size of its rows counts as full.
    /// </summary>
    internal static bool MayHaveMore(in OutboxDispatchResult result, int batchSize) =>
        result.Released > 0 || (IsFull(result, batchSize) && result.Acknowledged + result.Retried > 0);

    private static bool IsFull(in OutboxDispatchResult result, int batchSize) => result.CutShort || result.Acquired >= batchSize;

    private static OutboxDispatchResult Add(in OutboxDispatchResult a, in OutboxDispatchResult b) => new(
        a.Acquired + b.Acquired, a.Acknowledged + b.Acknowledged, a.Retried + b.Retried,
        a.Released + b.Released, a.PublisherUnavailable || b.PublisherUnavailable) { PutOff = a.PutOff + b.PutOff };

    /// <summary>Marks the next fresh read as caused by the poll. The startup drain resolves the dispatcher; before that there is no poll to mark.</summary>
    internal void WokenByPoll()
    {
        if (_dispatcher.IsValueCreated) _dispatcher.Value.WokenByPoll();
    }

    /// <summary>The singleton dispatcher, built at the first use.</summary>
    internal OutboxDispatcher Dispatcher => _dispatcher.Value;

    /// <summary>Dispatches one batch with the singleton dispatcher.</summary>
    internal ValueTask<OutboxDispatchResult> RunBatchAsync(OutboxReadLane lane, CancellationToken ct) =>
        (lane == OutboxReadLane.Fresh ? StartFreshBatch() : _dispatcher.Value).DispatchAsync(lane, ct);

    /// <summary>
    /// Records a fresh batch's start for <see cref="OutboxDispatchState"/>, then returns the dispatcher. Its start, not its end:
    /// a hung batch is as old as its start either way. Before the resolve, so a dispatcher that fails to resolve, or one built
    /// by hand, still shows that the worker tries.
    /// </summary>
    private OutboxDispatcher StartFreshBatch()
    {
        dispatchState?.FreshBatchStarted(_time.GetUtcNow());
        return _dispatcher.Value;
    }

    /// <summary>
    /// One drain's shared state: its lanes add their outcomes and report errors under its lock. It keeps its lane and chain
    /// arrays, its wait and its timer for the next drain, so a warm drain allocates nothing of its own. A lane loops inside
    /// one method rather than calling an async helper per batch: a pooled box is returned on whichever thread the batch
    /// finished on, so every extra box per batch is another chance to miss the pool's per-thread cache.
    /// </summary>
    private sealed class Drain(OutboxPipeline pipeline) : IOutboxFullReadObserver, IOutboxWakeSink, IValueTaskSource, IDisposable
    {
        // How long a wake that arrives while lanes run waits for one of them to free before a free slot serves it: long
        // enough that commits close together share a read (as they did when the worker waited for the whole drain), far
        // shorter than a hang. Without it, every wake under steady load cost a read of its own (R9 every: 4.5 times the
        // reads, 7% less capacity).
        private static readonly TimeSpan WakeGrace = TimeSpan.FromMilliseconds(50);
        // The grace timer's shortest wait: a remainder below the timer's resolution would fire at once, again and again,
        // until the grace is over on the clock that measures it.
        private static readonly TimeSpan ShortestGraceWait = TimeSpan.FromMilliseconds(1);
        // Waiting wakes a relayed drain's lanes may take while no older batch runs. Past it, a lane that comes back partial
        // ends although a wake waits, the drain ends with it, and the worker starts the next one: under steady traffic the
        // worker still counts and logs drains, and a drain's totals stay small. Taking them in place saves the hand-over.
        private const int FreeWakes = 32;

        private readonly Lock _lock = new();
        // ! RunAsync sets it before anything reads it.
        private OutboxOptions _settings = null!;
        private CancellationToken _ct;
        private OutboxDispatchResult _total;
        private Exception? _error;
        private ValueTask[] _lanes = [];
        private OutboxChainedRead?[] _chains = [];
        // The relayed drain's state, under the lock. A slot is active from its lane's start until the coordinator has awaited
        // the lane, and ended once the lane has returned.
        private bool[] _active = [];
        private bool[] _ended = [];
        // The order in which the slots' current batches started: a lane sees from it whether an older batch still runs.
        private long[] _batchStarted = [];
        private long _batchSequence;
        private int _freeWakesLeft;
        // The row limit is reached: no lane reads again, and the worker is told that rows may be left.
        private bool _handBack;
        private int _running;
        private bool _fanOut;
        // The last batch number when the fan-out was asked for: a partial read that started after it drops the request.
        private long _fanOutAt;
        private bool _wakeWaiting;
        private long _wakeSince;
        // The coordinator's wait: set by a lane that ends, a full read, a wake or the grace timer.
        private ManualResetValueTaskSourceCore<bool> _changed = new() { RunContinuationsAsynchronously = true };
        private bool _armed;
        private ITimer? _grace;
        // A full batch made no progress in this drain, and none has since: full reads stop fanning out. Reset with each drain:
        // another process may have taken those rows since, and a stale flag would leave free slots idle behind a hung batch.
        private bool _fullWithoutProgress;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<OutboxDrainResult> RunAsync(OutboxWakeRelay? relay, CancellationToken ct)
        {
            _settings = pipeline._options.Value;
            _ct = ct;
            _fullWithoutProgress = false;
            var count = _settings.ConcurrentBatches;
            if (_lanes.Length != count)
            {
                _lanes = new ValueTask[count];
                _chains = new OutboxChainedRead?[count];
                _active = new bool[count];
                _ended = new bool[count];
                _batchStarted = new long[count];
            }
            if (relay is not null && count > 1)
            {
                relay.Attach(this);
                try { await RunRelayedAsync(count); }
                finally { relay.Detach(); }
            }
            else await RunWaveAsync(count);

            // All lanes have finished, so the state is no longer shared. An outage is the worker's to handle. A wake the
            // drain took but did not serve (it stopped on an outage or an error, or left it to the next drain) asks the worker
            // for another drain, and so does the row limit.
            var result = new OutboxDrainResult(_total, _total.Released > 0 || _wakeWaiting || _handBack, _error);
            _total = default;
            _error = null;
            _ct = default;
            _wakeWaiting = false;
            _handBack = false;
            Volatile.Write(ref pipeline._idleDrain, this);
            return result;
        }

        /// <summary>
        /// Without a relay (<see cref="OutboxPipeline.DrainAsync(CancellationToken)"/>, or one lane): one read, then every
        /// lane while batches come back full, and the drain ends when the last lane does.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask RunWaveAsync(int count)
        {
            // One read first: a partial batch without releases needs no follow-up reads. After an outage the lanes
            // start but stop at the gate before reading.
            bool mayHaveMore;
            try { mayHaveMore = AddOutcomes(await pipeline.StartFreshBatch().DispatchAsync(OutboxReadLane.Fresh, _ct)); }
            catch (Exception ex)
            {
                RecordError(ex);
                mayHaveMore = false;
            }
            if (!mayHaveMore) return;
#pragma warning disable CA2012 // Each lane is kept in the drain's array and awaited exactly once, below.
            for (var i = 0; i < count; i++)
                _lanes[i] = RunLaneAsync(i, relayed: false);
#pragma warning restore CA2012
            // Awaiting each lane once, in turn, waits for all of them; lanes report failures through _error.
            for (var i = 0; i < count; i++)
            {
                try { await _lanes[i]; }
                catch (Exception ex) { RecordError(ex); }
                _lanes[i] = default;
            }
        }

        /// <summary>
        /// The worker's drain: up to <see cref="OutboxOptions.ConcurrentBatches"/> lanes, each in a slot of its own until it
        /// ends, so a hung batch holds one slot and not the drain. One lane starts. A full read starts a lane in every free
        /// slot as soon as it comes back, before its batch publishes. A wake relayed while the drain runs goes to the next
        /// lane that comes back partial, which reads once more; if none does within <see cref="WakeGrace"/>, a free slot
        /// serves it. The drain ends when no lane runs; a wake still waiting then goes back to the worker.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask RunRelayedAsync(int count)
        {
            _freeWakesLeft = FreeWakes;
            var start = 1;
            while (true)
            {
                if (start > 0) StartLanes(start);
                await CollectEndedLanesAsync(count);

                ValueTask changed;
                lock (_lock)
                {
                    start = LanesToStartLocked(count, out var graceLeft);
                    if (start > 0 || AnyEndedLocked(count)) continue;
                    if (_running == 0) break;
                    if (graceLeft > TimeSpan.Zero)
                    {
                        (_grace ??= CreateGraceTimer()).Change(
                            graceLeft < ShortestGraceWait ? ShortestGraceWait : graceLeft, Timeout.InfiniteTimeSpan);
                    }
                    _changed.Reset();
                    _armed = true;
                    changed = new ValueTask(this, _changed.Version);
                }
                await changed;
            }
        }

        // Free slots to fill while a lane runs: all of them after a full read, one for a waiting wake once its grace is over.
        // None once an outage or an error stops reads, and none once no lane runs: the drain then ends, and a waiting wake
        // goes back to the worker through MayHaveMore, so the worker counts and logs drains as before and a drain's totals
        // stay bounded under steady traffic. graceLeft is how long a waiting wake still gives the running lanes.
        private int LanesToStartLocked(int count, out TimeSpan graceLeft)
        {
            graceLeft = TimeSpan.Zero;
            if (!MayReadLocked() || _running == 0)
            {
                _fanOut = false;
                return 0;
            }
            var free = 0;
            for (var i = 0; i < count; i++)
                if (!_active[i]) free++;
            // Every slot is taken: a full read's fan-out waits for the first slot to free. The lane that read full may hang
            // in its publish, so its own next read is no substitute.
            if (free == 0) return 0;
            if (_fanOut)
            {
                _fanOut = false;
                return free;
            }
            if (!_wakeWaiting) return 0;
            graceLeft = WakeGrace - pipeline._time.GetElapsedTime(_wakeSince);
            if (graceLeft > TimeSpan.Zero) return 0;
            graceLeft = TimeSpan.Zero;
            _wakeWaiting = false;
            return 1;
        }

        private bool AnyEndedLocked(int count)
        {
            for (var i = 0; i < count; i++)
                if (_ended[i]) return true;
            return false;
        }

        private void StartLanes(int start)
        {
            for (var i = 0; i < _active.Length && start > 0; i++)
            {
                lock (_lock)
                {
                    if (_active[i]) continue;
                    _active[i] = true;
                    _running++;
                }
                start--;
#pragma warning disable CA2012 // Kept in the drain's array and awaited exactly once, in CollectEndedLanesAsync.
                _lanes[i] = RunLaneAsync(i, relayed: true);
#pragma warning restore CA2012
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask CollectEndedLanesAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                lock (_lock)
                {
                    if (!_ended[i]) continue;
                }
                try { await _lanes[i]; }
                catch (Exception ex) { RecordError(ex); }
                _lanes[i] = default;
                lock (_lock)
                {
                    _ended[i] = false;
                    _active[i] = false;
                }
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask RunLaneAsync(int slot, bool relayed)
        {
            var chain = _settings.ClaimWithSave ? _chains[slot] ??= new OutboxChainedRead() : null;
            try
            {
                while (MayStartBatch(slot))
                {
                    // A batch the last save claimed was read before its number, so it says nothing about later reads.
                    var claimedEarlier = chain?.Next is not null;
                    OutboxDispatchResult result;
                    try { result = await pipeline.StartFreshBatch().DispatchAsync(OutboxReadLane.Fresh, chain, relayed ? this : null, _ct); }
                    catch (Exception ex)
                    {
                        RecordError(ex);
                        break;
                    }
                    if (AddOutcomes(result))
                    {
                        // Released rows also leave work behind; a full read has already asked for the free slots.
                        if (relayed) RequestFanOut();
                        continue;
                    }
                    if (!relayed) break;
                    if (!claimedEarlier) DropFanOutReadBefore(slot);
                    if (!TakeWaitingWake(slot)) break;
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
                if (relayed)
                {
                    lock (_lock)
                    {
                        _running--;
                        _ended[slot] = true;
                        SignalLocked();
                    }
                }
            }
        }

        // Lives as long as the drain object, so it must not keep the first drain's execution context (its async locals and
        // logging scopes). A tick after the drain ended finds nothing armed and does nothing.
        private ITimer CreateGraceTimer()
        {
            using (ExecutionContext.SuppressFlow())
            {
                return pipeline._time.CreateTimer(static state => ((Drain)state!).Signal(), this,
                    Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        public void Dispose() => _grace?.Dispose();

        // A full read, before its publish: a hung publish must not keep the other slots empty while rows are left. Not after
        // full batches that made no progress (rows released without an attempt, which stay readable): fanning out on those
        // would read them again and again, which MayHaveMore exists to prevent.
        void IOutboxFullReadObserver.OnFullRead()
        {
            // One lock for the check and the request: between two, the batch that makes no progress could end its lane, and
            // the freed slot would then read the same rows once more.
            lock (_lock)
            {
                if (!_fullWithoutProgress) RequestFanOutLocked();
            }
        }

        // Called under the relay's lock; takes only the drain's, which never calls the relay while held.
        void IOutboxWakeSink.OnWake()
        {
            lock (_lock)
            {
                // The coordinator heard of the first wake; one that finds it still waiting changes nothing, so under steady
                // commits a drain is not woken once per commit.
                if (_wakeWaiting) return;
                _wakeSince = pipeline._time.GetTimestamp();
                _wakeWaiting = true;
                SignalLocked();
            }
        }

        private void RequestFanOut()
        {
            lock (_lock) RequestFanOutLocked();
        }

        private void RequestFanOutLocked()
        {
            // Kept while every slot is taken, for the first one to free (LanesToStartLocked).
            _fanOutAt = _batchSequence;
            if (_fanOut) return;
            _fanOut = true;
            SignalLocked();
        }

        // A partial batch read after the fan-out was asked for found every row before it taken: the fan-out has nothing left to
        // read. One read before it (a lane that was already running) proves nothing, so the request stays for a free slot.
        private void DropFanOutReadBefore(int slot)
        {
            lock (_lock)
            {
                if (_batchStarted[slot] > _fanOutAt) _fanOut = false;
            }
        }

        // A partial batch: the lane reads once more for a wake still waiting to be served. While an older batch runs (a hung
        // or slow one), the drain cannot end anyway, so the lane always does. Otherwise only FreeWakes times per drain: then
        // the lane ends, the drain with it, and the wake goes back to the worker through MayHaveMore.
        private bool TakeWaitingWake(int slot)
        {
            lock (_lock)
            {
                // After an outage or an error the wake stays, for MayHaveMore to hand back to the worker.
                if (!_wakeWaiting || !MayReadLocked()) return false;
                if (!OlderBatchRunsLocked(slot))
                {
                    if (_freeWakesLeft == 0) return false;
                    _freeWakesLeft--;
                }
                _wakeWaiting = false;
                return true;
            }
        }

        private bool OlderBatchRunsLocked(int slot)
        {
            var mine = _batchStarted[slot];
            for (var i = 0; i < _active.Length; i++)
                if (i != slot && _active[i] && !_ended[i] && _batchStarted[i] < mine) return true;
            return false;
        }

        private void Signal()
        {
            lock (_lock) SignalLocked();
        }

        private void SignalLocked()
        {
            if (!_armed) return;
            _armed = false;
            _changed.SetResult(true);
        }

        // The only stop for an outage, an error, a host stop or the row limit: a lane asks here before every read, so it never
        // reads past one. It also notes the order in which batches start.
        private bool MayStartBatch(int slot)
        {
            lock (_lock)
            {
                if (!MayReadLocked()) return false;
                _batchStarted[slot] = ++_batchSequence;
                return true;
            }
        }

        // After a host stop a read would only throw; an interrupted batch releases its rows, which must not start lanes.
        private bool MayReadLocked() =>
            _error is null && !_total.PublisherUnavailable && !_handBack && !_ct.IsCancellationRequested;

        /// <summary>Adds a batch's outcomes to the drain's total and says whether its lane should read again.</summary>
        private bool AddOutcomes(in OutboxDispatchResult result)
        {
            var progress = result.Acknowledged + result.Retried > 0;
            lock (_lock)
            {
                _total = Add(_total, result);
                if (_total.Acquired >= pipeline.DrainRowLimit) _handBack = true;
                if (progress) _fullWithoutProgress = false;
                else if (IsFull(result, _settings.BatchSize)) _fullWithoutProgress = true;
            }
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

        void IValueTaskSource.GetResult(short token) => _changed.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _changed.GetStatus(token);

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _changed.OnCompleted(continuation, state, token, flags);
    }
}
