using MassTransit;

namespace Princz.Outbox.Transport.MassTransit;

/// <summary>
/// A MassTransit batch consumer that deduplicates a whole <see cref="Batch{T}"/> in one database transaction: a wrapper
/// over <see cref="InboxProcessor.ProcessBatchAsync{TState}"/>, keyed on each message's
/// <see cref="IOutboxEvent.OutboxMessageId"/> and <see cref="ConsumerId"/>. One statement claims every marker and one commit
/// covers the batch, instead of one transaction per message as with <see cref="InboxConsumer{T}"/>. Configure the batch size
/// and time limit on the endpoint as for any MassTransit batch consumer, with a prefetch count of at least the batch size.
/// </summary>
/// <remarks>
/// The batch is atomic: when <see cref="ConsumeMessages"/> throws, every marker and write of the batch rolls back and
/// MassTransit redelivers the batch. A message that always fails then fails its whole batch each time, so handle such a
/// message inside <see cref="ConsumeMessages"/> or let the endpoint's retry and error queue take the batch. Catching an SQL
/// error there is not enough, because PostgreSQL has aborted the batch's transaction: set a savepoint before the statement and
/// roll back to it, or the batch fails.
/// </remarks>
public abstract class InboxBatchConsumer<T>(IInboxRepository inboxRepository) : IConsumer<Batch<T>> where T : class, IOutboxEvent
{
    private readonly IInboxRepository _inboxRepository = inboxRepository ?? throw new ArgumentNullException(nameof(inboxRepository));

    /// <summary>
    /// Runs <see cref="InboxProcessor.ProcessBatchAsync{TState}"/> for the batch. The task completes when every message is
    /// committed or a duplicate, so MassTransit acknowledges the batch.
    /// </summary>
    public async Task Consume(ConsumeContext<Batch<T>> context)
    {
        var batch = context.Message;
        var messages = new T[batch.Length];
        var ids = new Guid[messages.Length];
        for (var i = 0; i < messages.Length; i++)
        {
            messages[i] = batch[i].Message;
            ids[i] = messages[i].OutboxMessageId;
        }

        await InboxProcessor.ProcessBatchAsync(_inboxRepository, ids, ConsumerId,
            static (state, session, ct) =>
            {
                var newIds = session.NewMessageIds;
                // The new ids come from the group, so as many as messages means no duplicate and no repeat: hand it over as is.
                if (newIds.Count == state.Messages.Length)
                    return new ValueTask(state.Consumer.ConsumeMessages(state.Messages, session, ct));

                // Keep the first delivery for each claimed id, with fresh state for every attempt.
                var remaining = new HashSet<Guid>(newIds);
                var fresh = new List<T>(newIds.Count);
                foreach (var message in state.Messages)
                {
                    if (remaining.Remove(message.OutboxMessageId))
                        fresh.Add(message);
                }

                return new ValueTask(state.Consumer.ConsumeMessages(fresh, session, ct));
            }, (Consumer: this, Messages: messages), context.CancellationToken);
    }

    /// <summary>
    /// Handles the batch's new messages, in delivery order, while their dedup markers are uncommitted. Duplicates are left
    /// out. Use the session's context or transaction for atomic database business writes. The consumer commits on success.
    /// </summary>
    protected abstract Task ConsumeMessages(IReadOnlyList<T> messages, IInboxBatchProcessingSession session, CancellationToken ct);

    /// <summary>The dedup key's consumer half; see <see cref="InboxConsumer{T}.ConsumerId"/>. Override it with a fixed value to keep the id across a rename.</summary>
    protected virtual int ConsumerId => InboxConsumerId.Of(GetType());
}
