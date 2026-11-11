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
        private int? _consumerId;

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
            var consumerId = _consumerId ??= ConsumerId;

            using (OutboxLogger.BeginMessageScope(_logger, messageId))
            {
                // The marker remains uncommitted until the handler succeeds. PostgreSQL
                // serializes conflicting inserts; an unfinished delivery is never acked.
                await _inboxRepository.ExecuteProcessingAsync(async attemptCt =>
                {
                    await using var session = await _inboxRepository.BeginProcessingAsync(messageId, consumerId, attemptCt);
                    if (session is null)
                    {
                        OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                        OutboxLogger.LogInboxDuplicateMessage(_logger, messageId);
                        return;
                    }

                    var handlerSw = Stopwatch.GetTimestamp();
                    try
                    {
                        // On failure, session disposal rolls back the marker and enlisted business writes.
                        // A crash has the same database outcome when the connection closes. MassTransit logs the fault.
                        await ConsumeMessage(context.Message, session, attemptCt);
                        await session.CommitAsync(attemptCt);
                    }
                    finally
                    {
                        OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(handlerSw).TotalMilliseconds);
                    }
                }, ct);
            }
        }

        /// <summary>
        /// Handles a delivery while its dedup marker is uncommitted. Use the session's context
        /// or transaction for atomic database business writes. The consumer commits on success.
        /// </summary>
        protected abstract Task ConsumeMessage(T message, IInboxProcessingSession session, CancellationToken ct);

        /// <summary>
        /// The dedup key's consumer half: a stable 32-bit FNV-1a hash of the consumer's full type name, so renaming or
        /// moving the class changes it and re-admits messages still inside the inbox retention window. A generic consumer's
        /// type arguments count by namespace and name only, so an assembly version bump keeps the id.
        /// </summary>
        /// <remarks>
        /// Two consumers of the same message whose names hash alike would share markers, so one would skip what the other
        /// processed. The odds are about n^2 / 2^33 for n consumers. Override this with a fixed value to resolve a
        /// collision or to keep the id across a rename. The value is read once per consumer instance.
        /// </remarks>
        protected virtual int ConsumerId => InboxConsumerId.Of(GetType());
    }
}
