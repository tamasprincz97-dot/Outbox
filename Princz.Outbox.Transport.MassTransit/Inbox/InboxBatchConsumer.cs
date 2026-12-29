using MassTransit;

namespace Princz.Outbox.Transport.MassTransit;

/// <summary>
/// A MassTransit batch consumer that deduplicates a whole <see cref="Batch{T}"/> in one database transaction: a wrapper
/// over <c>InboxProcessor.ProcessBatchAsync</c>, keyed on each message's id and <see cref="ConsumerId"/>. One statement claims every marker and one commit
/// covers the batch, instead of one transaction per message as with <see cref="InboxConsumer{T}"/>. Configure the batch size
/// and time limit on the endpoint as for any MassTransit batch consumer, with a prefetch count of at least the batch size.
/// </summary>
/// <remarks>
/// <para>
/// The key's message half: for a message with <see cref="IOutboxEvent"/>, its <see cref="IOutboxEvent.OutboxMessageId"/>, as
/// before. For any other message, MassTransit's original message id: the header <c>MT-OriginalMessageId</c>, else the message
/// id. A scheduled redelivery gets a new message id and carries the first one in that header, and a delayed redelivery and a
/// message moved back from the error queue keep their id, so each of them is a duplicate once the first delivery committed. A
/// message with neither fails the whole batch with
/// <see cref="InboxMessageIdMissingException"/> (an <see cref="ArgumentException"/>) before any database work. An endpoint with
/// <c>UseScheduledRedelivery</c>, or <c>UseDelayedRedelivery</c> with <c>ReplaceMessageId</c>, must ignore that exception
/// (<c>r.Ignore&lt;InboxMessageIdMissingException&gt;()</c>): otherwise the redelivery gives the message a new id that the inbox
/// cannot tell from a real one, and the effect runs. The age metric of an ordinary message comes from MassTransit's sent
/// time; for raw JSON, MassTransit reads that time from the message id.
/// </para>
/// <para>
/// The batch is atomic: when <see cref="ConsumeMessages"/> throws, every marker and write of the batch rolls back and
/// MassTransit redelivers the batch. A message that always fails then fails its whole batch each time, so handle such a
/// message inside <see cref="ConsumeMessages"/> or let the endpoint's retry and error queue take the batch. Catching an SQL
/// error there is not enough, because PostgreSQL has aborted the batch's transaction: set a savepoint before the statement and
/// roll back to it, or the batch fails.
/// </para>
/// </remarks>
public abstract class InboxBatchConsumer<T>(IInboxRepository inboxRepository) : IConsumer<Batch<T>> where T : class
{
    private readonly IInboxRepository _inboxRepository = inboxRepository ?? throw new ArgumentNullException(nameof(inboxRepository));

    /// <summary>
    /// Runs <c>InboxProcessor.ProcessBatchAsync</c> for the batch. The task completes when every message is
    /// committed or a duplicate, so MassTransit acknowledges the batch.
    /// </summary>
    public async Task Consume(ConsumeContext<Batch<T>> context)
    {
        // No InboxMessage.Flow: the context of a batch has the conversation and the headers of one of its messages, perhaps of a duplicate.
        var batch = context.Message;
        var messages = new T[batch.Length];
        var ids = new Guid[messages.Length];
        var sentTimes = InboxMessage<T>.IsOutboxEvent ? null : new DateTimeOffset?[messages.Length];
        for (var i = 0; i < messages.Length; i++)
        {
            messages[i] = batch[i].Message;
            if (sentTimes is null)
            {
                ids[i] = ((IOutboxEvent)messages[i]).OutboxMessageId;
            }
            else
            {
                ids[i] = InboxMessage.Key(batch[i]);
                sentTimes[i] = InboxMessage.SentTime(batch[i]);
            }
        }

        var state = (Consumer: this, Messages: messages, Ids: ids);
        await (sentTimes is null
            ? InboxProcessor.ProcessBatchAsync(_inboxRepository, ids, ConsumerId, Handler, state, context.CancellationToken)
            : InboxProcessor.ProcessBatchAsync(_inboxRepository, ids, sentTimes, ConsumerId, Handler, state, context.CancellationToken));
    }

    private static readonly Func<(InboxBatchConsumer<T> Consumer, T[] Messages, Guid[] Ids), IInboxBatchProcessingSession,
        CancellationToken, ValueTask> Handler = static (state, session, ct) =>
            {
                var newIds = session.NewMessageIds;
                // The new ids come from the group, so as many as messages means no duplicate and no repeat: hand it over as is.
                if (newIds.Count == state.Messages.Length)
                    return new ValueTask(state.Consumer.ConsumeMessages(state.Messages, session, ct));

                // Keep the first delivery for each claimed id, with fresh state for every attempt.
                var remaining = new HashSet<Guid>(newIds);
                var fresh = new List<T>(newIds.Count);
                for (var i = 0; i < state.Messages.Length; i++)
                {
                    if (remaining.Remove(state.Ids[i]))
                        fresh.Add(state.Messages[i]);
                }

                return new ValueTask(state.Consumer.ConsumeMessages(fresh, session, ct));
            };

    /// <summary>
    /// Handles the batch's new messages, in delivery order, while their dedup markers are uncommitted. Duplicates are left
    /// out. Use the session's context or transaction for atomic database business writes. The consumer commits on success.
    /// </summary>
    protected abstract Task ConsumeMessages(IReadOnlyList<T> messages, IInboxBatchProcessingSession session, CancellationToken ct);

    /// <summary>The dedup key's consumer half; see <see cref="InboxConsumer{T}.ConsumerId"/>. <see cref="InboxConsumerId.Name"/> keeps the id across a rename.</summary>
    protected virtual int ConsumerId => InboxConsumerId.Of(GetType());
}
