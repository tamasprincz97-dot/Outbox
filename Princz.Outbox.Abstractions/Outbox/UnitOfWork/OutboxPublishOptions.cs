namespace Princz.Outbox;

/// <summary>
/// What one publishing call sets beside the message: <c>outbox.For(db).Stage(message, options: new() { MessageId = id })</c>.
/// </summary>
public sealed class OutboxPublishOptions
{
    /// <summary>
    /// The id of the event in the outbox, for a caller that made it before a first attempt; null makes a new one. It is time
    /// ordered and unique. A message with <see cref="IOutboxEvent"/> keeps its own id, and only that one is accepted here.
    /// </summary>
    public Guid? EventId { get; init; }

    /// <summary>
    /// An id from outside that goes on the wire as the message id instead of the event id, for a consumer that must see it; null
    /// sends the event id. Any id except the empty one: it need not be time ordered, and nothing checks that it is unique. Not
    /// for a message with <see cref="IOutboxEvent"/>, whose id is the message id.
    /// </summary>
    /// <remarks>
    /// Order, partitions, age and replay keep using the event id, which is also what the call returns. Consumers use this id as
    /// their inbox key, so two messages with the same one are one message to them. Every dispatcher of the database must read the
    /// <c>metadata</c> column before the first message with such an id is written.
    /// </remarks>
    public Guid? MessageId { get; init; }
}
