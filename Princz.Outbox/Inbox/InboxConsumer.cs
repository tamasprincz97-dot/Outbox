using System.Diagnostics;
using Princz.Outbox.Inbox.Repository;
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
            var messageIdString = context.Message.OutboxMessageId.ToString();
            var consumerTypeName = GetConsumerTypeName();

            using (LogContext.PushProperty(OutboxConstants.OutboxMessageIdName, context.Message.OutboxMessageId))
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
                        bool redisHit = false;
                        {
                            var sw = Stopwatch.GetTimestamp();
                            redisHit = await inboxService.IsMessageAlreadyProcessed(consumerTypeName, messageIdString, ct).ConfigureAwait(false);
                            OutboxInstrumentation.InboxRedisCheckDuration.Record(Stopwatch.GetElapsedTime(sw).TotalMilliseconds);
                        }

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
                    var processed = false;
                    await inboxRepository.ExecuteProcessingAsync(async attemptCt =>
                    {
                        processed = false;
                        await using var session = await inboxRepository.BeginProcessingAsync(messageIdString, consumerTypeName, attemptCt).ConfigureAwait(false);
                        if (session is null)
                        {
                            OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                            OutboxLogger.LogInboxDuplicateMessage(logger, messageIdString);
                            return;
                        }

                        var handlerSw = Stopwatch.GetTimestamp();
                        try
                        {
                            await ConsumeMessage(context.Message, session, attemptCt).ConfigureAwait(false);
                            await session.CommitAsync(attemptCt).ConfigureAwait(false);
                            OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(handlerSw).TotalMilliseconds);
                            processed = true;
                        }
                        catch (Exception ex)
                        {
                            var demistifiedException = ex.Demystify();
                            logger.LogError(demistifiedException, "Unexpected error while consuming message");
                            OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(handlerSw).TotalMilliseconds);

                            // Session disposal rolls back the marker and enlisted business writes.
                            // A crash has the same database outcome when the connection closes.
                            throw;
                        }
                    }, ct).ConfigureAwait(false);
                    if (!processed) return;

                    // Best-effort Redis cache update; failure is non-fatal since the DB dedup
                    // record was already committed. Only completed work enters the cache.
                    try
                    {
                        var markSw = Stopwatch.GetTimestamp();
                        await inboxService.MarkMessageAsProcessed(consumerTypeName, messageIdString, ct).ConfigureAwait(false);
                        OutboxInstrumentation.InboxRedisMarkDuration.Record(Stopwatch.GetElapsedTime(markSw).TotalMilliseconds);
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

        /// <summary>Compatibility handler. Override this or the session-aware overload.</summary>
        protected virtual Task ConsumeMessage(T message)
            => throw new NotImplementedException("Override a ConsumeMessage overload to handle inbox deliveries.");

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
