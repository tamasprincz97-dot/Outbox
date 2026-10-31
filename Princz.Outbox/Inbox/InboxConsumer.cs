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
                // without it and rely on the durable DB dedup (TryAddAsync) for correctness.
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

                    // Durable dedup: INSERT into inbox_messages — conflict means duplicate.
                    // Commits in its own transaction BEFORE the handler runs.
                    bool isNew = await inboxRepository.TryAddAsync(messageIdString, consumerTypeName, ct).ConfigureAwait(false);
                    if (!isNew)
                    {
                        OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                        OutboxLogger.LogInboxDuplicateMessage(logger, messageIdString);
                        return;
                    }

                    {
                        var handlerSw = Stopwatch.GetTimestamp();
                        try
                        {
                            await ConsumeMessage(context.Message).ConfigureAwait(false);
                            OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(handlerSw).TotalMilliseconds);
                        }
                        catch (Exception ex)
                        {
                            var demistifiedException = ex.Demystify();
                            logger.LogError(demistifiedException, "Unexpected error while consuming message");
                            OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(handlerSw).TotalMilliseconds);

                            // The durable dedup record was committed BEFORE the handler ran. The handler
                            // failed, so remove that record — otherwise MassTransit's redelivery would hit
                            // TryAddAsync == false and silently drop the message (at-most-once). Removing it
                            // lets redelivery reprocess (at-least-once). Best-effort with CancellationToken.None
                            // so it still runs during shutdown; a cleanup failure must not mask the handler error.
                            try
                            {
                                await inboxRepository.RemoveAsync(messageIdString, consumerTypeName, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception removeEx)
                            {
                                OutboxLogger.LogInboxDedupRemovalFailed(logger, messageIdString, removeEx);
                            }

                            throw;
                        }
                    }

                    // Best-effort Redis cache update; failure is non-fatal since the DB dedup
                    // record was already committed. The next delivery (if any) will be caught
                    // by TryAddAsync returning false.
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

        protected abstract Task ConsumeMessage(T message);

        private string GetConsumerTypeName()
        {
            var consumerType = GetType();
            return consumerType.FullName ?? consumerType.Name;
        }
    }
}
