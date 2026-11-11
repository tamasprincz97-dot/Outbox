using CommunityToolkit.Diagnostics;
using Princz.Outbox.Logging;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Telemetry;

namespace Princz.Outbox.Outbox.BackgroundService;

/// <summary>
/// Dispatches one batch while its transaction holds the row locks: read, publish, save the outcomes, commit.
/// The batch holds one connection across broker I/O, so every phase has a time limit.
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
    private readonly ParallelOptions _parallelOptions = new() { MaxDegreeOfParallelism = options.Value.PublishParallelism };
    private static readonly TimeSpan OutcomeGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(30);
    private enum PublishState : byte { Unfinished, Published, Failed, Rejected, Unavailable, Outage, Interrupted, UnknownType }
    // Type ids already logged as unknown, so a row that keeps coming back logs once per process, not once per batch.
    private static readonly ConcurrentDictionary<int, byte> s_loggedUnknownTypes = new();
    private readonly record struct PublishResult(PublishState State, string? Error, TimeSpan? RetryAfter = null);

    /// <summary>Dispatches one batch of fresh rows. Await the returned value exactly once.</summary>
    public ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default) => DispatchAsync(OutboxReadLane.Fresh, ct);

    /// <summary>Dispatches one batch of the given lane's rows. Await the returned value exactly once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(OutboxReadLane lane, CancellationToken ct = default)
    {
        var transactionStarted = Stopwatch.GetTimestamp();
        var owned = await ReadAsync(lane, ct);
        OutboxInstrumentation.OutboxReadDuration.Record(Stopwatch.GetElapsedTime(transactionStarted).TotalMilliseconds);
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
        try
        {
            // The batch span becomes Activity.Current and the finally stops it. It is not kept in a local, so the untraced path
            // allocates nothing for it, not even a larger state machine.
            if (OutboxInstrumentation.ActivitySource.HasListeners()) StartBatchActivity(batch, lane);
            OutboxInstrumentation.MessagesAcquired.Add(count);
            // publishToken fires on the deadline or a host stop; ct alone tells them apart (a stop releases, a deadline fails).
            // ponytail: three fresh time-limit sources per batch (~450 B). Pooling them with TryReset races the
            // CancelAfter timer, which could hand a later batch an already-canceled save token; revisit only if this shows up.
            using var publishDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            publishDeadline.CancelAfter(_options.PublishBatchTimeout);
            var publishToken = publishDeadline.Token;
            var started = Stopwatch.GetTimestamp();
            if (count == 1 || _options.PublishParallelism == 1)
            {
                for (var index = 0; index < count; index++)
                    await PublishAtAsync(index, batch, outcomes, publishToken, ct, alone: false);
            }
            else
            {
                await PublishInParallelAsync(batch, outcomes, publishToken, ct);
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

            // Outcomes must survive a host stop, because an unrecorded publish is sent again.
            using var saveDeadline = new CancellationTokenSource(SaveTimeout);
            using var hostStop = ct.Register(static state => ((CancellationTokenSource)state!).CancelAfter(OutcomeGracePeriod), saveDeadline);
            var saveStarted = Stopwatch.GetTimestamp();
            OutboxSavedOutcomes outcome;
            try
            {
                outcome = await owned.SaveAsync(successes.AsMemory(0, successful), failures.AsMemory(0, failedCount), saveDeadline.Token);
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
        using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readDeadline.CancelAfter(_options.BatchReadTimeout);
        try { return await store.ReadBatchAsync(_options.BatchSize, lane, readDeadline.Token); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            return ThrowHelper.ThrowTimeoutException<IOutboxReadBatch>($"Reading an outbox batch took longer than {nameof(OutboxOptions.BatchReadTimeout)}.", ex);
        }
    }

    /// <summary>A separate method, so the closure that <see cref="Parallel.ForAsync{T}(T, T, ParallelOptions, Func{T, CancellationToken, ValueTask})"/> needs is allocated only on this path.</summary>
    private Task PublishInParallelAsync(IReadOnlyList<OutboxStoredMessage> batch, PublishResult[] results,
        CancellationToken publishToken, CancellationToken abandonToken) =>
        Parallel.ForAsync(0, batch.Count,
            _parallelOptions,
            (index, _) => PublishAtAsync(index, batch, results, publishToken, abandonToken, alone: false));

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
