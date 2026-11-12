using CommunityToolkit.Diagnostics;
using Princz.Outbox.Logging;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Telemetry;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Dispatches one batch while its transaction holds the row locks: read, publish, save the outcomes, commit.
/// The batch holds one connection across broker I/O, so every phase has a time limit.
/// With <see cref="OutboxOptions.BatchPublish"/>, a publisher that is an <see cref="IOutboxBatchPublisher"/> gets each batch of
/// more than one message in one call; otherwise a publisher gets one call per message, at most
/// <see cref="OutboxOptions.PublishParallelism"/> unfinished.
/// </summary>
/// <remarks>
/// With a listener on <see cref="OutboxInstrumentation.ActivitySourceName"/>, each batch is one <c>outbox.dispatch</c> span that
/// links the traceparents stored with its messages; there are no per-message spans.
/// </remarks>
public sealed class OutboxDispatcher(
    IOutboxStore store,
    IOutboxPublisher publisher,
    IOptions<OutboxOptions> options,
    ILogger<OutboxDispatcher> logger,
    TimeProvider? timeProvider = null)
{
    private readonly OutboxOptions _options = options.Value;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    // Null unless OutboxOptions.BatchPublish is on and the publisher has a batch path of its own.
    private readonly IOutboxBatchPublisher? _batchPublisher = options.Value.BatchPublish ? publisher as IOutboxBatchPublisher : null;
    // One window per batch in flight, reused, so a batch allocates none.
    private readonly ConcurrentQueue<PublishWindow> _windows = new();
    // The time limit of the phase a batch is in, reused like the windows. Nothing disposes the idle ones: a source that
    // was reset holds no armed timer and no wait handle.
    private readonly ConcurrentQueue<OutboxPhaseDeadline> _deadlines = new();
    private static readonly TimeSpan OutcomeGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(30);
    private enum PublishState : byte { Unfinished, Published, Failed, Rejected, Unavailable, Outage, Interrupted, UnknownType }
    // Type ids already logged as unknown, so a row that keeps coming back logs once per process, not once per batch.
    private static readonly ConcurrentDictionary<int, byte> s_loggedUnknownTypes = new();
    private readonly record struct PublishResult(PublishState State, string? Error, TimeSpan? RetryAfter = null);

    /// <summary>Dispatches one batch of fresh rows. Await the returned value exactly once.</summary>
    public ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default) => DispatchAsync(OutboxReadLane.Fresh, null, ct);

    /// <summary>Dispatches one batch of the given lane's rows. Await the returned value exactly once.</summary>
    public ValueTask<OutboxDispatchResult> DispatchAsync(OutboxReadLane lane, CancellationToken ct = default) => DispatchAsync(lane, null, ct);

    /// <summary>
    /// Dispatches one batch of a draining lane. With a <paramref name="chain"/>, the batch its previous save already claimed is
    /// dispatched without a read, and a full batch that made progress claims the next one in its save's round trip.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxDispatchResult> DispatchAsync(OutboxReadLane lane, OutboxChainedRead? chain, CancellationToken ct)
    {
        var transactionStarted = Stopwatch.GetTimestamp();
        IOutboxReadBatch owned;
        if (chain?.Next is { } claimed)
        {
            chain.Next = null;
            owned = claimed;
        }
        else
        {
            owned = await ReadAsync(lane, ct);
            OutboxInstrumentation.OutboxReadDuration.Record(Stopwatch.GetElapsedTime(transactionStarted).TotalMilliseconds);
        }
        var batch = owned.Messages;
        var count = batch.Count;
        if (count == 0)
        {
            await owned.DisposeAsync();
            return default;
        }
        var saved = false;
        var failedCount = 0;
        var outcomes = ArrayPool<PublishResult>.Shared.Rent(count);
        var successes = ArrayPool<Guid>.Shared.Rent(count);
        var failures = ArrayPool<OutboxRetry>.Shared.Rent(count);
        // One limit for publishing and then for saving: the phases follow each other.
        if (!_deadlines.TryDequeue(out var deadline)) deadline = new OutboxPhaseDeadline();
        try
        {
            // The batch span becomes Activity.Current and the finally stops it. It is not kept in a local, so the untraced path
            // allocates nothing for it, not even a larger state machine.
            if (OutboxInstrumentation.ActivitySource.HasListeners()) StartBatchActivity(batch, lane);
            OutboxInstrumentation.MessagesAcquired.Add(count);
            // publishToken fires on the deadline or a host stop; ct alone tells them apart (a stop releases, a deadline fails).
            var publishToken = deadline.Start(_options.PublishBatchTimeout, ct);
            var started = Stopwatch.GetTimestamp();
            if (count == 1 || _options.PublishParallelism == 1)
            {
                for (var index = 0; index < count; index++)
                    await PublishAtAsync(index, batch, outcomes, publishToken, ct, alone: false);
            }
            else if (_batchPublisher is not null)
            {
                await PublishBatchAsync(_batchPublisher, batch, outcomes, publishToken, ct);
            }
            else
            {
                await PublishInWindowAsync(batch, outcomes, publishToken, ct);
            }

            // Republished through PublishAloneAsync, so a failure there is charged to the message; anything not reached
            // stays Interrupted and spends no retry.
            for (var i = 0; i < count; i++)
            {
                if (outcomes[i].State != PublishState.Interrupted) continue;
                await PublishAtAsync(i, batch, outcomes, publishToken, ct, alone: true);
                if (outcomes[i].State is PublishState.Unavailable or PublishState.Outage) break;
            }
            OutboxInstrumentation.OutboxPublishDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);

            var successful = 0;
            var deadLettered = 0;
            // A success proves the broker is reachable, so timeouts and unavailability in the same
            // batch belong to their messages. Without one, this is an outage and spends no retries.
            // ponytail: as many individually hanging messages as the publish parallelism also look like an
            // outage and stall dispatch until one is removed; add an outage time limit if that occurs.
            // The due lane reads only rows that already failed, so a batch of them may have no success to prove the broker
            // reachable. There only an outage independent of the message is an outage; otherwise a row that keeps failing as
            // unavailable would never spend a retry and, keeping its next_retry_at, would stay first and block the lane.
            // ponytail: a broker stall that the publisher reports only through publish timeouts spends one retry per due row;
            // share recent success evidence across lanes if that matters.
            var brokerReachable = lane == OutboxReadLane.Due;
            for (var i = 0; i < count && !brokerReachable; i++)
                brokerReachable = outcomes[i].State == PublishState.Published;
            var publisherUnavailable = false;
            var unknownTypes = 0;
            for (var i = 0; i < count; i++)
            {
                switch (outcomes[i].State)
                {
                    case PublishState.Published:
                        successes[successful++] = batch[i].Id;
                        break;
                    case PublishState.Failed:
                    case PublishState.Rejected:
                    case PublishState.Unavailable when brokerReachable:
                        // A rejection dead-letters now; a publisher's hint replaces the configured delay but adds no attempt.
                        TimeSpan? retryAfter = outcomes[i].State == PublishState.Rejected ? null
                            : RetryAfter(batch[i].RetryCount, _options.RetryIntervals) is { } delay
                                ? (outcomes[i].RetryAfter is { } hint && hint >= TimeSpan.Zero ? hint : delay) : null;
                        failures[failedCount++] = new OutboxRetry(batch[i].Id, batch[i].RetryCount, outcomes[i].Error!, retryAfter);
                        if (retryAfter is null) deadLettered++;
                        break;
                    case PublishState.Unavailable:
                    case PublishState.Outage:
                        publisherUnavailable = true;
                        break;
                    // During a rolling deploy another version may know the type, so the row is released without
                    // spending a retry instead of being dead-lettered by a process that cannot read it.
                    case PublishState.UnknownType:
                        unknownTypes++;
                        break;
                    // Unfinished and Interrupted are released without spending a retry.
                }
            }
            if (publisherUnavailable) OutboxInstrumentation.PublisherOutages.Add(1);
            OutboxInstrumentation.MessagesPublished.Add(successful);

            // Every publish has returned, so the publish limit ends here and the same source serves the save.
            // Outcomes must survive a host stop, because an unrecorded publish is sent again: a stop gives the save a grace period.
            deadline.Stop();
            var saveToken = deadline.Start(SaveTimeout, ct, OutcomeGracePeriod);
            var saveStarted = Stopwatch.GetTimestamp();
            OutboxSavedOutcomes outcome;
            try
            {
                // The drain reads again after a full batch that made progress (OutboxPipeline.MayHaveMore), so that read rides
                // on this save's round trip. Its rows stay locked from here until the next dispatch publishes them.
                if (chain is not null && count >= _options.BatchSize && successful + failedCount > 0 && !publisherUnavailable
                    && !ct.IsCancellationRequested)
                {
                    var chained = await owned.SaveAndReadNextAsync(successes.AsMemory(0, successful), failures.AsMemory(0, failedCount),
                        _options.BatchSize, saveToken);
                    outcome = chained.Saved;
                    chain.Next = chained.Next;
                }
                else
                {
                    outcome = await owned.SaveAsync(successes.AsMemory(0, successful), failures.AsMemory(0, failedCount), saveToken);
                }
            }
            finally { OutboxInstrumentation.OutboxSaveDuration.Record(Stopwatch.GetElapsedTime(saveStarted).TotalMilliseconds); }
            saved = true;
            RecordAgeAtPublish(successes.AsSpan(0, successful));
            OutboxInstrumentation.MessagesRetried.Add(outcome.Retried);
            OutboxInstrumentation.MessagesFailedPermanently.Add(deadLettered);
            ct.ThrowIfCancellationRequested();
            // Rows of an unknown type come straight back on the next read, so they do not count as work left to do;
            // otherwise a backlog of them would make the drain read them again in a tight loop.
            // ponytail: a full batch of them at the head of the lane stops this process's drain until another version takes
            // them (OutboxPipeline.MayHaveMore); the outbox.unknown_type counter shows it. Move them to the due lane with a
            // delay that spends no retry if that lasts.
            return new OutboxDispatchResult(count, outcome.Completed, outcome.Retried, outcome.Released - unknownTypes, publisherUnavailable);
        }
        finally
        {
            // Every publisher has finished here, so the payloads can go back with the connection.
            var disposeStarted = Stopwatch.GetTimestamp();
            try { await owned.DisposeAsync(); }
            finally
            {
                if (!saved) OutboxInstrumentation.OutboxRollbackDuration.Record(Stopwatch.GetElapsedTime(disposeStarted).TotalMilliseconds);
                OutboxInstrumentation.OutboxTransactionDuration.Record(Stopwatch.GetElapsedTime(transactionStarted).TotalMilliseconds);
                ArrayPool<PublishResult>.Shared.Return(outcomes, clearArray: true);
                ArrayPool<Guid>.Shared.Return(successes);
                // Only the written entries hold error text.
                failures.AsSpan(0, failedCount).Clear();
                ArrayPool<OutboxRetry>.Shared.Return(failures);
                // Whatever phase the batch left in: its calls have returned, on the error paths too.
                deadline.Stop();
                _deadlines.Enqueue(deadline);
                StopBatchActivity();
            }
        }
    }

    /// <summary>
    /// The retry policy, the only one: N intervals allow N attempts. After failed attempt k (k = <paramref name="retryCount"/> + 1)
    /// the row waits <c>intervals[k - 1]</c>; attempt N failing dead-letters it (null), so the last interval is never waited.
    /// <paramref name="retryCount"/> is the row's count before this failure (the attempts that failed before it); a count at or
    /// past N (the intervals were shortened since) dead-letters too.
    /// </summary>
    internal static TimeSpan? RetryAfter(int retryCount, TimeSpan[] intervals) =>
        retryCount + 1 < intervals.Length ? intervals[retryCount] : null;

    /// <summary>
    /// The batch span: one per dispatched batch, linked to every stored traceparent (links are fixed at creation, so samplers
    /// see them). It covers publishing and saving.
    /// </summary>
    private static void StartBatchActivity(IReadOnlyList<OutboxStoredMessage> batch, OutboxReadLane lane)
    {
        List<ActivityLink>? links = null;
        for (var i = 0; i < batch.Count; i++)
        {
            if (batch[i].TraceParent is { } traceParent && ActivityContext.TryParse(traceParent, null, isRemote: true, out var context))
                (links ??= new List<ActivityLink>(batch.Count)).Add(new ActivityLink(context));
        }
        var activity = OutboxInstrumentation.ActivitySource.StartActivity(BatchSpanName, ActivityKind.Producer,
            parentContext: default, tags: null, links: links);
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("messaging.batch.message_count", batch.Count);
            activity.SetTag("outbox.lane", lane == OutboxReadLane.Due ? "due" : "fresh");
        }
    }

    private const string BatchSpanName = "outbox.dispatch";

    /// <summary>
    /// Stops the span <see cref="StartBatchActivity"/> made current. Activity.Current flows only into awaited calls, never back,
    /// so here it is still that span, or the caller's Activity when none was started (a dispatch never runs inside another).
    /// </summary>
    private static void StopBatchActivity()
    {
        if (Activity.Current is { OperationName: BatchSpanName } activity && ReferenceEquals(activity.Source, OutboxInstrumentation.ActivitySource))
            activity.Dispose();
    }

    /// <summary>Enqueue-to-completion age of each completed message: now minus the time in its id. Skipped without a listener.</summary>
    private void RecordAgeAtPublish(ReadOnlySpan<Guid> completed)
    {
        if (!OutboxInstrumentation.MessageAgeAtPublish.Enabled || completed.IsEmpty) return;
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var id in completed)
            OutboxInstrumentation.MessageAgeAtPublish.Record((now - Utils.OutboxMessageIds.GetUnixMilliseconds(id)) / 1000.0);
    }

    /// <summary>The publish deadline starts after this, so reading needs its own limit to keep the transaction's age finite.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<IOutboxReadBatch> ReadAsync(OutboxReadLane lane, CancellationToken ct)
    {
        if (!_deadlines.TryDequeue(out var deadline)) deadline = new OutboxPhaseDeadline();
        try { return await store.ReadBatchAsync(_options.BatchSize, lane, deadline.Start(_options.BatchReadTimeout, ct)); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            return ThrowHelper.ThrowTimeoutException<IOutboxReadBatch>($"Reading an outbox batch took longer than {nameof(OutboxOptions.BatchReadTimeout)}.", ex);
        }
        finally
        {
            deadline.Stop();
            _deadlines.Enqueue(deadline);
        }
    }

    /// <summary>
    /// Publishes the batch with at most <see cref="OutboxOptions.PublishParallelism"/> publishes unfinished. Every publish starts
    /// on this thread; one that finishes synchronously is done on the spot, and the loop waits only when the window is full
    /// or everything has started. Any finished publish frees its place, so a slow message holds back only itself.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishInWindowAsync(IReadOnlyList<OutboxStoredMessage> batch, PublishResult[] results,
        CancellationToken publishToken, CancellationToken abandonToken)
    {
        var limit = Math.Min(_options.PublishParallelism, batch.Count);
        if (!_windows.TryDequeue(out var window)) window = new PublishWindow();
        window.Start(limit);
        // After an error nothing new starts, but publishers still read the batch's payloads, so every publish in flight
        // finishes before the error leaves.
        for (var index = 0; index < batch.Count && window.Error is null; index++)
        {
            while (window.Unfinished == limit)
            {
                await window.WaitAsync();
                window.Reap();
            }
            window.Add(PublishAtAsync(index, batch, results, publishToken, abandonToken, alone: false));
        }
        while (window.Unfinished > 0)
        {
            await window.WaitAsync();
            window.Reap();
        }
        var error = window.Error;
        _windows.Enqueue(window);
        error?.Throw();
    }

    /// <summary>
    /// The publisher's own batch path: it keeps the in-flight limit and reports a result per message, which is classified
    /// like a single publish's.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishBatchAsync(IOutboxBatchPublisher batchPublisher, IReadOnlyList<OutboxStoredMessage> batch,
        PublishResult[] results, CancellationToken publishToken, CancellationToken abandonToken)
    {
        var count = batch.Count;
        var reported = ArrayPool<OutboxPublishResult>.Shared.Rent(count);
        try
        {
            // Whatever the publisher leaves unwritten was never sent.
            reported.AsSpan(0, count).Fill(OutboxPublishResult.NotSent);
            try
            {
                await batchPublisher.PublishBatchAsync(batch, reported.AsMemory(0, count), _options.PublishParallelism, publishToken);
            }
            // The deadline or a host stop ended the call; the results written before it stand.
            catch (OperationCanceledException) when (publishToken.IsCancellationRequested) { }
            var abandoned = abandonToken.IsCancellationRequested;
            for (var i = 0; i < count; i++)
            {
                // A host stop: a send it cut short is discarded and stays Unfinished, as in PublishAtAsync.
                if (abandoned && reported[i].Status == OutboxPublishStatus.Unavailable) continue;
                results[i] = Classify(reported[i], batch[i], alone: false, abandonToken);
            }
        }
        finally
        {
            // The results hold error text.
            reported.AsSpan(0, count).Clear();
            ArrayPool<OutboxPublishResult>.Shared.Return(reported);
        }
    }

    /// <summary>
    /// The publishes of one batch that have not finished. A publish that suspended has an entry, whose callback marks it
    /// done and signals here when the publish completes; the dispatch loop is the only waiter and takes out only entries
    /// marked done. A signal with nothing left to reap only costs the loop one more look.
    /// </summary>
    private sealed class PublishWindow : IValueTaskSource
    {
        /// <summary>One place in the window, reused with it. Only its own callback marks it done.</summary>
        private sealed class Entry
        {
            private readonly PublishWindow _window;
            private bool _done;
            internal readonly Action Finished;
            internal ValueTask Publish;

            internal Entry(PublishWindow window)
            {
                _window = window;
                Finished = OnFinished;
            }

            internal bool Done => Volatile.Read(ref _done);

            internal void Clear()
            {
                Publish = default;
                Volatile.Write(ref _done, false);
            }

            // Done before the signal, so the reap that follows the signal finds it.
            private void OnFinished()
            {
                Volatile.Write(ref _done, true);
                _window.OnPublishFinished();
            }
        }

        private readonly Lock _gate = new();
        // The loop resumes on the thread pool, not inside the publisher's completion callback.
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        // The first Unfinished entries are in flight; the others are free.
        private Entry[] _entries = [];
        private bool _signaled;
        private bool _waiting;

        internal int Unfinished { get; private set; }

        /// <summary>The first exception a publish task threw. PublishAtAsync reports publisher failures as results, so this is a bug.</summary>
        internal ExceptionDispatchInfo? Error { get; private set; }

        internal void Start(int limit)
        {
            if (_entries.Length < limit)
            {
                var entries = new Entry[limit];
                _entries.CopyTo(entries, 0);
                for (var i = _entries.Length; i < limit; i++) entries[i] = new Entry(this);
                _entries = entries;
            }
            Error = null;
        }

        internal void Add(ValueTask publish)
        {
            // Nothing is registered on it yet, so a publish that reads as completed has finished completing.
            if (publish.IsCompleted)
            {
                Observe(publish);
                return;
            }
            var entry = _entries[Unfinished++];
            entry.Publish = publish;
            publish.GetAwaiter().UnsafeOnCompleted(entry.Finished);
        }

        /// <summary>
        /// Takes out every publish whose callback has run. Backwards, so the entry moved into a freed place was already looked at.
        /// </summary>
        /// <remarks>
        /// Not on IsCompleted: once a callback is registered, a pooled publish reads as completed a moment before the
        /// completing thread has invoked that callback. Reading its result then gives its state back to the pool under
        /// that thread, which throws there and ends the process.
        /// </remarks>
        internal void Reap()
        {
            for (var i = Unfinished - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (!entry.Done) continue;
                // The entries change places, never their contents: a callback still to run keeps pointing at its own entry.
                _entries[i] = _entries[--Unfinished];
                _entries[Unfinished] = entry;
                var finished = entry.Publish;
                entry.Clear();
                Observe(finished);
            }
        }

        /// <summary>Reading the result also gives the publish's pooled state machine back.</summary>
        private void Observe(ValueTask finished)
        {
            try { finished.GetAwaiter().GetResult(); }
            catch (Exception ex) { Error ??= ExceptionDispatchInfo.Capture(ex); }
        }

        /// <summary>Completes once a publish has finished since the last wait.</summary>
        internal ValueTask WaitAsync()
        {
            lock (_gate)
            {
                if (_signaled)
                {
                    _signaled = false;
                    return default;
                }
                _core.Reset();
                _waiting = true;
                return new ValueTask(this, _core.Version);
            }
        }

        private void OnPublishFinished()
        {
            lock (_gate)
            {
                if (!_waiting)
                {
                    _signaled = true;
                    return;
                }
                _waiting = false;
            }
            _core.SetResult(true);
        }

        void IValueTaskSource.GetResult(short token) => _core.GetResult(token);
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);
        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishAtAsync(int index, IReadOnlyList<OutboxStoredMessage> batch, PublishResult[] results,
        CancellationToken publishToken, CancellationToken abandonToken, bool alone)
    {
        // Not started before the deadline: left Unfinished, so it is released without spending a retry.
        if (publishToken.IsCancellationRequested) return;
        OutboxPublishResult result;
        try
        {
            result = alone ? await publisher.PublishAloneAsync(batch[index], publishToken) : await publisher.PublishAsync(batch[index], publishToken);
        }
        // A host stop: the result is discarded, so it must not count as an outage either.
        catch (OperationCanceledException) when (abandonToken.IsCancellationRequested) { return; }
        catch (OperationCanceledException ex) when (publishToken.IsCancellationRequested)
        {
            results[index] = new PublishResult(PublishState.Unavailable, OutboxErrorText.Describe(ex));
            return;
        }
        catch (Exception ex)
        {
            // A publisher throws only for what it cannot classify. The full exception (stack included) goes to the log; the
            // row stores only its type and message.
            OutboxLogger.LogPublishFailed(logger, ex, batch[index].Id);
            results[index] = new PublishResult(PublishState.Failed, OutboxErrorText.Describe(ex));
            return;
        }
        results[index] = Classify(result, batch[index], alone, abandonToken);
    }

    private PublishResult Classify(in OutboxPublishResult result, in OutboxStoredMessage message, bool alone, CancellationToken abandonToken)
    {
        switch (result.Status)
        {
            case OutboxPublishStatus.Published:
                return new PublishResult(PublishState.Published, null);
            case OutboxPublishStatus.UnknownType:
                OutboxInstrumentation.UnknownTypes.Add(1, new KeyValuePair<string, object?>("outbox.type_id", message.TypeId));
                if (s_loggedUnknownTypes.TryAdd(message.TypeId, 0)) OutboxLogger.LogUnknownMessageType(logger, message.TypeId);
                return new PublishResult(PublishState.UnknownType, null);
            // Republished alone or released, so this attempt's text is never stored.
            case OutboxPublishStatus.Interrupted when !alone:
                return new PublishResult(PublishState.Interrupted, null);
            // Never sent: released without a retry and not an outage. During a host stop a publisher that found itself
            // disposed reports an outage that belongs here too.
            case OutboxPublishStatus.NotSent:
            case OutboxPublishStatus.Outage when abandonToken.IsCancellationRequested:
                return new PublishResult(alone ? PublishState.Interrupted : PublishState.Unfinished, null);
            // Released without spending a retry, so this text is never stored.
            case OutboxPublishStatus.Outage:
                return new PublishResult(PublishState.Outage, null);
            case OutboxPublishStatus.Unavailable:
                return new PublishResult(PublishState.Unavailable, ErrorOf(result));
            case OutboxPublishStatus.Rejected:
                OutboxLogger.LogPublishReported(logger, message.Id, result.Status, ErrorOf(result));
                return new PublishResult(PublishState.Rejected, ErrorOf(result));
            case OutboxPublishStatus.Failed:
            // Alone, an interruption is this message's own failure.
            case OutboxPublishStatus.Interrupted:
                OutboxLogger.LogPublishReported(logger, message.Id, result.Status, ErrorOf(result));
                return new PublishResult(PublishState.Failed, ErrorOf(result), result.RetryAfter);
            default:
                return new PublishResult(PublishState.Failed, $"The publisher returned an undefined status {(byte)result.Status}.");
        }
    }

    private static string ErrorOf(in OutboxPublishResult result) => result.Error ?? $"The publisher reported {result.Status}.";
}
