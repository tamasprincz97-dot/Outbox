using CommunityToolkit.Diagnostics;
using Princz.Outbox.Utils;
using Princz.Outbox.Logging;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Telemetry;

namespace Princz.Outbox.Outbox.BackgroundService;

public readonly record struct OutboxDispatchResult(int Acquired, int Published, int Acknowledged, int Retried, int LostClaims, int Released = 0, bool PublisherUnavailable = false);

/// <summary>Dispatches pooled batches without holding a database transaction or connection across broker I/O.</summary>
public sealed class OutboxDispatcher(
    IOutboxStore store,
    IOutboxPublisher publisher,
    IOptions<OutboxOptions> options,
    ILogger<OutboxDispatcher> logger,
    OutboxCommittedBatchQueue? committedBatches = null)
{
    /// <summary>Retains the original constructor for existing compiled integrations.</summary>
    public OutboxDispatcher(IOutboxStore store, IOutboxPublisher publisher, IOptions<OutboxOptions> options,
        ILogger<OutboxDispatcher> logger) : this(store, publisher, options, logger, null) { }

    private readonly OutboxOptions _options = options.Value;
    private static readonly TimeSpan OutcomeGracePeriod = TimeSpan.FromSeconds(5);
    private enum PublishState : byte { Unfinished, Published, Failed, Unavailable, Outage, Interrupted }
    private readonly record struct PublishResult(PublishState State, string? Error);

    /// <summary>Await the returned value exactly once. Each acquisition receives a unique fencing token.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(string instanceId, CancellationToken ct = default)
    {
        var token = string.Empty;
        var claimStarted = Stopwatch.GetTimestamp();
        OutboxCommittedBatchQueue.CommittedBatch? committed = null;
        OutboxMessageBatch? polled = null;
        if (committedBatches?.TryRead(out committed) != true)
        {
            token = $"{instanceId}/{Guid.NewGuid():N}";
            polled = await store.ClaimAsync(_options.OutboxProcessorBatchSize, token, _options.LeaseDuration, ct).ConfigureAwait(false);
            OutboxInstrumentation.OutboxClaimDuration.Record(Stopwatch.GetElapsedTime(claimStarted).TotalMilliseconds);
            // A fairness poll with no eligible rows must not put queued work to sleep.
            if (polled.Count == 0 && committedBatches?.TryRead(out committed, afterPolling: true) == true)
            {
                polled.Dispose();
                polled = null;
            }
        }
        if (committed is { } queued)
        {
            token = queued.Token;
            claimStarted = queued.Started;
        }
        using var reservation = committed;
        using var batch = committed?.Messages ?? polled!;
        if (committed is not null) OutboxInstrumentation.CommittedQueueAge.Record(Stopwatch.GetElapsedTime(claimStarted).TotalMilliseconds);
        if (batch.Count == 0) return default;
        OutboxInstrumentation.MessagesClaimed.Add(batch.Count);
        // A slow result transfer may consume the database lease before publication begins.
        // Fast claims keep the one-roundtrip path; an aged claim must prove ownership first.
        if (Stopwatch.GetElapsedTime(claimStarted).Ticks >= _options.LeaseDuration.Ticks / 3)
        {
            var owned = await RenewAsync(batch, token, ct).ConfigureAwait(false);
            if (owned != batch.Count)
            {
                OutboxInstrumentation.ClaimsLost.Add(batch.Count - owned);
                ThrowHelper.ThrowInvalidOperationException("Outbox lease expired or was reclaimed before publication.");
            }
        }
        var outcomes = ArrayPool<PublishResult>.Shared.Rent(batch.Count);
        var successes = ArrayPool<Guid>.Shared.Rent(batch.Count);
        OutboxRetry[]? failures = null;
        Guid[]? unfinished = null;
        try
        {
            // A host stop or lost ownership abandons outstanding work. The deadline alone is
            // a failed attempt for what is in flight and leaves the rest of the batch unspent.
            using var abandon = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var publishLifetime = CancellationTokenSource.CreateLinkedTokenSource(abandon.Token);
            publishLifetime.CancelAfter(_options.PublishBatchTimeout);
            using var renewalLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var renewalTimer = new PeriodicTimer(TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(10).Ticks, _options.LeaseDuration.Ticks / 3)));
            var renewal = RenewWhilePublishingAsync(renewalTimer, token, batch, abandon, renewalLifetime.Token);
            var started = Stopwatch.GetTimestamp();
            try
            {
                if (batch.Count == 1 || _options.OutboxProcessorMaxParalleism == 1)
                {
                    for (var index = 0; index < batch.Count; index++)
                        await PublishAtAsync(index, batch, outcomes, publishLifetime.Token, abandon.Token, alone: false).ConfigureAwait(false);
                }
                else
                {
                    await Parallel.ForAsync(0, batch.Count,
                        new ParallelOptions { MaxDegreeOfParallelism = _options.OutboxProcessorMaxParalleism },
                        (index, _) => PublishAtAsync(index, batch, outcomes, publishLifetime.Token, abandon.Token, alone: false)).ConfigureAwait(false);
                }

                // An interrupted message shared a channel with whatever closed it. Republished alone,
                // a repeat is its own fault, so a poison row cannot spend the retries of its neighbours.
                // Anything not reached stays Interrupted and is released without spending a retry.
                for (var i = 0; i < batch.Count; i++)
                {
                    if (outcomes[i].State != PublishState.Interrupted) continue;
                    await PublishAtAsync(i, batch, outcomes, publishLifetime.Token, abandon.Token, alone: true).ConfigureAwait(false);
                    if (outcomes[i].State is PublishState.Unavailable or PublishState.Outage) break;
                }
            }
            finally
            {
                // A normal stop completes the timer wait without throwing; cancellation still
                // interrupts an in-flight renewal, which must finish before outcome writes.
                renewalTimer.Dispose();
                await renewalLifetime.CancelAsync().ConfigureAwait(false);
                try { await renewal.ConfigureAwait(false); }
                catch (OperationCanceledException) when (renewalLifetime.IsCancellationRequested) { }
                OutboxInstrumentation.OutboxPublishDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            var successful = 0;
            var failed = 0;
            var unfinishedCount = 0;
            var deadLettered = 0;
            // A success proves the broker is reachable, so timeouts and unavailability in the same
            // batch belong to their messages. Without one, this is an outage and spends no retries.
            // ponytail: as many individually hanging messages as the publish parallelism also look like an
            // outage and stall dispatch until one is removed; add an outage time limit if that occurs.
            var brokerReachable = false;
            for (var i = 0; i < batch.Count && !brokerReachable; i++)
                brokerReachable = outcomes[i].State == PublishState.Published;
            var publisherUnavailable = false;
            for (var i = 0; i < batch.Count; i++)
            {
                var state = outcomes[i].State;
                if (state == PublishState.Published) successes[successful++] = batch[i].Id;
                else if (state == PublishState.Failed || (state == PublishState.Unavailable && brokerReachable))
                {
                    (failures ??= ArrayPool<OutboxRetry>.Shared.Rent(batch.Count))[failed++] = new OutboxRetry(batch[i].Id, batch[i].RetryCount, outcomes[i].Error!);
                    if (batch[i].RetryCount + 1 >= _options.RetryIntervals.Length) deadLettered++;
                }
                else
                {
                    publisherUnavailable |= state is PublishState.Unavailable or PublishState.Outage;
                    (unfinished ??= ArrayPool<Guid>.Shared.Rent(batch.Count))[unfinishedCount++] = batch[i].Id;
                }
            }
            if (publisherUnavailable) OutboxInstrumentation.PublisherOutages.Add(1);
            OutboxInstrumentation.MessagesPublished.Add(successful);

            // Outcomes must survive a host stop: an unrecorded publish is sent again and
            // unreleased work waits out its lease. Token fencing keeps these writes safe.
            using var outcomeLifetime = new CancellationTokenSource();
            using var hostStop = ct.Register(static state => ((CancellationTokenSource)state!).CancelAfter(OutcomeGracePeriod), outcomeLifetime);
            var acknowledged = 0;
            var retried = 0;
            var released = 0;
            Exception? acknowledgementError = null;
            if (successful > 0)
            {
                var outcomeStarted = Stopwatch.GetTimestamp();
                try { acknowledged = await store.CompleteAsync(successes.AsMemory(0, successful), token, outcomeLifetime.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { acknowledgementError = ex; }
                finally { OutboxInstrumentation.OutboxCompleteDuration.Record(Stopwatch.GetElapsedTime(outcomeStarted).TotalMilliseconds); }
            }
            try
            {
                if (unfinishedCount > 0)
                    released = await store.ReleaseAsync(unfinished!.AsMemory(0, unfinishedCount), token, outcomeLifetime.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Harmless: these rows become claimable again when their lease expires.
                OutboxLogger.LogReleaseFailed(logger, ex, unfinishedCount);
            }
            try
            {
                if (failed > 0)
                    retried = await store.RetryAsync(failures!.AsMemory(0, failed), token, _options.RetryIntervals, outcomeLifetime.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (acknowledgementError is not null) OutboxThrowHelper.ThrowAggregate(acknowledgementError, ex);
                throw;
            }
            if (acknowledgementError is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(acknowledgementError).Throw();
            var lost = successful - acknowledged + failed - retried;
            OutboxInstrumentation.ClaimsLost.Add(lost);
            OutboxInstrumentation.MessagesRetried.Add(retried);
            // ponytail: a fenced retry is not attributed to a row, so a lost claim can undercount here; have the store report it if that matters.
            OutboxInstrumentation.MessagesFailedPermanently.Add(Math.Min(deadLettered, retried));
            ct.ThrowIfCancellationRequested();
            return new OutboxDispatchResult(batch.Count, successful, acknowledged, retried, lost, released, publisherUnavailable);
        }
        finally
        {
            ArrayPool<PublishResult>.Shared.Return(outcomes, clearArray: true);
            ArrayPool<Guid>.Shared.Return(successes);
            if (failures is not null) ArrayPool<OutboxRetry>.Shared.Return(failures, clearArray: true);
            if (unfinished is not null) ArrayPool<Guid>.Shared.Return(unfinished);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishAtAsync(int index, OutboxMessageBatch batch, PublishResult[] results,
        CancellationToken publishToken, CancellationToken abandonToken, bool alone)
    {
        if (publishToken.IsCancellationRequested) return;
        try
        {
            if (alone) await publisher.PublishIsolatedAsync(batch[index], publishToken).ConfigureAwait(false);
            else await publisher.PublishAsync(batch[index], publishToken).ConfigureAwait(false);
            results[index] = new PublishResult(PublishState.Published, null);
        }
        catch (OutboxPublishDeferredException) { }
        catch (OperationCanceledException) when (abandonToken.IsCancellationRequested) { }
        catch (OutboxPublishInterruptedException ex) when (!alone)
        {
            // Republished alone or released, so this attempt's text is never stored.
            results[index] = new PublishResult(PublishState.Interrupted, null);
        }
        catch (OutboxPublisherUnavailableException ex) when (ex.IndependentOfMessage)
        {
            // Released without spending a retry, so this text is never stored.
            results[index] = new PublishResult(PublishState.Outage, null);
        }
        catch (Exception ex) when (ex is OutboxPublisherUnavailableException || (ex is OperationCanceledException && publishToken.IsCancellationRequested))
        {
            results[index] = new PublishResult(PublishState.Unavailable, ex.ToString());
        }
        catch (Exception ex)
        {
            OutboxLogger.LogPublishFailed(logger, ex, batch[index].Id);
            results[index] = new PublishResult(PublishState.Failed, ex.ToString());
        }
    }

    /// <summary>The ids keep renewal to the primary key, whatever the size of the backlog.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> RenewAsync(OutboxMessageBatch batch, string token, CancellationToken ct)
    {
        var ids = ArrayPool<Guid>.Shared.Rent(batch.Count);
        try
        {
            for (var i = 0; i < batch.Count; i++) ids[i] = batch[i].Id;
            return await store.RenewAsync(ids.AsMemory(0, batch.Count), token, _options.LeaseDuration, ct).ConfigureAwait(false);
        }
        finally { ArrayPool<Guid>.Shared.Return(ids); }
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

    private async ValueTask RenewWhilePublishingAsync(PeriodicTimer timer, string token, OutboxMessageBatch batch, CancellationTokenSource abandon, CancellationToken ct)
    {
        var expected = batch.Count;
        var previousAttemptFailed = false;
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var owned = await RenewAsync(batch, token, ct).ConfigureAwait(false);
                previousAttemptFailed = false;
                if (owned == expected) continue;
                OutboxLogger.LogLeaseOwnershipLost(logger, owned, expected);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // Renewing every third of the lease leaves room for one miss, so a database blip need not abort the batch.
                if (!previousAttemptFailed)
                {
                    previousAttemptFailed = true;
                    OutboxLogger.LogRenewalRetrying(logger, ex);
                    continue;
                }
                OutboxLogger.LogRenewalAbandoned(logger, ex);
            }
            await abandon.CancelAsync().ConfigureAwait(false);
            return;
        }
    }
}

