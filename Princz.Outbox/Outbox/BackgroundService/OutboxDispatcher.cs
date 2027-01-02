using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Princz.Outbox;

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
    // Null unless OutboxOptions.DestinationTimeout is on.
    private readonly OutboxIsolation? _isolation = OutboxIsolation.Create(publisher, store, options.Value, logger, timeProvider ?? TimeProvider.System);
    // One window per batch in flight, reused, so a batch allocates none.
    private readonly ConcurrentQueue<PublishWindow> _windows = new();
    // The time limit of the phase a batch is in, reused like the windows. Nothing disposes the idle ones: a source that
    // was reset holds no armed timer and no wait handle.
    private readonly ConcurrentQueue<OutboxPhaseDeadline> _deadlines = new();
    private static readonly TimeSpan OutcomeGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(30);
    // TimeProvider timestamp of the first fresh batch of the current outage that found the broker unavailable and published
    // nothing; 0 when there is none. Shared by concurrent fresh batches. Used only with OutboxOptions.ChargeUnavailableAfter.
    private long _freshOutageSince;
    // Numbers the batches in the order they start to publish.
    private long _lastBatch;
    // The highest number of a batch of either lane that published a message.
    private long _lastPublished;
    // The last fresh batch that met an outage; null when there is none, or once a fresh batch was charged through
    // ChargeUnavailableAfter. While it is recent and no batch that started to publish after it has published, the due lane
    // spends no retry on Unavailable (FreshLaneInOutage). One reference, so its time and number are always read together.
    private FreshOutage? _freshOutage;
    // At: the TimeProvider timestamp when it was set. Batch: the highest number of the batches that set it.
    private sealed record FreshOutage(long At, long Batch);
    // The reason of the outage last logged, so a long outage logs it once; null once a batch published something.
    private string? _outageReason;
    // How long a fresh outage mark stays recent beyond PublishBatchTimeout: the worker's longest pause, after an error.
    private static readonly TimeSpan FreshOutageMarkAge = TimeSpan.FromSeconds(30);
    // The highest id of a row of an unknown type that a full fresh read released; null before the first. The fresh lane reads
    // in id order, so a later full read with an unknown row at or below it brings back rows that no other process took
    // meanwhile. Boxed, so it is read and replaced atomically; it is replaced only when such a read releases its rows.
    private StrongBox<Guid>? _releasedUnknownUpTo;
    // 1 after the poll woke an idle worker, until the next fresh read takes it (outbox.messages_found_by_poll).
    private int _wokenByPoll;
    // NoDestination:Unavailable with OutboxPublishResult.DestinationMissing.
    // PutOff: its destination is paused. HandedOver: a row claimed early that failed on its own; the retry lane judges it.
    private enum PublishState : byte { Unfinished, Published, Failed, Rejected, Unavailable, Outage, Interrupted, UnknownType, NoDestination, PutOff, HandedOver }
    private const string NoAnswerText = "The destination gave no answer to this message, but it answered a message sent after it.";
    // Type ids already logged as unknown, each with its boxed id for the counter's tag and the error text a deferral stores
    // (UnknownTypeOf), so a warm batch of them allocates nothing.
    private static readonly ConcurrentDictionary<int, (object Tag, string Error)> s_unknownTypes = new();
    // Encodings already logged as unknown, each with the error text a deferral stores (UnknownEncodingOf).
    private static readonly ConcurrentDictionary<short, string> s_unknownEncodings = new();
    // 1 once a row with metadata of a newer version was logged (NewerMetadata).
    private static int s_newerMetadataLogged;
    // Bound the diagnostic cache because row metadata can name unregistered queues.
    private static readonly Lock s_queueNotSentGate = new();
    private static readonly HashSet<string> s_queueNotSentLogged = new(StringComparer.Ordinal);
    // Boxed type ids for the outbox.type_id tag of the failure counters and outbox.unknown_type, boxed once per type id.
    private static readonly ConcurrentDictionary<int, object> s_typeTags = new();
    private const long ShortestDeferralMilliseconds = 60_000, LongestDeferralMilliseconds = 15 * 60_000;
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly struct PublishResult(PublishState state, string? error, TimeSpan? retryAfter = null)
    {
        private readonly long _retryTicks = retryAfter.GetValueOrDefault().Ticks;
        private readonly bool _hasRetryAfter = retryAfter.HasValue;

        internal PublishState State { get; } = state;
        internal string? Error { get; } = error;
        internal TimeSpan? RetryAfter => _hasRetryAfter ? TimeSpan.FromTicks(_retryTicks) : null;
    }

    internal OutboxIsolation? Isolation => _isolation;

    /// <summary>Dispatches one batch of fresh rows. Await the returned value exactly once.</summary>
    public ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default) => DispatchAsync(OutboxReadLane.Fresh, null, null, ct);

    /// <summary>Dispatches one batch of the given lane's rows. Await the returned value exactly once.</summary>
    public ValueTask<OutboxDispatchResult> DispatchAsync(OutboxReadLane lane, CancellationToken ct = default) => DispatchAsync(lane, null, null, ct);

    /// <summary>
    /// Dispatches one batch of a draining lane. With a <paramref name="chain"/>, the batch its previous save already claimed is
    /// dispatched without a read, and a full batch that made progress claims the next one in its save's round trip. With a
    /// <paramref name="fullRead"/>, it is told when the batch came back full, before publishing it: rows may be left, and a
    /// drain can start other lanes on them while this batch publishes.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxDispatchResult> DispatchAsync(OutboxReadLane lane, OutboxChainedRead? chain,
        IOutboxFullReadObserver? fullRead, CancellationToken ct)
    {
        var transactionStarted = Stopwatch.GetTimestamp();
        // Taken before the read, so rows that a concurrent batch releases meanwhile do not count as read again by this one.
        var releasedUnknownUpTo = Volatile.Read(ref _releasedUnknownUpTo)?.Value;
        // One limit for reading, then publishing, then saving: the phases follow each other, so a batch takes one source.
        if (!_deadlines.TryDequeue(out var deadline)) deadline = new OutboxPhaseDeadline();
        IOutboxReadBatch owned;
        // Five clock readings per batch: each phase ends where the next one starts.
        var readEnded = transactionStarted;
        var foundByPoll = lane == OutboxReadLane.Fresh && Interlocked.Exchange(ref _wokenByPoll, 0) != 0;
        var chainedRead = false;
        if (chain?.Next is { } claimed)
        {
            chainedRead = true;
            chain.Next = null;
            owned = claimed;
        }
        else
        {
            // The publish limit starts after this, so reading needs its own to keep the transaction's age finite.
            try { owned = await store.ReadBatchAsync(_options.BatchSize, lane, deadline.Start(_options.BatchReadTimeout, ct)); }
            catch (Exception ex)
            {
                // No batch to dispatch, so the limit goes back here.
                deadline.Stop();
                _deadlines.Enqueue(deadline);
                if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                    ThrowHelper.ThrowTimeoutException($"Reading an outbox batch took longer than {nameof(OutboxOptions.BatchReadTimeout)}.", ex);
                throw;
            }
            deadline.Stop();
            readEnded = Stopwatch.GetTimestamp();
            OutboxInstrumentation.OutboxReadDuration.Record(Stopwatch.GetElapsedTime(transactionStarted, readEnded).TotalMilliseconds);
        }
        var batch = owned.Messages;
        var count = batch.Count;
        if (count == 0)
        {
            _deadlines.Enqueue(deadline);
            await owned.DisposeAsync();
            return default;
        }
        // A read cut short by the size of its rows leaves rows behind it like a full one.
        var cutShort = owned is IOutboxCutRead { CutShort: true };
        var saved = false;
        var failedCount = 0;
        long saveEnded = 0;
        var outcomes = ArrayPool<PublishResult>.Shared.Rent(count);
        var successes = ArrayPool<Guid>.Shared.Rent(count);
        var failures = ArrayPool<OutboxRetry>.Shared.Rent(count);
        try
        {
            // The batch span becomes Activity.Current and the finally stops it. It is not kept in a local, so the untraced path
            // allocates nothing for it, not even a larger state machine.
            if (OutboxInstrumentation.ActivitySource.HasListeners())
                StartBatchActivity(batch, lane, chainedRead ? chain!.ClaimStarted : transactionStarted,
                    chainedRead ? chain!.ClaimCompleted : readEnded, chainedRead);
            OutboxInstrumentation.MessagesAcquired.Add(count);
            if (foundByPoll) CountFoundByPoll(batch);
            // Inside the try, so the batch is still disposed if the observer throws.
            if (cutShort || count >= _options.BatchSize) fullRead?.OnFullRead();
            // publishToken fires on the deadline or a host stop; ct alone tells them apart (a stop releases, a deadline fails).
            var publishToken = deadline.Start(_options.PublishBatchTimeout, ct);
            var batchNumber = Interlocked.Increment(ref _lastBatch);
            RecordBatchPhase("outbox.publish.started");
            if (_isolation is { Running: true })
            {
                await PublishInWindowAsync(batch, outcomes, publishToken, ct, _isolation, lane, chain as OutboxEarlyRead);
            }
            else if (count == 1 || _options.PublishParallelism == 1)
            {
                for (var index = 0; index < count; index++)
                    await PublishAtAsync(index, batch, outcomes, alone: false, publishToken, ct);
            }
            // A row that this version cannot send must not reach the publisher, so its batch takes the single calls, which leave it out.
            else if (_batchPublisher is not null && CanSendAll(batch))
            {
                await PublishBatchAsync(_batchPublisher, batch, outcomes, publishToken, ct);
            }
            else
            {
                await PublishInWindowAsync(batch, outcomes, publishToken, ct);
            }

            // Republished through PublishAloneAsync, so a failure there is charged to the message; anything not reached
            // stays Interrupted and spends no retry. A missing destination does not stop the pass: the broker answered.
            for (var i = 0; i < count; i++)
            {
                if (outcomes[i].State != PublishState.Interrupted) continue;
                if (_isolation is { Running: true })
                    await PublishAloneIsolatedAsync(i, batch, outcomes, _isolation, chain as OutboxEarlyRead, publishToken, ct);
                else await PublishAtAsync(i, batch, outcomes, alone: true, publishToken, ct);
                if (outcomes[i].State is PublishState.Unavailable or PublishState.Outage) break;
            }
            var publishEnded = Stopwatch.GetTimestamp();
            RecordBatchPhase("outbox.publisher.completed", publishEnded);
            OutboxInstrumentation.OutboxPublishDuration.Record(Stopwatch.GetElapsedTime(readEnded, publishEnded).TotalMilliseconds);

            var successful = 0;
            var deadLettered = 0;
            // A success proves the broker is reachable, so timeouts and unavailability in the same batch belong to their
            // messages. Without one, a fresh batch is an outage and spends no retries. As many individually hanging messages as
            // the publish parallelism look the same and would stall the fresh lane on its head rows for good, so
            // OutboxOptions.ChargeUnavailableAfter can put a time limit on such an outage (FreshOutageExpired).
            // The due lane reads rows that failed or were deferred before, so a batch of them may have no success to prove the
            // broker reachable. There an Unavailable is charged unless this process's fresh lane is in an outage
            // (FreshLaneInOutage): a long outage would otherwise spend the retries of healthy messages and dead-letter them.
            // Otherwise a row that keeps failing as unavailable on a working broker spends its retries; uncharged, keeping its
            // next_retry_at, it would stay first and block the lane. That still happens while the fresh lane stalls on rows that
            // fail the same way and no batch that started after the stalled one publishes, since its mark cannot tell them from
            // an outage; ChargeUnavailableAfter ends it for both lanes.
            // Outside an outage, a due row that was only ever deferred (retry_count 0) is deferred again instead: charged once
            // for a publish timeout, it would from then on be charged for every missing destination too.
            // A missing destination usually comes from a broker that answers, so it neither starts nor needs a fresh outage:
            // the due lane charges it whatever the mark says, and uncharged it is released or deferred below. An outage that
            // the transport reports this way therefore does not spare the due lane.
            // ponytail: the evidence is this process's own fresh lane, so an instance whose fresh lane reads nothing (or only
            // rows another instance holds) charges its due rows during an outage, and so does a due batch that ends before the
            // outage's first fresh batch; share outage evidence across instances, or defer uncharged due rows, if that matters.
            var published = false;
            for (var i = 0; i < count && !published; i++)
                published = outcomes[i].State == PublishState.Published;
            var brokerReachable = published || (lane == OutboxReadLane.Due && !FreshLaneInOutage());
            if (published) RaiseLastPublished(batchNumber);
            if (lane == OutboxReadLane.Fresh)
            {
                // Only a publish ends the outage. An expired clock charges this batch and stays expired, so the batches
                // after it are charged too instead of starting another free window.
                if (published) Volatile.Write(ref _freshOutageSince, 0);
                else if (_options.ChargeUnavailableAfter is { } outageLimit)
                    brokerReachable = FreshOutageExpired(outcomes.AsSpan(0, count), outageLimit);
            }
            // The first outcome released as an outage, which the log names: a broker-wide one before a missing destination.
            var firstOutage = -1;
            var brokerOutage = false;
            var releasedUnknownTypes = 0;
            var deferred = 0;
            var putOff = 0;
            long deferredAt = 0;
            Guid? newestReleasedUnknown = null;
            // Rows this process cannot send (unknown types, and missing destinations not charged) that stay first in the
            // fresh lane would be read again and again, and a full batch of them would stop every row behind it. So they are
            // deferred when they fill at least half of a full read; with fewer, the other rows still get most of each batch,
            // and in a partial read nothing waits behind them. Both kinds count together towards the half. Rows of unknown
            // types are released first: during a rolling deploy another version takes released rows at once, while a deferral
            // delays them by a minute or more. A full read defers them when it brings back such a row (an id at or below the
            // newest one that such a full read of this dispatcher released, which a late commit can also have) or a missing
            // destination, and then defers all its rows of unknown types, also those it sees for the first time. A read cut
            // short by the size of its rows is a full read of the rows it took.
            var deferFresh = false;
            var noteReleasedUnknown = false;
            if (lane == OutboxReadLane.Fresh && (cutShort || count >= _options.BatchSize))
            {
                var unsendable = 0;
                var missingDestination = false;
                var readAgain = false;
                for (var i = 0; i < count; i++)
                {
                    var state = outcomes[i].State;
                    if (state == PublishState.UnknownType)
                    {
                        unsendable++;
                        // Guid's order is the uuid order PostgreSQL reads in.
                        readAgain |= releasedUnknownUpTo is { } upTo && batch[i].Id.CompareTo(upTo) <= 0;
                    }
                    else if (state == PublishState.NoDestination && !brokerReachable)
                    {
                        unsendable++;
                        missingDestination = true;
                    }
                }
                if (unsendable >= Math.Min(count, _options.BatchSize) - unsendable)
                {
                    deferFresh = missingDestination || readAgain;
                    noteReleasedUnknown = !deferFresh;
                }
            }
            // Every id at once into the success array, which the loop compacts in place: successful never passes i.
            var ids = batch as IOutboxBatchIds;
            ids?.CopyIdsTo(successes.AsSpan(0, count));
            for (var i = 0; i < count; i++)
            {
                ref readonly var publishOutcome = ref outcomes[i];
                switch (publishOutcome.State)
                {
                    case PublishState.Published:
                        successes[successful++] = ids is null ? batch[i].Id : successes[i];
                        break;
                    case PublishState.Failed:
                    case PublishState.Rejected:
                    // A due row with a count failed before, so it is charged. One without was only ever deferred and is
                    // deferred again below, whatever else its batch published.
                    case PublishState.Unavailable when brokerReachable && (lane == OutboxReadLane.Fresh || batch[i].RetryCount > 0):
                    case PublishState.NoDestination when lane == OutboxReadLane.Due ? batch[i].RetryCount > 0 : brokerReachable:
                    {
                        var message = batch[i];
                        // A rejection dead-letters now; a publisher's hint replaces the configured delay but adds no attempt.
                        TimeSpan? retryAfter = publishOutcome.State == PublishState.Rejected ? null
                            : RetryAfter(message.RetryCount, _options.RetryIntervals) is { } delay
                                ? (publishOutcome.RetryAfter is { } hint && hint >= TimeSpan.Zero ? hint : delay) : null;
                        // Capped and repaired here, so every store gets text it can save, whatever publisher wrote it.
                        // ! A failed, rejected or unavailable outcome always carries its error text.
                        failures[failedCount++] = new OutboxRetry(message.Id, message.RetryCount, OutboxErrorText.ForStorage(publishOutcome.Error!), retryAfter);
                        if (retryAfter is null) deadLettered++;
                        break;
                    }
                    case PublishState.Unavailable when !brokerReachable:
                    case PublishState.Outage:
                        if (!brokerOutage) firstOutage = i;
                        brokerOutage = true;
                        break;
                    // Not charged: during a rolling deploy another version may know the type, and a destination may be
                    // created, so the row is released or deferred instead of being dead-lettered by a process that cannot
                    // send it. In the due lane it is always deferred: released, it would keep its next_retry_at, stay first
                    // and block that lane. An Unavailable gets here only for a due row that was never charged.
                    case PublishState.Unavailable:
                    case PublishState.NoDestination:
                    case PublishState.UnknownType:
                    {
                        // In the fresh lane a destination reported missing while nothing proved the broker reachable may
                        // still be an outage: the drain ends and the worker pauses as for Unavailable, so at most
                        // ConcurrentBatches batches are deferred per pause.
                        if (lane == OutboxReadLane.Fresh && publishOutcome.State == PublishState.NoDestination && firstOutage < 0) firstOutage = i;
                        if (lane == OutboxReadLane.Due || deferFresh)
                        {
                            var message = batch[i];
                            if (deferredAt == 0) deferredAt = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                            // The store sets retry_count to the given count + 1, so the stored count stays as it is.
                            // ! These states always carry their error text.
                            failures[failedCount++] = new OutboxRetry(message.Id, message.RetryCount - 1,
                                OutboxErrorText.ForStorage(publishOutcome.Error!), DeferralDelay(message.Id, deferredAt));
                            deferred++;
                        }
                        else if (publishOutcome.State == PublishState.UnknownType)
                        {
                            releasedUnknownTypes++;
                            if (noteReleasedUnknown)
                            {
                                var id = batch[i].Id;
                                if (newestReleasedUnknown is not { } newest || id.CompareTo(newest) > 0) newestReleasedUnknown = id;
                            }
                        }
                        break;
                    }
                    // The stored count stays as it is, as for a deferral. The time counts only when nobody looks for the row
                    // earlier; it is longer for an old event, because these updates add up over a long pause.
                    case PublishState.PutOff:
                    {
                        var message = batch[i];
                        if (deferredAt == 0) deferredAt = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                        // ! Only isolation puts a row off, and always with the mark of its destination.
                        var times = _isolation!.Times;
                        var old = deferredAt - OutboxMessageIds.GetUnixMilliseconds(message.Id) > times.PutOff.TotalMilliseconds;
                        failures[failedCount++] = new OutboxRetry(message.Id, message.RetryCount - 1, publishOutcome.Error!, old ? times.PutOffAgain : times.PutOff);
                        putOff++;
                        break;
                    }
                    // Due at once and without its mark: the retry lane gives it the whole time of a batch before it is charged.
                    case PublishState.HandedOver:
                    {
                        var message = batch[i];
                        failures[failedCount++] = new OutboxRetry(message.Id, message.RetryCount - 1, NoAnswerText, TimeSpan.Zero);
                        deferred++;
                        break;
                    }
                    // Unfinished and Interrupted are released without spending a retry.
                }
            }
            // Only ever raised: a full read that brings back rows up to here defers them.
            if (newestReleasedUnknown is { } released)
            {
                var box = new StrongBox<Guid>(released);
                for (var noted = Volatile.Read(ref _releasedUnknownUpTo); noted is null || released.CompareTo(noted.Value) > 0;)
                {
                    var seen = Interlocked.CompareExchange(ref _releasedUnknownUpTo, box, noted);
                    if (ReferenceEquals(seen, noted)) break;
                    noted = seen;
                }
            }
            if (lane == OutboxReadLane.Fresh)
            {
                // Only evidence about the broker moves the mark. A batch of unknown types, missing destinations, held-back
                // sends or failures says nothing about an outage, so it leaves the mark to age out; a batch charged through
                // ChargeUnavailableAfter ends it. A batch that published leaves it too: FreshLaneInOutage compares their numbers.
                if (brokerOutage)
                {
                    // ponytail: two batches that mark at once can keep the lower number, so a batch that started between
                    // them can end the mark; that costs at most one attempt. A compare-exchange loop if it ever matters.
                    var mark = Volatile.Read(ref _freshOutage);
                    Volatile.Write(ref _freshOutage, new FreshOutage(_timeProvider.GetTimestamp(), Math.Max(batchNumber, mark?.Batch ?? 0)));
                }
                else if (brokerReachable && !published && Volatile.Read(ref _freshOutage) is not null) Volatile.Write(ref _freshOutage, null);
            }
            if (published && Volatile.Read(ref _outageReason) is not null) Volatile.Write(ref _outageReason, null);
            var publisherUnavailable = firstOutage >= 0;
            if (publisherUnavailable)
            {
                OutboxInstrumentation.PublisherOutages.Add(1);
                // ! Unavailable, missing-destination and Outage results always carry text (ErrorOf, Threw).
                ReportOutage(batch[firstOutage], outcomes[firstOutage].Error!);
            }
            OutboxInstrumentation.MessagesPublished.Add(successful);

            // Every publish has returned, so the publish limit ends here and the same source serves the save.
            // Outcomes must survive a host stop, because an unrecorded publish is sent again: a stop gives the save a grace period.
            deadline.Stop();
            var saveToken = deadline.Start(SaveTimeout, ct, OutcomeGracePeriod);
            OutboxSavedOutcomes outcome;
            try
            {
                // The drain reads again after a full batch that made progress (OutboxPipeline.MayHaveMore), so that read rides
                // on this save's round trip. Its rows stay locked from here until the next dispatch publishes them. Not after a
                // read cut short: the claim would likely not fit either, and a save throws such a claim away.
                if (chain is not null and not OutboxEarlyRead && count >= _options.BatchSize && successful + failedCount > 0 && !publisherUnavailable
                    && !ct.IsCancellationRequested)
                {
                    var claimStarted = OutboxInstrumentation.ActivitySource.HasListeners() ? Stopwatch.GetTimestamp() : 0;
                    var chained = await owned.SaveAndReadNextAsync(successes.AsMemory(0, successful), failures.AsMemory(0, failedCount),
                        _options.BatchSize, saveToken);
                    saved = true;
                    outcome = chained.Saved;
                    chain.Next = chained.Next;
                    if (chained.Next is not null)
                    {
                        chain.ClaimStarted = claimStarted;
                        chain.ClaimCompleted = claimStarted != 0 ? Stopwatch.GetTimestamp() : 0;
                    }
                }
                else
                {
                    outcome = await owned.SaveAsync(successes.AsMemory(0, successful), failures.AsMemory(0, failedCount), saveToken);
                    saved = true;
                }
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                // No stop was asked for, so the save passed its limit. Left as a cancellation it would rank below every other
                // batch's failure and read as a shutdown.
                ThrowHelper.ThrowTimeoutException(
                    $"Saving the outcomes of an outbox batch took longer than {SaveTimeout.TotalSeconds:0} seconds. The batch rolls back, so its published messages are sent again.", ex);
                throw;
            }
            finally
            {
                saveEnded = Stopwatch.GetTimestamp();
                OutboxInstrumentation.OutboxSaveDuration.Record(Stopwatch.GetElapsedTime(publishEnded, saveEnded).TotalMilliseconds);
            }
            // Only now is a dead letter certain: a save that fails rolls the batch back.
            if (deadLettered > 0) LogDeadLetters(batch, failures.AsSpan(0, failedCount));
            RecordAgeAtPublish(successes.AsSpan(0, successful));
            // A store's Retried counts every failure it recorded, the dead-lettered and deferred ones too; the counter counts
            // only the rows that wait for another attempt after a charged failure. The built-in stores report every failure
            // they were given, so each row is counted under its type. A store that reports another number keeps the untagged
            // count it gave, clamped, so one that already left out its dead letters adds no negative.
            if (outcome.Retried != failedCount)
                OutboxInstrumentation.MessagesRetried.Add(Math.Max(0, outcome.Retried - deadLettered - deferred - putOff));
            CountFailures(batch, outcomes.AsSpan(0, count), failures.AsSpan(0, failedCount), countRetried: outcome.Retried == failedCount);
            ct.ThrowIfCancellationRequested();
            // Released rows of an unknown type come straight back on the next read, so they do not count as work left to do;
            // otherwise they would make the drain read them again in a tight loop. Deferred rows are in Retried: the lane
            // moved past them (OutboxPipeline.MayHaveMore).
            return new OutboxDispatchResult(count, outcome.Completed, outcome.Retried, outcome.Released - releasedUnknownTypes, publisherUnavailable) { PutOff = putOff, CutShort = cutShort };
        }
        finally
        {
            if (_isolation is { Running: true } && chain is not OutboxEarlyRead)
            {
                for (var i = 0; i < count; i++)
                {
                    if (outcomes[i].State == PublishState.PutOff)
                        _isolation.Of(batch[i]).EndPutOff(saved);
                }
            }
            // Every publisher has finished here, so the payloads can go back with the connection.
            // A batch that reached its save ends where the save ended; one that failed before it reads the clock here.
            var disposeStarted = saveEnded != 0 ? saveEnded : Stopwatch.GetTimestamp();
            try { await owned.DisposeAsync(); }
            finally
            {
                var ended = Stopwatch.GetTimestamp();
                if (!saved) OutboxInstrumentation.OutboxRollbackDuration.Record(Stopwatch.GetElapsedTime(disposeStarted, ended).TotalMilliseconds);
                OutboxInstrumentation.OutboxTransactionDuration.Record(Stopwatch.GetElapsedTime(transactionStarted, ended).TotalMilliseconds);
                // Only the slots of this batch were written; the rest of the rented array is still clear.
                outcomes.AsSpan(0, count).Clear();
                ArrayPool<PublishResult>.Shared.Return(outcomes);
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
    /// For a fresh batch that published nothing: whether its <see cref="PublishState.Unavailable"/> and
    /// <see cref="PublishState.NoDestination"/> outcomes are charged because such batches have kept the broker unavailable for
    /// <paramref name="limit"/>. The first of them starts the clock. An <see cref="PublishState.Outage"/> is broker-wide
    /// evidence, so it restarts the clock and is never charged.
    /// </summary>
    private bool FreshOutageExpired(ReadOnlySpan<PublishResult> outcomes, TimeSpan limit)
    {
        var unavailable = false;
        foreach (ref readonly var outcome in outcomes)
        {
            if (outcome.State == PublishState.Outage)
            {
                Volatile.Write(ref _freshOutageSince, 0);
                return false;
            }
            unavailable |= outcome.State is PublishState.Unavailable or PublishState.NoDestination;
        }
        if (!unavailable) return false;
        var now = _timeProvider.GetTimestamp();
        var since = Interlocked.CompareExchange(ref _freshOutageSince, now, 0);
        return since != 0 && _timeProvider.GetElapsedTime(since, now) >= limit;
    }

    /// <summary>
    /// Whether the last fresh batch of this process that met an outage did so at most
    /// <see cref="OutboxOptions.PublishBatchTimeout"/> plus the worker's longest pause ago, no batch that started to publish
    /// after it has published, and no fresh batch has been charged through
    /// <see cref="OutboxOptions.ChargeUnavailableAfter"/> since. A batch that started earlier does not count, because its success can
    /// be older than the outage. The fresh lane reads again within that time while an outage lasts, so an older mark means the
    /// lane has stopped meeting it.
    /// </summary>
    private bool FreshLaneInOutage()
    {
        // Equal when that batch itself also published a message: its outage still counts.
        return Volatile.Read(ref _freshOutage) is { } outage && outage.Batch >= Volatile.Read(ref _lastPublished)
            && _timeProvider.GetElapsedTime(outage.At) < _options.PublishBatchTimeout + FreshOutageMarkAge;
    }

    // Concurrent batches end in any order, so a lower number never replaces a higher one.
    private void RaiseLastPublished(long batchNumber)
    {
        var seen = Volatile.Read(ref _lastPublished);
        while (batchNumber > seen)
        {
            var prior = Interlocked.CompareExchange(ref _lastPublished, batchNumber, seen);
            if (prior == seen) return;
            seen = prior;
        }
    }

    /// <summary>
    /// Logs why dispatch stopped, naming the first message released as an outage, when the reason differs from the one
    /// logged last, so a long outage with one reason logs once.
    /// </summary>
    private void ReportOutage(in OutboxStoredMessage message, string reason)
    {
        if (!string.Equals(Interlocked.Exchange(ref _outageReason, reason), reason, StringComparison.Ordinal))
            OutboxLogger.LogDispatchOutage(logger, reason, message.Id, message.TypeId);
    }

    /// <summary>
    /// One error line per dead-lettered message of a saved batch. The failures were recorded in batch order, so one pass over
    /// the batch finds each one's row.
    /// </summary>
    private void LogDeadLetters(IReadOnlyList<OutboxStoredMessage> batch, ReadOnlySpan<OutboxRetry> failures)
    {
        var at = 0;
        foreach (ref readonly var failure in failures)
        {
            while (batch[at].Id != failure.Id) at++;
            if (failure.RetryAfter is null)
                OutboxLogger.LogDeadLettered(logger, failure.Id, batch[at].TypeId, failure.NextRetryCount, failure.Error);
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
    /// How long a deferred row waits: its age (<paramref name="nowUnixMilliseconds"/> minus the time in its id), at least one
    /// and at most fifteen minutes. A row written during a rolling deploy is tried again soon; one whose cause has lasted
    /// longer is read less often, and none waits more than fifteen minutes after its cause is gone.
    /// </summary>
    internal static TimeSpan DeferralDelay(Guid id, long nowUnixMilliseconds) => TimeSpan.FromMilliseconds(Math.Clamp(
        nowUnixMilliseconds - OutboxMessageIds.GetUnixMilliseconds(id), ShortestDeferralMilliseconds, LongestDeferralMilliseconds));

    /// <summary>
    /// The batch span: one per dispatched batch, linked to every stored traceparent (links are fixed at creation, so samplers
    /// see them). The span begins before publishing and carries events for the preceding claim.
    /// </summary>
    private static void StartBatchActivity(IReadOnlyList<OutboxStoredMessage> batch, OutboxReadLane lane,
        long claimStarted, long claimCompleted, bool chainedRead)
    {
        // A synchronous activity listener can dispatch another batch on this thread.
        var links = t_links ?? [];
        t_links = null;
        Activity? activity;
        try
        {
            // The rows of one producer transaction share a traceparent and are neighbours: parse it once, which saves its two
            // id strings per further row. Each row still gets its own link.
            ReadOnlySpan<byte> previous = default;
            var parsed = false;
            ActivityContext context = default;
            for (var i = 0; i < batch.Count; i++)
            {
                var traceParent = batch[i].TraceParent.Span;
                if (previous.IsEmpty || !traceParent.SequenceEqual(previous))
                {
                    parsed = TraceParentUtf8.TryParse(traceParent, out context);
                    previous = traceParent;
                }
                if (parsed) links.Add(new ActivityLink(context));
            }
#pragma warning disable SS062 // StopBatchActivity stops it: the span lives in Activity.Current, not in a local.
            activity = OutboxInstrumentation.ActivitySource.StartActivity(BatchSpanName, ActivityKind.Producer,
                parentContext: default, tags: null, links: links.Count == 0 ? null : links);
#pragma warning restore SS062
        }
        finally
        {
            links.Clear();
            t_links = links;
        }
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("messaging.batch.message_count", batch.Count);
            activity.SetTag("outbox.lane", lane == OutboxReadLane.Due ? "due" : "fresh");
            activity.SetTag("outbox.claim.mode", chainedRead ? "save_and_read" : "read");
            if (claimStarted != 0)
            {
                OutboxDispatchTracing.AddPhase(activity, "outbox.claim.started", claimStarted);
                OutboxDispatchTracing.AddPhase(activity, "outbox.claim.completed", claimCompleted);
            }
            if (OutboxDispatchTracing.CaptureLocalTimings(activity))
            {
                var ids = new Guid[batch.Count];
                for (var i = 0; i < ids.Length; i++) ids[i] = batch[i].Id;
                activity.SetCustomProperty("outbox.dispatch.message_ids", ids);
            }
        }
    }

    private static void RecordBatchPhase(string name, long timestamp = 0)
    {
        if (OutboxInstrumentation.ActivitySource.HasListeners() && Activity.Current is { IsAllDataRequested: true, OperationName: BatchSpanName } activity
            && ReferenceEquals(activity.Source, OutboxInstrumentation.ActivitySource))
        {
            OutboxDispatchTracing.AddPhase(activity, name, timestamp != 0 ? timestamp : Stopwatch.GetTimestamp());
        }
    }

    private const string BatchSpanName = "outbox.dispatch";
    [ThreadStatic] private static List<ActivityLink>? t_links;

    /// <summary>
    /// Stops the span <see cref="StartBatchActivity"/> made current. Activity.Current flows only into awaited calls, never back,
    /// so here it is still that span, or the caller's Activity when none was started (a dispatch never runs inside another).
    /// </summary>
    private static void StopBatchActivity()
    {
        if (Activity.Current is { OperationName: BatchSpanName } activity && ReferenceEquals(activity.Source, OutboxInstrumentation.ActivitySource))
            activity.Dispose();
    }

    /// <summary>Tells the next fresh read that the poll caused it, and no signal.</summary>
    internal void WokenByPoll() => Volatile.Write(ref _wokenByPoll, 1);

    private void CountFoundByPoll(IReadOnlyList<OutboxStoredMessage> batch)
    {
        if (!OutboxInstrumentation.MessagesFoundByPoll.Enabled) return;
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        int young = 0, middle = 0, old = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            var age = now - OutboxMessageIds.GetUnixMilliseconds(batch[i].Id);
            if (age < 1_000) young++;
            else if (age <= 10_000) middle++;
            else old++;
        }
        Count(young, "under_1s");
        Count(middle, "1s_to_10s");
        Count(old, "over_10s");

        static void Count(int messages, string age)
        {
            if (messages > 0) OutboxInstrumentation.MessagesFoundByPoll.Add(messages, new KeyValuePair<string, object?>("outbox.id_age", age));
        }
    }

    /// <summary>Enqueue-to-completion age of each completed message: now minus the time in its id. Skipped without a listener.</summary>
    private void RecordAgeAtPublish(ReadOnlySpan<Guid> completed)
    {
        if (!OutboxInstrumentation.MessageAgeAtPublish.Enabled || completed.IsEmpty) return;
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var id in completed)
            OutboxInstrumentation.MessageAgeAtPublish.Record((now - OutboxMessageIds.GetUnixMilliseconds(id)) / (double)TimeSpan.MillisecondsPerSecond);
    }

    /// <summary>
    /// Publishes the batch with at most <see cref="OutboxOptions.PublishParallelism"/> publishes unfinished. Every publish starts
    /// on this thread; one that finishes synchronously is done on the spot, and the loop waits only when the window is full
    /// or everything has started. Any finished publish frees its place, so a slow message holds back only itself.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishInWindowAsync(IReadOnlyList<OutboxStoredMessage> batch, PublishResult[] results,
        CancellationToken publishToken, CancellationToken abandonToken, OutboxIsolation? isolation = null,
        OutboxReadLane lane = OutboxReadLane.Fresh, OutboxEarlyRead? early = null)
    {
        var count = batch.Count;
        var limit = Math.Min(_options.PublishParallelism, count);
        if (!_windows.TryDequeue(out var window)) window = new PublishWindow(this);
        window.Start(limit, batch, results, publishToken, abandonToken);
        if (isolation is not null) window.Isolate(isolation, limit, lane, early);
        // After an error nothing new starts, but publishers still read the batch's payloads, so every publish in flight
        // finishes before the error leaves.
        for (var index = 0; index < count && window.Error is null; index++)
        {
            while (window.Unfinished == limit)
            {
                await window.WaitAsync();
                window.Reap();
            }
            if (window.Error is not null) break;
            window.Add(index);
        }
        while (window.Unfinished > 0)
        {
            await window.WaitAsync();
            window.Reap();
        }
        var error = window.End();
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
            // A host stop: Classify releases a send it cut short without a retry.
            for (var i = 0; i < count; i++)
                results[i] = Classify(reported[i], batch, i, alone: false, abandonToken);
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
    /// <remarks>
    /// An entry holds the publisher's own ValueTask, and the window classifies its result as <see cref="PublishAtAsync"/>
    /// does, so a publish costs no state machine of the dispatcher's: with many in flight, pooled ones missed the pool's
    /// per-thread cache and were allocated.
    /// </remarks>
    private sealed class PublishWindow(OutboxDispatcher dispatcher) : IValueTaskSource
    {
        /// <summary>One place in the window, reused with it. Only its own callback marks it done.</summary>
        private sealed class Entry
        {
            private readonly PublishWindow _window;
            private bool _done;
            internal readonly Action Finished;
            internal ValueTask<OutboxPublishResult> Publish;
            internal int Index;
            internal IsolatedSend Send;

            internal Entry(PublishWindow window)
            {
                _window = window;
                Finished = OnFinished;
            }

            internal bool Done => Volatile.Read(ref _done);

            internal void Clear()
            {
                Publish = default;
                Send = default;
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
        // The batch being published, from Start to End; an idle window keeps none of it.
        private IReadOnlyList<OutboxStoredMessage> _batch = [];
        private PublishResult[] _results = [];
        private CancellationToken _publishToken;
        private CancellationToken _abandonToken;
        // The rest is used only with isolation.
        private OutboxIsolation? _isolation;
        private OutboxEarlyRead? _early;
        private OutboxReadLane _lane;
        private long _started;
        private int _firstSends;

        internal int Unfinished { get; private set; }

        /// <summary>The first exception classifying a result threw (the logger, say). Publisher failures are results, so this is a bug.</summary>
        internal ExceptionDispatchInfo? Error { get; private set; }

        internal void Start(int limit, IReadOnlyList<OutboxStoredMessage> batch, PublishResult[] results,
            CancellationToken publishToken, CancellationToken abandonToken)
        {
            if (_entries.Length < limit)
            {
                var entries = new Entry[limit];
                _entries.CopyTo(entries, 0);
                for (var i = _entries.Length; i < limit; i++) entries[i] = new Entry(this);
                _entries = entries;
            }
            Error = null;
            _batch = batch;
            _results = results;
            _publishToken = publishToken;
            _abandonToken = abandonToken;
        }

        internal void Isolate(OutboxIsolation isolation, int limit, OutboxReadLane lane, OutboxEarlyRead? early)
        {
            _isolation = isolation;
            _early = early;
            _lane = lane;
            _firstSends = limit;
            _started = Stopwatch.GetTimestamp();
        }

        /// <summary>Ends the batch once nothing is unfinished, and returns its error.</summary>
        internal ExceptionDispatchInfo? End()
        {
            _batch = [];
            _results = [];
            _publishToken = _abandonToken = default;
            _isolation = null;
            _early = null;
            return Error;
        }

        /// <summary>Starts publishing the message at <paramref name="index"/>.</summary>
        internal void Add(int index)
        {
            // Not started before the deadline: left Unfinished, so it is released without spending a retry.
            if (_publishToken.IsCancellationRequested) return;
            ValueTask<OutboxPublishResult> publish;
            IsolatedSend send = default;
            // A throw before the publisher returned a task is classified like a faulted task (error path only).
#pragma warning disable CA2012 // The window keeps the publish and reads its result exactly once, in Observe.
            try
            {
                if (_isolation is null) publish = dispatcher.StartPublish(_batch[index], _publishToken);
                else if (!TryStartIsolated(index, out send, out publish)) return;
            }
            catch (Exception ex) { publish = ValueTask.FromException<OutboxPublishResult>(ex); }
#pragma warning restore CA2012
            // Nothing is registered on it yet, so a publish that reads as completed has finished completing.
            if (publish.IsCompleted)
            {
                Observe(index, publish, send);
                return;
            }
            var entry = _entries[Unfinished++];
            entry.Publish = publish;
            entry.Send = send;
            entry.Index = index;
            // A publisher whose ValueTask rejects the callback broke its contract. The error stops new publishes, and the
            // loop still drains those in flight before it leaves, because they read the batch's payloads.
            try { publish.GetAwaiter().UnsafeOnCompleted(entry.Finished); }
            catch (Exception ex)
            {
                entry.Clear();
                Unfinished--;
                Error ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        /// <summary>
        /// Rules 1 and 3: puts a row of a paused destination off without sending it, and leaves one whose limit no longer fits
        /// into the batch for the next batch. The first sends always go, so that each batch moves on.
        /// </summary>
        private bool TryStartIsolated(int index, out IsolatedSend send, out ValueTask<OutboxPublishResult> publish)
        {
            var isolation = _isolation!; // ! The caller has checked it.
            var message = _batch[index];
            send = default;
            publish = default;
            // It has no destination here, so no pause touches it.
            if (!dispatcher.CanSend(message, out var queue, out var refusal))
            {
                publish = new(refusal);
                return true;
            }
            OutboxDestination destination;
            // The name can come from the application. Its error is no message's: it ends the batch, and nobody is charged.
            try { destination = isolation.Of(message.TypeId, queue); }
            catch (Exception ex)
            {
                Error ??= ExceptionDispatchInfo.Capture(ex);
                return false;
            }
            var probe = _early is not null && ReferenceEquals(_early.Probe, destination);
            if (destination.IsPaused && !probe)
            {
                _results[index] = PutOff(destination, _early);
                return false;
            }
            var limit = isolation.LimitOf(destination, probe);
            if (_firstSends > 0) _firstSends--;
            else if (limit + isolation.Times.Questions > dispatcher._options.PublishBatchTimeout - Stopwatch.GetElapsedTime(_started)) return false;
            send = new IsolatedSend(destination, destination.StartSend());
            publish = isolation.Publisher.PublishWithinAsync(message, new OutboxSendLimit(limit, probe)
            {
                Observer = destination, Sequence = send.Sequence, WaitsForOwnFailure = _lane == OutboxReadLane.Due && _early is null,
            }, _publishToken);
            return true;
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
                var index = entry.Index;
                var send = entry.Send;
                entry.Clear();
                Observe(index, finished, send);
            }
        }

        /// <summary>Reads the result once, which also gives a pooled publish back, and records what it stands for.</summary>
        private void Observe(int index, in ValueTask<OutboxPublishResult> finished, in IsolatedSend send)
        {
            try
            {
                OutboxPublishResult result;
#pragma warning disable S5034, VSTHRD002 // The publish has finished (Add saw it completed, Reap saw its callback), so this never blocks; a failure is the catch's to classify.
                try { result = finished.GetAwaiter().GetResult(); }
#pragma warning restore S5034, VSTHRD002
                catch (Exception ex)
                {
                    if (dispatcher.Threw(ex, _batch[index].Id, _publishToken, _abandonToken) is { } outcome)
                        _results[index] = send.Destination is null ? outcome : IsolateThrown(outcome, send, _early);
                    return;
                }
                _results[index] = send.Destination is null ? dispatcher.Classify(result, _batch, index, alone: false, _abandonToken)
                    : dispatcher.ClassifyIsolated(result, send, _early, _batch, index, alone: false, _abandonToken);
            }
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
        bool alone, CancellationToken publishToken, CancellationToken abandonToken)
    {
        // Not started before the deadline: left Unfinished, so it is released without spending a retry.
        if (publishToken.IsCancellationRequested) return;
        OutboxPublishResult result;
        try
        {
            result = alone ? await publisher.PublishAloneAsync(batch[index], publishToken) : await StartPublish(batch[index], publishToken);
        }
        catch (Exception ex)
        {
            if (Threw(ex, batch[index].Id, publishToken, abandonToken) is { } outcome) results[index] = outcome;
            return;
        }
        results[index] = Classify(result, batch, index, alone, abandonToken);
    }

    /// <summary>One send under isolation: its destination, its place in the order of that destination's sends, and its start.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly struct IsolatedSend(OutboxDestination destination, long sequence)
    {
        internal readonly OutboxDestination? Destination = destination;
        internal readonly long Sequence = sequence;
        internal readonly long Started = Stopwatch.GetTimestamp();
    }

    /// <summary>A row claimed early waits already, so nothing of it is written again: its claim is given back.</summary>
    private static PublishResult PutOff(OutboxDestination destination, OutboxEarlyRead? early)
    {
        if (early is not null) return default;
        destination.BeginPutOff();
        return new PublishResult(PublishState.PutOff, destination.Mark);
    }

    /// <summary>
    /// The lone republish of an interrupted message under isolation. It has no limit of its own (the publisher holds every other
    /// send back meanwhile), but a paused destination gets none, and its answer counts.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishAloneIsolatedAsync(int index, IReadOnlyList<OutboxStoredMessage> batch, PublishResult[] results,
        OutboxIsolation isolation, OutboxEarlyRead? early, CancellationToken publishToken, CancellationToken abandonToken)
    {
        if (publishToken.IsCancellationRequested) return;
        var message = batch[index];
        var destination = isolation.Of(message);
        if (destination.IsPaused && !ReferenceEquals(early?.Probe, destination))
        {
            results[index] = PutOff(destination, early);
            return;
        }
        var send = new IsolatedSend(destination, destination.StartSend());
        OutboxPublishResult result;
        try { result = await publisher.PublishAloneAsync(message, publishToken); }
        catch (Exception ex)
        {
            if (Threw(ex, message.Id, publishToken, abandonToken) is { } outcome) results[index] = IsolateThrown(outcome, send, early);
            return;
        }
        results[index] = ClassifyIsolated(result, send, early, batch, index, alone: true, abandonToken);
    }

    /// <summary>Rules 2 and 7: what an answer or a silence says about the destination. The rest is classified as without isolation.</summary>
    private PublishResult ClassifyIsolated(in OutboxPublishResult result, in IsolatedSend send, OutboxEarlyRead? early,
        IReadOnlyList<OutboxStoredMessage> batch, int index, bool alone, CancellationToken abandonToken)
    {
        var destination = send.Destination!; // ! Every isolated send has one.
        switch (result.Status)
        {
            case OutboxPublishStatus.Published:
            case OutboxPublishStatus.Failed:
            case OutboxPublishStatus.Unavailable when result.DestinationMissing && !abandonToken.IsCancellationRequested:
                destination.Answered(send.Sequence, Stopwatch.GetElapsedTime(send.Started));
                if (early is not null && ReferenceEquals(early.Probe, destination)) early.Answered = true;
                break;
            // A host stop: the result is discarded, and nothing is paused for it.
            case OutboxPublishStatus.NoAnswer when abandonToken.IsCancellationRequested:
                return default;
            case OutboxPublishStatus.NoAnswer:
                if (ReferenceEquals(early?.Probe, destination)) return default;
                if (!destination.OwnFailure(send.Sequence, recordPutOff: early is null))
                    return early is null ? new PublishResult(PublishState.PutOff, destination.Mark) : default;
                return early is not null ? new PublishResult(PublishState.HandedOver, NoAnswerText)
                    : Classify(OutboxPublishResult.Failed(NoAnswerText), batch, index, alone, abandonToken);
            // A row claimed early waits already, so a silent broker costs it nothing, whatever its retry count.
            case OutboxPublishStatus.Unavailable or OutboxPublishStatus.Outage when early is not null && !abandonToken.IsCancellationRequested:
                early.BrokerSilent = true;
                return new PublishResult(PublishState.Outage, ErrorOf(result));
        }
        return Classify(result, batch, index, alone, abandonToken);
    }

    /// <summary>A send that the end of the batch cut short: its own failure, part of a pause, or as without isolation.</summary>
    private static PublishResult IsolateThrown(in PublishResult outcome, in IsolatedSend send, OutboxEarlyRead? early)
    {
        if (outcome.State != PublishState.Unavailable) return outcome;
        if (early is not null)
        {
            early.BrokerSilent = true;
            return new PublishResult(PublishState.Outage, outcome.Error);
        }
        var destination = send.Destination!; // ! Every isolated send has one.
        if (destination.AnsweredAfter(send.Sequence)) return new PublishResult(PublishState.Failed, NoAnswerText);
        return destination.BelongsToPause(send.Sequence) ? PutOff(destination, null) : outcome;
    }

    /// <summary>The start of one publish without isolation, for a row that <see cref="CanSend"/> lets through.</summary>
    private ValueTask<OutboxPublishResult> StartPublish(in OutboxStoredMessage message, CancellationToken publishToken) =>
        CanSend(message, out _, out var refusal) ? publisher.PublishAsync(message, publishToken) : new(refusal);

    /// <summary>
    /// Whether the publisher may get the row. One in an encoding this version does not know is not handed over: the publisher would send
    /// its body without naming the encoding, and the consumer could not tell. The same holds for metadata of a newer version,
    /// which would go out incomplete, and for a queue that the publisher or this process does not know, whose message would go elsewhere.
    /// Metadata that is no metadata at all cannot get better by waiting: a dead letter.
    /// </summary>
    /// <param name="message">The row, whose metadata is read here once.</param>
    /// <param name="queue">The queue that the row names, or null.</param>
    /// <param name="refusal">What to report for a row that may not.</param>
    private bool CanSend(in OutboxStoredMessage message, out string? queue, out OutboxPublishResult refusal)
    {
        queue = null;
        refusal = default;
        if (Knows(message.Encoding))
        {
            if (message.Metadata.IsEmpty) return true;
            switch (OutboxMetadata.ReadAll(message.Metadata.Span, out var metadata))
            {
                case OutboxMetadataState.Readable when metadata.Queue.IsEmpty || (publisher.SendsToQueues && OutboxQueues.TryGet(metadata.Queue, out queue)):
                    return true;
                case OutboxMetadataState.Invalid:
                    refusal = OutboxPublishResult.Rejected("The row's metadata is not valid.");
                    return false;
            }
        }
        refusal = OutboxPublishResult.UnknownType;
        return false;
    }

    private static OutboxMetadataState MetadataState(in OutboxStoredMessage message) =>
        message.Metadata.IsEmpty ? OutboxMetadataState.Readable : OutboxMetadata.Read(message.Metadata.Span, out _);

    internal static bool Knows(OutboxContentEncoding encoding) =>
        encoding is OutboxContentEncoding.None or OutboxContentEncoding.MessagePackLz4BlockArray or OutboxContentEncoding.ZstdDictionary;

    private bool CanSendAll(IReadOnlyList<OutboxStoredMessage> batch)
    {
        for (var i = 0; i < batch.Count; i++)
            if (!CanSend(batch[i], out _, out _)) return false;
        return true;
    }

    /// <summary>What a publish that threw stands for; null for a host stop, which discards the result.</summary>
    private PublishResult? Threw(Exception ex, Guid id, CancellationToken publishToken, CancellationToken abandonToken)
    {
        if (ex is OperationCanceledException)
        {
            // A host stop: the result is discarded, so it must not count as an outage either.
            if (abandonToken.IsCancellationRequested) return null;
            if (publishToken.IsCancellationRequested) return new PublishResult(PublishState.Unavailable, OutboxErrorText.Describe(ex));
        }
        // A publisher throws only for what it cannot classify. The full exception (stack included) goes to the log; the
        // row stores only its type and message.
        OutboxLogger.LogPublishFailed(logger, ex, id);
        return new PublishResult(PublishState.Failed, OutboxErrorText.Describe(ex));
    }

    /// <summary>Takes the batch and the index, so a published message fetches no row; only a log line or a tag reads one.</summary>
    private PublishResult Classify(in OutboxPublishResult result, IReadOnlyList<OutboxStoredMessage> batch, int index, bool alone,
        CancellationToken abandonToken)
    {
        switch (result.Status)
        {
            case OutboxPublishStatus.Published:
                return new PublishResult(PublishState.Published, null);
            case OutboxPublishStatus.UnknownType:
            {
                var message = batch[index];
                var (tag, error) = !Knows(message.Encoding) ? (TypeTag(message.TypeId), UnknownEncodingOf(message.Encoding))
                    : MetadataState(message) == OutboxMetadataState.NewerVersion ? (TypeTag(message.TypeId), NewerMetadata())
                    : QueueNotSent(message) is { } noQueue ? (TypeTag(message.TypeId), noQueue)
                    : UnknownTypeOf(message.TypeId);
                OutboxInstrumentation.UnknownTypes.Add(1, new KeyValuePair<string, object?>("outbox.type_id", tag));
                return new PublishResult(PublishState.UnknownType, error);
            }
            // Republished alone or released, so this attempt's text is never stored.
            case OutboxPublishStatus.Interrupted when !alone:
                return new PublishResult(PublishState.Interrupted, null);
            // Never sent: released without a retry and not an outage. During a host stop a publisher that found itself
            // disposed reports an outage, and one whose send the stop cut short reports Unavailable: both belong here too,
            // or a stop would spend the retries of a due row or of a batch with a published sibling.
            case OutboxPublishStatus.NotSent:
            case OutboxPublishStatus.Outage when abandonToken.IsCancellationRequested:
            case OutboxPublishStatus.Unavailable when abandonToken.IsCancellationRequested:
                return new PublishResult(alone ? PublishState.Interrupted : PublishState.Unfinished, null);
            // Released without spending a retry, so this text is never stored; the log line that says why dispatch stopped
            // shows it.
            case OutboxPublishStatus.Outage:
                return new PublishResult(PublishState.Outage, ErrorOf(result));
            case OutboxPublishStatus.Unavailable:
                return new PublishResult(result.DestinationMissing ? PublishState.NoDestination : PublishState.Unavailable, ErrorOf(result));
            case OutboxPublishStatus.Rejected:
            {
                var error = ErrorOf(result);
                OutboxLogger.LogPublishReported(logger, batch[index].Id, result.Status, error);
                return new PublishResult(PublishState.Rejected, error);
            }
            case OutboxPublishStatus.Failed:
            // Alone, an interruption is this message's own failure.
            case OutboxPublishStatus.Interrupted:
            {
                var error = ErrorOf(result);
                OutboxLogger.LogPublishReported(logger, batch[index].Id, result.Status, error);
                return new PublishResult(PublishState.Failed, error, result.RetryAfter);
            }
            default:
                return new PublishResult(PublishState.Failed, $"The publisher returned an undefined status {(byte)result.Status}.");
        }
    }

    /// <summary>The publisher's text, or a fixed one per status, so a failure without text allocates none.</summary>
    private static string ErrorOf(in OutboxPublishResult result) => result.Error ?? result.Status switch
    {
        OutboxPublishStatus.Failed => "The publisher reported Failed.",
        OutboxPublishStatus.Rejected => "The publisher reported Rejected.",
        OutboxPublishStatus.Unavailable => "The publisher reported Unavailable.",
        OutboxPublishStatus.Outage => "The publisher reported Outage.",
        OutboxPublishStatus.Interrupted => "The publisher reported Interrupted.",
        _ => $"The publisher reported {result.Status}.",
    };

    private static object TypeTag(int typeId) => s_typeTags.GetOrAdd(typeId, static id => id);

    /// <summary>
    /// Counts each saved failure under its row's <c>outbox.type_id</c>: dead-lettered (no delay), deferred (saved with the row's
    /// count minus one, see <see cref="OutboxRetry"/>) or, when <paramref name="countRetried"/>, retried. A row put off for a paused destination counts under the destination.
    /// </summary>
    private void CountFailures(IReadOnlyList<OutboxStoredMessage> batch, ReadOnlySpan<PublishResult> outcomes,
        ReadOnlySpan<OutboxRetry> failures, bool countRetried)
    {
        if (!OutboxInstrumentation.MessagesRetried.Enabled && !OutboxInstrumentation.MessagesFailedPermanently.Enabled
            && !OutboxInstrumentation.MessagesDeferred.Enabled && !OutboxInstrumentation.MessagesPutOff.Enabled)
        {
            return;
        }
        // The failures were added in batch order, so one pass pairs each with its row; a published row is skipped unfetched.
        for (int i = 0, j = 0; j < failures.Length && i < outcomes.Length; i++)
        {
            if (outcomes[i].State == PublishState.Published) continue;
            var row = batch[i];
            ref readonly var failure = ref failures[j];
            if (row.Id != failure.Id) continue;
            j++;
            if (outcomes[i].State == PublishState.PutOff)
            {
                // ! Only isolation puts a row off.
                OutboxInstrumentation.MessagesPutOff.Add(1, new KeyValuePair<string, object?>(OutboxInstrumentation.DestinationTag, _isolation!.Of(row).Name));
                continue;
            }
            var tag = new KeyValuePair<string, object?>("outbox.type_id", TypeTag(row.TypeId));
            if (failure.RetryAfter is null) OutboxInstrumentation.MessagesFailedPermanently.Add(1, tag);
            else if (failure.RetryCount < row.RetryCount) OutboxInstrumentation.MessagesDeferred.Add(1, tag);
            else if (countRetried) OutboxInstrumentation.MessagesRetried.Add(1, tag);
        }
    }

    /// <summary>
    /// The boxed type id for the counter's tag and the text a deferral stores, made once per type id; the first sighting logs,
    /// so a row that keeps coming back logs once per process and allocates nothing more.
    /// </summary>
    private (object Tag, string Error) UnknownTypeOf(int typeId)
    {
        if (s_unknownTypes.TryGetValue(typeId, out var known)) return known;
        known = (TypeTag(typeId), string.Create(CultureInfo.InvariantCulture, $"Type id {typeId} has no registered type or route in this process."));
        if (s_unknownTypes.TryAdd(typeId, known)) OutboxLogger.LogUnknownMessageType(logger, typeId);
        return known;
    }

    /// <summary>The text a deferral stores for an unknown encoding, made and logged once per encoding like <see cref="UnknownTypeOf"/>.</summary>
    private string UnknownEncodingOf(OutboxContentEncoding encoding)
    {
        var value = (short)encoding;
        if (s_unknownEncodings.TryGetValue(value, out var known)) return known;
        known = string.Create(CultureInfo.InvariantCulture, $"This version does not know payload encoding {value}.");
        if (s_unknownEncodings.TryAdd(value, known)) OutboxLogger.LogUnknownEncoding(logger, value);
        return known;
    }

    /// <summary>The text a deferral stores for a row whose queue this process cannot send to, logged once per queue for up to 256 names; null for any other row.</summary>
    private string? QueueNotSent(in OutboxStoredMessage message)
    {
        if (message.ReadQueue() is not { } queue || (publisher.SendsToQueues && OutboxQueues.TryRead(message, out _))) return null;
        var reason = publisher.SendsToQueues ? $"the queue '{queue}' is not registered in this process (OutboxQueues.Add, SendsTo)."
            : $"the publisher of this process does not send to a queue, and the row names '{queue}'.";
        bool log;
        lock (s_queueNotSentGate) log = s_queueNotSentLogged.Count < 256 && s_queueNotSentLogged.Add(queue);
        if (log) OutboxLogger.LogQueueNotSent(logger, reason);
        return reason;
    }

    /// <summary>The text a deferral stores for metadata of a newer version, logged once in this process.</summary>
    private string NewerMetadata()
    {
        if (Interlocked.Exchange(ref s_newerMetadataLogged, 1) == 0) OutboxLogger.LogNewerMetadata(logger);
        return "The row's metadata was written in a newer format than this version knows.";
    }
}

/// <summary>Told by <see cref="OutboxDispatcher"/> that a read came back full, before the batch is published.</summary>
internal interface IOutboxFullReadObserver
{
    void OnFullRead();
}
