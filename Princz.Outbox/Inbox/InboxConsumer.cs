using System.Diagnostics;
using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Telemetry;
using Princz.Outbox.Utils;
using MassTransit;
using Microsoft.Extensions.Logging;
using RedLockNet;

namespace Princz.Outbox.Inbox
{
    public abstract class InboxConsumer<T> : IConsumer<T> where T : class, IOutboxEvent
    {
        private readonly IInboxService _inboxService;
        private readonly IInboxRepository _inboxRepository;
        private readonly ILogger<InboxConsumer<T>> _logger;

        /// <summary>Deduplicates through the repository's database transaction alone.</summary>
        protected InboxConsumer(IInboxRepository inboxRepository, ILogger<InboxConsumer<T>> logger)
            : this(DatabaseOnlyInboxService.Instance, inboxRepository, logger, unused: false) { }

        /// <summary>Also consults the optional Redis cache and advisory lock, when they are registered.</summary>
        [Obsolete("The Redis inbox layer adds no guarantee over the database transaction and is removed in 2.0. Use the constructor without IInboxService.")]
        public InboxConsumer(IInboxService inboxService, IInboxRepository inboxRepository, ILogger<InboxConsumer<T>> logger)
            : this(inboxService, inboxRepository, logger, unused: false) { }

        private InboxConsumer(IInboxService inboxService, IInboxRepository inboxRepository, ILogger<InboxConsumer<T>> logger, bool unused)
        {
            _inboxService = inboxService;
            _inboxRepository = inboxRepository;
            _logger = logger;
        }

        public async Task Consume(ConsumeContext<T> context)
        {
            var ct = context.CancellationToken;
            // A producer outside this library may leave the id unset; deduplicating on it would drop every later message.
            var messageIdString = OutboxEventId.Of(context.Message).ToString();
            var consumerTypeName = GetConsumerTypeName();

            using (OutboxLogger.BeginMessageScope(_logger, context.Message.OutboxMessageId))
            {
                // Advisory Redis lock — reduces concurrent processing on multiple instances.
                // The lock is best-effort: if Redis is unavailable or the lock times out we proceed
                // without it and rely on the durable processing transaction for correctness.
                IRedLock? messageLock = null;
                try
                {
                    // Keyed like the dedup marker, so different consumers of one message do not wait for each other.
                    messageLock = await _inboxService.LockMessageForProcessing(consumerTypeName + ":" + messageIdString);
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
                    OutboxLogger.LogInboxRedisLockUnavailable(_logger, messageIdString, ex);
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
                            redisHit = await _inboxService.IsMessageAlreadyProcessed(consumerTypeName, messageIdString, ct);
                            OutboxInstrumentation.InboxRedisCheckDuration.Record(Stopwatch.GetElapsedTime(sw).TotalMilliseconds);
                        }

                        if (redisHit)
                        {
                            OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                            OutboxLogger.LogInboxDuplicateMessage(_logger, messageIdString);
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
                    await _inboxRepository.ExecuteProcessingAsync(async attemptCt =>
                    {
                        processed = false;
                        await using var session = await _inboxRepository.BeginProcessingAsync(messageIdString, consumerTypeName, attemptCt);
                        if (session is null)
                        {
                            OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                            OutboxLogger.LogInboxDuplicateMessage(_logger, messageIdString);
                            return;
                        }

                        var handlerSw = Stopwatch.GetTimestamp();
                        try
                        {
                            await ConsumeMessage(context.Message, session, attemptCt);
                            await session.CommitAsync(attemptCt);
                            OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(handlerSw).TotalMilliseconds);
                            processed = true;
                        }
                        catch (Exception ex)
                        {
                            var demistifiedException = ex.Demystify();
                            OutboxLogger.LogConsumeFailed(_logger, demistifiedException);
                            OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(handlerSw).TotalMilliseconds);

                            // Session disposal rolls back the marker and enlisted business writes.
                            // A crash has the same database outcome when the connection closes.
                            throw;
                        }
                    }, ct);
                    if (!processed) return;

                    // Best-effort Redis cache update; failure is non-fatal since the DB dedup
                    // record was already committed. Only completed work enters the cache.
                    try
                    {
                        var markSw = Stopwatch.GetTimestamp();
                        await _inboxService.MarkMessageAsProcessed(consumerTypeName, messageIdString, ct);
                        OutboxInstrumentation.InboxRedisMarkDuration.Record(Stopwatch.GetElapsedTime(markSw).TotalMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        OutboxLogger.LogMarkAsProcessedFailed(_logger, messageIdString, ex);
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
