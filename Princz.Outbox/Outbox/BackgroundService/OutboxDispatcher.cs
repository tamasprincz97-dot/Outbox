using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Princz.Outbox.Outbox.Options;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Telemetry;

namespace Princz.Outbox.Outbox.BackgroundService;

public readonly record struct OutboxDispatchResult(int Acquired, int Published, int Acknowledged, int Retried, int LostClaims);

/// <summary>Dispatches pooled batches without holding a database transaction or connection across broker I/O.</summary>
public sealed class OutboxDispatcher(
    IOutboxStore store,
    IOutboxPublisher publisher,
    IOptions<OutboxOptions> options,
    ILogger<OutboxDispatcher> logger)
{
    private readonly OutboxOptions _options = options.Value;
    private readonly record struct PublishResult(bool Success, string? Error);

    /// <summary>Await the returned value exactly once. Each acquisition receives a unique fencing token.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<OutboxDispatchResult> DispatchAsync(string instanceId, CancellationToken ct = default)
    {
        var token = $"{instanceId}/{Guid.NewGuid():N}";
        var claimStarted = Stopwatch.GetTimestamp();
        using var batch = await store.ClaimAsync(_options.OutboxProcessorBatchSize, token, _options.LeaseDuration, ct).ConfigureAwait(false);
        if (batch.Count == 0) return default;
        OutboxInstrumentation.MessagesClaimed.Add(batch.Count);
        // A slow result transfer may consume the database lease before publication begins.
        // Fast claims keep the one-roundtrip path; an aged claim must prove ownership first.
        if (Stopwatch.GetElapsedTime(claimStarted).Ticks >= _options.LeaseDuration.Ticks / 3)
        {
            var owned = await store.RenewAsync(token, _options.LeaseDuration, ct).ConfigureAwait(false);
            if (owned != batch.Count)
            {
                OutboxInstrumentation.ClaimsLost.Add(batch.Count - owned);
                throw new InvalidOperationException("Outbox lease expired or was reclaimed before publication.");
            }
        }
        var outcomes = ArrayPool<PublishResult>.Shared.Rent(batch.Count);
        var successes = ArrayPool<Guid>.Shared.Rent(batch.Count);
        var failures = ArrayPool<OutboxRetry>.Shared.Rent(batch.Count);
        try
        {
            using var publishLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            publishLifetime.CancelAfter(_options.PublishBatchTimeout);
            using var renewalLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var renewal = RenewWhilePublishingAsync(token, batch.Count, publishLifetime, renewalLifetime.Token);
            var started = Stopwatch.GetTimestamp();
            try
            {
                await Parallel.ForAsync(0, batch.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = _options.OutboxProcessorMaxParalleism, CancellationToken = ct },
                    (index, _) => PublishAtAsync(index, batch, outcomes, publishLifetime.Token, ct)).ConfigureAwait(false);
            }
            finally
            {
                await renewalLifetime.CancelAsync().ConfigureAwait(false);
                try { await renewal.ConfigureAwait(false); }
                catch (OperationCanceledException) when (renewalLifetime.IsCancellationRequested) { }
                OutboxInstrumentation.OutboxPublishDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            var successful = 0;
            var failed = 0;
            for (var i = 0; i < batch.Count; i++)
            {
                if (outcomes[i].Success) successes[successful++] = batch[i].Id;
                else failures[failed++] = new OutboxRetry(batch[i].Id, batch[i].RetryCount, outcomes[i].Error!);
            }
            OutboxInstrumentation.MessagesPublished.Add(successful);
            var acknowledged = 0;
            var retried = 0;
            Exception? acknowledgementError = null;
            try
            {
                if (successful > 0)
                    acknowledged = await store.CompleteAsync(successes.AsMemory(0, successful), token, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { acknowledgementError = ex; }
            try
            {
                if (failed > 0)
                    retried = await store.RetryAsync(failures.AsMemory(0, failed), token, _options.RetryIntervals, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (acknowledgementError is not null) throw new AggregateException(acknowledgementError, ex);
                throw;
            }
            if (acknowledgementError is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(acknowledgementError).Throw();
            var lost = successful - acknowledged + failed - retried;
            OutboxInstrumentation.ClaimsLost.Add(lost);
            OutboxInstrumentation.MessagesRetried.Add(retried);
            return new OutboxDispatchResult(batch.Count, successful, acknowledged, retried, lost);
        }
        finally
        {
            ArrayPool<PublishResult>.Shared.Return(outcomes, clearArray: true);
            ArrayPool<Guid>.Shared.Return(successes);
            ArrayPool<OutboxRetry>.Shared.Return(failures, clearArray: true);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask PublishAtAsync(int index, OutboxMessageBatch batch, PublishResult[] results,
        CancellationToken publishToken, CancellationToken hostToken)
    {
        try
        {
            await publisher.PublishAsync(batch[index], publishToken).ConfigureAwait(false);
            results[index] = new PublishResult(true, null);
        }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to publish outbox message {MessageId}", batch[index].Id);
            results[index] = new PublishResult(false, ex.ToString());
        }
    }

    private async Task RenewWhilePublishingAsync(string token, int expected, CancellationTokenSource publishLifetime, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(10).Ticks, _options.LeaseDuration.Ticks / 3)));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var owned = await store.RenewAsync(token, _options.LeaseDuration, ct).ConfigureAwait(false);
                if (owned != expected) throw new InvalidOperationException("Outbox lease ownership was lost while publishing.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                await publishLifetime.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}
