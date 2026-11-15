using System.Diagnostics;
using System.Runtime.CompilerServices;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Transport.MassTransit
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
                await _inboxRepository.ExecuteProcessingAsync(
                    static (state, token) => state.Consumer.ProcessAsync(state.Message, state.MessageId, state.ConsumerId, token),
                    (Consumer: this, context.Message, MessageId: messageId, ConsumerId: consumerId), ct);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask ProcessAsync(T message, Guid messageId, int consumerId, CancellationToken ct)
        {
            await using var session = await _inboxRepository.BeginProcessingAsync(messageId, consumerId, ct);
            if (session is null)
            {
                OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
                OutboxLogger.LogInboxDuplicateMessage(_logger, messageId);
                return;
            }

            var handlerStarted = Stopwatch.GetTimestamp();
            try
            {
                // Session disposal rolls back the marker and enlisted writes after a failed handler.
                await ConsumeMessage(message, session, ct);
                await session.CommitAsync(ct);
            }
            finally
            {
                OutboxInstrumentation.InboxHandlerDuration.Record(Stopwatch.GetElapsedTime(handlerStarted).TotalMilliseconds);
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
