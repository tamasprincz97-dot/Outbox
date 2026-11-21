using CommunityToolkit.Diagnostics;
using Princz.Outbox.Logging;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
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
    private static readonly ObjectPool<PublishWork> PublishWorkers =
        new DefaultObjectPool<PublishWork>(new DefaultPooledObjectPolicy<PublishWork>());
    private static readonly ResiliencePipeline<PublishState> IsolatedPublishRetry =
        new ResiliencePipelineBuilder<PublishState>()
            .AddRetry(new RetryStrategyOptions<PublishState>
            {
                Name = "outbox-isolated-publish",
                MaxRetryAttempts = 1,
                Delay = TimeSpan.Zero,
                ShouldHandle = static args => ValueTask.FromResult(
                    args.Outcome.Exception is null && args.Outcome.Result == PublishState.Interrupted)
            })
            .Build();

    private enum PublishState : byte { Unfinished, Published, Failed, Unavailable, Outage, Interrupted }
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct PublishResult(PublishState State, string? Error);

    /// <summary>Await the returned value exactly once.</summary>
    public ValueTask<OutboxDispatchResult> DispatchAsync(CancellationToken ct = default) =>
        DispatchAsync(null, ct);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<OutboxDispatchResult> DispatchAsync(OutboxPublishConcurrency? publishConcurrency, CancellationToken ct)
    {
        var transactionStarted = Stopwatch.GetTimestamp();
        var owned = await ReadAsync(ct).ConfigureAwait(false);
        OutboxInstrumentation.OutboxReadDuration.Record(Stopwatch.GetElapsedTime(transactionStarted).TotalMilliseconds);
        var batch = owned.Messages;
        var count = batch.Count;
        if (count == 0)
        {
            await owned.DisposeAsync().ConfigureAwait(false);
            return default;
        }
        var saved = false;
        var outcomes = ArrayPool<PublishResult>.Shared.Rent(count);
        var successes = ArrayPool<Guid>.Shared.Rent(count);
        OutboxRetry[]? failures = null;
        try
        {
            OutboxInstrumentation.MessagesAcquired.Add(count);
            // A host stop abandons outstanding work. The deadline alone is a failed attempt
            // for what is in flight and leaves the rest of the batch unspent.
            using var publishLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            publishLifetime.CancelAfter(_options.PublishBatchTimeout);
            var publishToken = publishLifetime.Token;
            var started = Stopwatch.GetTimestamp();
            try
            {
                var parallelism = _options.OutboxProcessorMaxParalleism;
                if (count > 1)
                    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);

                // A completed publish leaves no outstanding work. Start the other lanes at the first suspension.
                for (var index = 0; index < count && !publishToken.IsCancellationRequested; index++)
                {
                    var pending = PublishAtAsync(index, batch, outcomes, publishConcurrency, publishToken, ct, alone: false);
                    if (parallelism > 1 && index < count - 1 && !pending.IsCompleted)
                    {
                        await PublishConcurrentlyAsync(pending, index, count, batch, outcomes, publishConcurrency, parallelism,
                            ct, publishToken).ConfigureAwait(false);
                        break;
                    }

                    await pending.ConfigureAwait(false);
                }

                // An interrupted message shared a channel with whatever closed it. Republished alone,
                // a repeat is its own fault, so a poison row cannot spend the retries of its neighbours.
                // Anything not reached stays Interrupted and is released without spending a retry.
                for (var i = 0; i < count; i++)
                {
                    if (outcomes[i].State != PublishState.Interrupted) continue;
                    if (publishLifetime.IsCancellationRequested) break;
                    await RetryInterruptedPublishAsync(i, batch, outcomes, publishConcurrency, publishToken, ct)
                        .ConfigureAwait(false);
                    if (outcomes[i].State is PublishState.Unavailable or PublishState.Outage) break;
                }
            }
            finally { OutboxInstrumentation.OutboxPublishDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds); }

            var successful = 0;
            var failed = 0;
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
                var state = outcomes[i].State;
                if (state == PublishState.Published) successes[successful++] = batch[i].Id;
                else if (state == PublishState.Failed || (state == PublishState.Unavailable && brokerReachable))
                {
                    (failures ??= ArrayPool<OutboxRetry>.Shared.Rent(count))[failed++] = new OutboxRetry(batch[i].Id, batch[i].RetryCount, outcomes[i].Error!);
                    if (batch[i].RetryCount + 1 >= _options.RetryIntervals.Length) deadLettered++;
                }
                else publisherUnavailable |= state is PublishState.Unavailable or PublishState.Outage;
            }
            if (publisherUnavailable) OutboxInstrumentation.PublisherOutages.Add(1);
            OutboxInstrumentation.MessagesPublished.Add(successful);

            // Outcomes must survive a host stop, because an unrecorded publish is sent again.
            // Only the built-in save implementation has a known, call-scoped token lifetime.
            using var saveLifetime = new OutcomeDeadline(reusable: owned is NpgsqlOutboxReadBatch, ct);
            var saveStarted = Stopwatch.GetTimestamp();
            OutboxSavedOutcomes outcome;
            try
            {
                outcome = await owned.SaveAsync(successes.AsMemory(0, successful), (failures ?? []).AsMemory(0, failed),
                    _options.RetryIntervals, saveLifetime.Token).ConfigureAwait(false);
            }
            finally { OutboxInstrumentation.OutboxSaveDuration.Record(Stopwatch.GetElapsedTime(saveStarted).TotalMilliseconds); }
            saved = true;
            OutboxInstrumentation.MessagesRetried.Add(outcome.Retried);
            OutboxInstrumentation.MessagesFailedPermanently.Add(deadLettered);
            ct.ThrowIfCancellationRequested();
            return new OutboxDispatchResult(count, successful, outcome.Completed, outcome.Retried, outcome.Released, publisherUnavailable);
        }
        finally
        {
            // Every publisher has finished here, so the payloads can go back with the connection.
            var disposeStarted = Stopwatch.GetTimestamp();
            try { await owned.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                if (!saved) OutboxInstrumentation.OutboxRollbackDuration.Record(Stopwatch.GetElapsedTime(disposeStarted).TotalMilliseconds);
                OutboxInstrumentation.OutboxTransactionDuration.Record(Stopwatch.GetElapsedTime(transactionStarted).TotalMilliseconds);
                ArrayPool<PublishResult>.Shared.Return(outcomes, clearArray: true);
                ArrayPool<Guid>.Shared.Return(successes);
                if (failures is not null) ArrayPool<OutboxRetry>.Shared.Return(failures, clearArray: true);
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishConcurrentlyAsync(ValueTask first, int index, int messageCount, IReadOnlyList<OutboxStoredMessage> batch,
        PublishResult[] outcomes, OutboxPublishConcurrency? concurrency, int parallelism, CancellationToken abandonToken, CancellationToken ct)
    {
        var count = Math.Min(parallelism, messageCount - index);
        ValueTask[]? lanes = null;
        PublishWork? work = null;
        Exception? error = null;
        try
        {
            lanes = ArrayPool<ValueTask>.Shared.Rent(count);
            work = PublishWorkers.Get();
            work.Dispatcher = this;
            work.Batch = batch;
            work.Outcomes = outcomes;
            work.Concurrency = concurrency;
            work.AbandonToken = abandonToken;
            work.LastStarted = index;
            work.MessageCount = messageCount;

#pragma warning disable CA2012 // Each rented slot is awaited exactly once below.
            lanes[0] = work.RunAsync(first, ct);
            for (var lane = 1; lane < count; lane++)
                lanes[lane] = work.RunAsync(default, ct);
#pragma warning restore CA2012

            for (var lane = 0; lane < count; lane++)
            {
                try { await lanes[lane].ConfigureAwait(false); }
                catch (Exception ex) { error ??= ex; }
            }
        }
        finally
        {
            if (lanes is not null)
            {
                lanes.AsSpan(0, count).Clear();
                ArrayPool<ValueTask>.Shared.Return(lanes);
            }

            if (work is not null)
            {
                work.Clear();
                PublishWorkers.Return(work);
            }
            else
            {
                // If worker setup failed, the first publish still owns its payload.
                await first.ConfigureAwait(false);
            }
        }

        if (error is not null)
            ExceptionDispatchInfo.Throw(error);
    }

    private sealed class PublishWork
    {
        internal OutboxDispatcher? Dispatcher;
        internal IReadOnlyList<OutboxStoredMessage>? Batch;
        internal PublishResult[]? Outcomes;
        internal OutboxPublishConcurrency? Concurrency;
        internal CancellationToken AbandonToken;
        internal int LastStarted;
        internal int MessageCount;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal async ValueTask RunAsync(ValueTask first, CancellationToken ct)
        {
            try
            {
                await first.ConfigureAwait(false);
                while (!ct.IsCancellationRequested)
                {
                    var index = Interlocked.Increment(ref LastStarted);
                    if (index >= MessageCount)
                        break;

                    await Dispatcher!.PublishAtAsync(index, Batch!, Outcomes!, Concurrency, ct, AbandonToken, alone: false)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                Interlocked.Exchange(ref LastStarted, MessageCount);
                throw;
            }
        }

        internal void Clear()
        {
            Dispatcher = null;
            Batch = null;
            Outcomes = null;
            Concurrency = null;
            AbandonToken = default;
        }
    }

    /// <summary>The publish deadline starts after this, so reading needs its own limit to keep the transaction's age finite.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<IOutboxReadBatch> ReadAsync(CancellationToken ct)
    {
        using var readLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readLifetime.CancelAfter(_options.BatchReadTimeout);
        try { return await store.ReadBatchAsync(_options.OutboxProcessorBatchSize, readLifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            return ThrowHelper.ThrowTimeoutException<IOutboxReadBatch>($"Reading an outbox batch took longer than {nameof(OutboxOptions.BatchReadTimeout)}.", ex);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask RetryInterruptedPublishAsync(int index, IReadOnlyList<OutboxStoredMessage> batch, PublishResult[] results,
        OutboxPublishConcurrency? publishConcurrency, CancellationToken publishToken, CancellationToken abandonToken)
    {
        var firstAttempt = true;
        try
        {
            await IsolatedPublishRetry.ExecuteAsync(async token =>
            {
                // The first publish already ran in the parallel pass. Only the retry sends again.
                if (firstAttempt)
                {
                    firstAttempt = false;
                    return PublishState.Interrupted;
                }

                await PublishAtAsync(index, batch, results, publishConcurrency, token, abandonToken, alone: true)
                    .ConfigureAwait(false);
                return results[index].State;
            }, publishToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == publishToken && publishToken.IsCancellationRequested)
        {
            // Save completed publishes even if Polly cancels before the isolated retry starts.
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishAtAsync(int index, IReadOnlyList<OutboxStoredMessage> batch, PublishResult[] results,
        OutboxPublishConcurrency? publishConcurrency, CancellationToken publishToken, CancellationToken abandonToken, bool alone)
    {
        if (publishToken.IsCancellationRequested) return;
        try
        {
            var message = batch[index];
            if (publishConcurrency is not null)
                await publishConcurrency.PublishAsync(publisher, message, alone, publishToken).ConfigureAwait(false);
            else if (alone)
                await publisher.PublishIsolatedAsync(message, publishToken).ConfigureAwait(false);
            else
                await publisher.PublishAsync(message, publishToken).ConfigureAwait(false);

            results[index] = new PublishResult(PublishState.Published, null);
        }
        catch (OutboxPublishDeferredException) { }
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
