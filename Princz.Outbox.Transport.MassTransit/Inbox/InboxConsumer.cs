using MassTransit;
using Microsoft.Extensions.Logging;

namespace Princz.Outbox.Transport.MassTransit;

/// <summary>
/// A MassTransit consumer that deduplicates through the repository's database transaction alone: a wrapper over
/// <c>InboxProcessor.ProcessAsync</c>, keyed on the message's id and <see cref="ConsumerId"/>. A consumer on another
/// transport calls the processor directly.
/// </summary>
/// <remarks>
/// <para>
/// The key's message half: for a message with <see cref="IOutboxEvent"/>, its <see cref="IOutboxEvent.OutboxMessageId"/>, as
/// before. For any other message, MassTransit's original message id: the header <c>MT-OriginalMessageId</c>, else the message
/// id. A scheduled redelivery gets a new message id and carries the first one in that header, and a delayed redelivery and a
/// message moved back from the error queue keep their id, so each of them is a duplicate once the first delivery committed. A
/// message with neither fails with
/// <see cref="InboxMessageIdMissingException"/> (an <see cref="ArgumentException"/>) before any database work. An endpoint with
/// <c>UseScheduledRedelivery</c>, or <c>UseDelayedRedelivery</c> with <c>ReplaceMessageId</c>, must ignore that exception
/// (<c>r.Ignore&lt;InboxMessageIdMissingException&gt;()</c>): otherwise the redelivery gives the message a new id that the inbox
/// cannot tell from a real one, and the effect runs. The age metric of an ordinary message comes from MassTransit's sent
/// time; for raw JSON, MassTransit reads that time from the message id.
/// </para>
/// </remarks>
public abstract class InboxConsumer<T>(IInboxRepository inboxRepository, ILogger<InboxConsumer<T>> logger) : IConsumer<T> where T : class
{
    // Checked here, so a consumer built without them fails when it is built, not on its first message.
    private readonly IInboxRepository _inboxRepository = inboxRepository ?? throw new ArgumentNullException(nameof(inboxRepository));
    private readonly ILogger<InboxConsumer<T>> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private int? _consumerId;

    // The first consumer type of this message type and its id. MassTransit builds a consumer per delivery, so the default
    // ConsumerId runs per message: a reference compare here instead of a dictionary lookup (N28: 1.4 vs 4.2 ns). Set once,
    // never replaced, so a second consumer type of the same message allocates nothing and falls through to the dictionary.
    private static FirstConsumer? _first;

    /// <summary>
    /// Runs <c>InboxProcessor.ProcessAsync</c> for the delivery with this consumer's logger. The task completes for a duplicate
    /// too, so MassTransit acknowledges it; an unset <see cref="IOutboxEvent.OutboxMessageId"/> or a missing message id fails it
    /// with <see cref="ArgumentException"/> (for the id, <see cref="InboxMessageIdMissingException"/>) before any database work.
    /// </summary>
    public async Task Consume(ConsumeContext<T> context)
    {
        using var consumed = InboxMessage.Flow(context);
        var message = context.Message;
        if (InboxMessage<T>.IsOutboxEvent)
        {
            await InboxProcessor.ProcessAsync(_inboxRepository, ((IOutboxEvent)message).OutboxMessageId, _consumerId ??= ConsumerId,
                Handler, (Consumer: this, Message: message), _logger, context.CancellationToken);
        }
        else
        {
            await InboxProcessor.ProcessAsync(_inboxRepository, InboxMessage.Key(context), InboxMessage.SentTime(context),
                _consumerId ??= ConsumerId, Handler, (Consumer: this, Message: message), _logger, context.CancellationToken);
        }
    }

    private static readonly Func<(InboxConsumer<T> Consumer, T Message), IInboxProcessingSession, CancellationToken, ValueTask> Handler =
        static (state, session, ct) => new ValueTask(state.Consumer.ConsumeMessage(state.Message, session, ct));

    /// <summary>
    /// Handles a delivery while its dedup marker is uncommitted. Use the session's context
    /// or transaction for atomic database business writes. The consumer commits on success.
    /// </summary>
    protected abstract Task ConsumeMessage(T message, IInboxProcessingSession session, CancellationToken ct);

    /// <summary>
    /// The dedup key's consumer half: <see cref="InboxConsumerId.Of(Type)"/> of the consumer's type, a stable 32-bit FNV-1a
    /// hash of its full type name, so renaming or moving the class changes it and re-admits messages still inside the inbox
    /// retention window. A generic consumer's type arguments count by namespace and name only, so an assembly version bump
    /// keeps the id.
    /// </summary>
    /// <remarks>
    /// Two consumers of the same message whose names hash alike would share markers, so one would skip what the other
    /// processed. The odds are about n^2 / 2^33 for n consumers. Call <see cref="InboxConsumerId.Name"/> at startup, or override
    /// this with a fixed value, to resolve a collision or to keep the id across a rename. The value is read once per consumer instance.
    /// </remarks>
    protected virtual int ConsumerId
    {
        get
        {
            var type = GetType();
            var first = Volatile.Read(ref _first);
            if (first is not null && ReferenceEquals(first.Type, type)) return first.Id;
            var id = InboxConsumerId.Of(type, _logger);
            if (first is null) Interlocked.CompareExchange(ref _first, new FirstConsumer(type, id), null);
            return id;
        }
    }

    private sealed record FirstConsumer(Type Type, int Id);
}
