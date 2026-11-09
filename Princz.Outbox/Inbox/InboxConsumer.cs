using System.Diagnostics;
using Princz.Outbox.Inbox.Repository;
using Princz.Outbox.Logging;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Telemetry;
using Princz.Outbox.Utils;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Inbox
{
    public abstract class InboxConsumer<T> : IConsumer<T> where T : class, IOutboxEvent
    {
        private readonly IInboxRepository _inboxRepository;
        private readonly ILogger<InboxConsumer<T>> _logger;

        /// <summary>Deduplicates through the repository's database transaction alone.</summary>
        protected InboxConsumer(IInboxRepository inboxRepository, ILogger<InboxConsumer<T>> logger)
        {
            _inboxRepository = inboxRepository;
            _logger = logger;
        }

        public async Task Consume(ConsumeContext<T> context)
        {
            var ct = context.CancellationToken;
            // A producer outside this library may leave the id unset; deduplicating on it would drop every later message.
            var messageId = OutboxEventId.Of(context.Message);
            var messageIdString = messageId.ToString();
            var consumerTypeName = GetConsumerTypeName();

            using (OutboxLogger.BeginMessageScope(_logger, messageId))
            {
                // The marker remains uncommitted until the handler succeeds. PostgreSQL
                // serializes conflicting inserts; an unfinished delivery is never acked.
                await _inboxRepository.ExecuteProcessingAsync(async attemptCt =>
                {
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
