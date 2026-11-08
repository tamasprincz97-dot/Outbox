using CommunityToolkit.Diagnostics;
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

/// <summary>
/// Dispatches one batch while its transaction holds the row locks: read, publish, save the outcomes, commit.
/// The batch holds one connection across broker I/O, so every phase has a time limit.
/// </summary>
public sealed class OutboxDispatcher(
    IOutboxStore store,
    IOutboxPublisher publisher,
    IOptions<OutboxOptions> options,
    ILogger<OutboxDispatcher> logger)
{
    private readonly OutboxOptions _options = options.Value;
    private readonly ParallelOptions _parallelOptions = new() { MaxDegreeOfParallelism = options.Value.OutboxProcessorMaxParalleism };
    private static readonly TimeSpan OutcomeGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(30);
    private enum PublishState : byte { Unfinished, Published, Failed, Unavailable, Outage, Interrupted }
    private readonly record struct PublishResult(PublishState State, string? Error);

    /// <summary>Await the returned value exactly once.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default)
    {
        var transactionStarted = Stopwatch.GetTimestamp();
        var owned = await ReadAsync(ct);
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
            OutboxInstrumentation.MessagesAcquired.Add(count);
            // publishToken fires on the deadline or a host stop; ct alone tells them apart (a stop releases, a deadline fails).
            // ponytail: three fresh time-limit sources per batch (~450 B). Pooling them with TryReset races the
            // CancelAfter timer, which could hand a later batch an already-canceled save token; revisit only if this shows up.
            using var publishDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            publishDeadline.CancelAfter(_options.PublishBatchTimeout);
            var publishToken = publishDeadline.Token;
            var started = Stopwatch.GetTimestamp();
            if (count == 1 || _options.OutboxProcessorMaxParalleism == 1)
            {
                for (var index = 0; index < count; index++)
                    await PublishAtAsync(index, batch, outcomes, publishToken, ct, alone: false);
            }
            else
            {
                await PublishInParallelAsync(batch, outcomes, publishToken, ct);
            }

            // An interrupted message shared a channel with whatever closed it. Republished alone,
            // a repeat is its own fault, so a poison row cannot spend the retries of its neighbours.
            // Anything not reached (deadline, outage) stays Interrupted and is released without spending a retry.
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
            var brokerReachable = false;
            for (var i = 0; i < count && !brokerReachable; i++)
                brokerReachable = outcomes[i].State == PublishState.Published;
            var publisherUnavailable = false;
            for (var i = 0; i < count; i++)
            {
                switch (outcomes[i].State)
                {
                    case PublishState.Published:
                        successes[successful++] = batch[i].Id;
                        break;
                    case PublishState.Failed:
                    case PublishState.Unavailable when brokerReachable:
                        failures[failedCount++] = new OutboxRetry(batch[i].Id, batch[i].RetryCount, outcomes[i].Error!);
                        if (batch[i].RetryCount + 1 >= _options.RetryIntervals.Length) deadLettered++;
                        break;
                    case PublishState.Unavailable:
                    case PublishState.Outage:
                        publisherUnavailable = true;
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
                outcome = await owned.SaveAsync(successes.AsMemory(0, successful), failures.AsMemory(0, failedCount),
                    _options.RetryIntervals, saveDeadline.Token);
            }
            finally { OutboxInstrumentation.OutboxSaveDuration.Record(Stopwatch.GetElapsedTime(saveStarted).TotalMilliseconds); }
            saved = true;
            OutboxInstrumentation.MessagesRetried.Add(outcome.Retried);
            OutboxInstrumentation.MessagesFailedPermanently.Add(deadLettered);
            ct.ThrowIfCancellationRequested();
            return new OutboxDispatchResult(count, outcome.Completed, outcome.Retried, outcome.Released, publisherUnavailable);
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
            }
        }
    }

    /// <summary>The publish deadline starts after this, so reading needs its own limit to keep the transaction's age finite.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<IOutboxReadBatch> ReadAsync(CancellationToken ct)
    {
        using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readDeadline.CancelAfter(_options.BatchReadTimeout);
        try { return await store.ReadBatchAsync(_options.OutboxProcessorBatchSize, readDeadline.Token); }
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
        try
        {
            await publisher.PublishAsync(batch[index], publishToken);

            results[index] = new PublishResult(PublishState.Published, null);
        }
        catch (OperationCanceledException) when (abandonToken.IsCancellationRequested) { }
        catch (OutboxPublishInterruptedException) when (!alone)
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
}
