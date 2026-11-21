using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Inbox.Repository.Npgsql;
using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Telemetry;
using Princz.Outbox.Utils;
using MassTransit;
using Microsoft.Extensions.Logging;
using RedLockNet;
using LogContext = Serilog.Context.LogContext;

namespace Princz.Outbox.Inbox
{
    public abstract class InboxConsumer<T>(
        IInboxService inboxService,
        IInboxRepository inboxRepository,
        ILogger<InboxConsumer<T>> logger)
        : IConsumer<T> where T : class, IOutboxEvent
    {
        public async Task Consume(ConsumeContext<T> context)
        {
            var ct = context.CancellationToken;
            var message = context.Message;
            var messageId = message.OutboxMessageId;
            var messageIdString = messageId.ToString();
            var consumerTypeName = GetConsumerTypeName();

            using (LogContext.PushProperty(OutboxConstants.OutboxMessageIdName, messageId))
            {
                // Advisory Redis lock — reduces concurrent processing on multiple instances.
                // The lock is best-effort: if Redis is unavailable or the lock times out we proceed
                // without it and rely on the durable processing transaction for correctness.
                IRedLock? messageLock = null;
                try
                {
                    messageLock = await inboxService.LockMessageForProcessing(messageIdString).ConfigureAwait(false);
                    if (messageLock?.IsAcquired == false)
                    {
                        // Couldn't acquire — Redis may be unavailable or another instance holds it.
                        // Fall through; DB dedup will handle the duplicate case.
                        messageLock.Dispose();
                        messageLock = null;
                    }
                }
                catch (Exception ex)
                {
                    OutboxLogger.LogInboxRedisLockUnavailable(logger, messageIdString, ex);
                    messageLock?.Dispose();
                    messageLock = null;
                }

                try
                {
                    // Bug Fix 2 (fast-path): Redis check is optional; fall through if Redis is unavailable.
                    try
                    {
                        var started = StartTimer(OutboxInstrumentation.InboxRedisCheckDuration);
                        var redisHit = await inboxService.IsMessageAlreadyProcessed(consumerTypeName, messageIdString, ct).ConfigureAwait(false);
                        RecordElapsed(OutboxInstrumentation.InboxRedisCheckDuration, started);

                        if (redisHit)
                        {
                            OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                            OutboxLogger.LogInboxDuplicateMessage(logger, messageIdString);
                            return;
                        }
                    }
                    catch (Exception)
                    {
                        // Redis unavailable — fall through to durable DB dedup below.
                    }

                    // The marker remains uncommitted until the handler succeeds. PostgreSQL
                    // serializes conflicting inserts; an unfinished delivery is never acked.
                    var processed = inboxRepository is NpgsqlInboxRepository
                        ? await ProcessAttemptAsync(message, messageIdString, consumerTypeName, ct).ConfigureAwait(false)
                        : await ProcessWithStrategyAsync(message, messageIdString, consumerTypeName, ct).ConfigureAwait(false);
                    if (!processed) return;

                    // Best-effort Redis cache update; failure is non-fatal since the DB dedup
                    // record was already committed. Only completed work enters the cache.
                    try
                    {
                        var markSw = StartTimer(OutboxInstrumentation.InboxRedisMarkDuration);
                        await inboxService.MarkMessageAsProcessed(consumerTypeName, messageIdString, ct).ConfigureAwait(false);
                        RecordElapsed(OutboxInstrumentation.InboxRedisMarkDuration, markSw);
                    }
                    catch (Exception ex)
                    {
                        OutboxLogger.LogMarkAsProcessedFailed(logger, messageIdString, ex);
                    }
                }
                finally
                {
                    messageLock?.Dispose();
                }
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> ProcessWithStrategyAsync(T message, string messageId, string consumerType, CancellationToken ct)
        {
            var processed = false;
            await inboxRepository.ExecuteProcessingAsync(async attemptCt =>
            {
                processed = false;
                processed = await ProcessAttemptAsync(message, messageId, consumerType, attemptCt).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            return processed;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> ProcessAttemptAsync(T message, string messageId, string consumerType, CancellationToken ct)
        {
            await using var session = await inboxRepository.BeginProcessingAsync(messageId, consumerType, ct).ConfigureAwait(false);
            if (session is null)
            {
                OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                OutboxLogger.LogInboxDuplicateMessage(logger, messageId);
                return false;
            }

            var started = StartTimer(OutboxInstrumentation.InboxHandlerDuration);
            try
            {
                await ConsumeMessage(message, session, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                if (logger.IsEnabled(LogLevel.Error))
                    OutboxLogger.LogConsumeFailed(logger, ex.Demystify());
                throw;
            }
            finally
            {
                RecordElapsed(OutboxInstrumentation.InboxHandlerDuration, started);
            }
        }

        private static long StartTimer(Histogram<double> histogram) => histogram.Enabled ? Stopwatch.GetTimestamp() : 0;

        private static void RecordElapsed(Histogram<double> histogram, long started)
        {
            if (started != 0)
                histogram.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        /// <summary>Compatibility handler. Override this or the session-aware overload.</summary>
        protected virtual Task ConsumeMessage(T message)
            => OutboxThrowHelper.ThrowNotImplemented<Task>("Override a ConsumeMessage overload to handle inbox deliveries.");

        /// <summary>
        /// Handles a delivery while its dedup marker is uncommitted. Use the session's context
        /// or transaction for atomic database business writes. The consumer commits on success.
        /// </summary>
        protected virtual Task ConsumeMessage(T message, IInboxProcessingSession session, CancellationToken ct)
            => ConsumeMessage(message);

        private string GetConsumerTypeName()
        {
            var consumerType = GetType();
            return consumerType.FullName ?? consumerType.Name;
        }
    }
}
