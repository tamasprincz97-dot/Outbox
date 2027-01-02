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

    /// <summary>
    /// The correlation id on the wire, instead of the one the message carries (<see cref="IOutboxCorrelated"/>); null keeps that.
    /// Any id except the empty one.
    /// </summary>
    public Guid? CorrelationId { get; init; }

    /// <summary>
    /// Headers for the consumer, which every transport sends beside its own: <c>Headers = new Dictionary&lt;string, object&gt;
    /// { ["tenant"] = "north", ["attempt"] = 1L }</c>. The call copies them; null sends none.
    /// </summary>
    /// <remarks>
    /// <para>A value is a <see cref="string"/>, <see cref="long"/>, <see cref="double"/>, <see cref="bool"/>, <see cref="Guid"/> or
    /// <see cref="DateTimeOffset"/>; the last two travel as text. The call throws <see cref="ArgumentException"/> for any other type
    /// (an <see cref="int"/> too), null, NaN, infinity, and text with U+0000 or half of a surrogate pair. It also throws for more
    /// than 32 KiB of headers together.</para>
    /// <para>A name has 1 to 255 bytes in UTF-8 and no control character. Names that differ only in case are one header, and the
    /// last value counts. Refused are the names of the library, the frameworks and the broker: those that start with <c>MT-</c> or
    /// <c>Nats-</c>, the names of ids, types, addresses and content, and CC and BCC. NATS sends no name with a space, a colon or a letter
    /// outside ASCII, and such a message fails there.</para>
    /// <para>Every dispatcher of the database must know metadata of version 2 before the first message with headers is written.
    /// An older one leaves such a row waiting.</para>
    /// </remarks>
    public IEnumerable<KeyValuePair<string, object>>? Headers { get; init; }

    /// <summary>
    /// The one queue that gets the message, instead of the subscribers of its type; null sends it to them. Only a name that was given to
    /// <c>OutboxQueues.Add</c>, or to <c>SendsTo</c> of the messaging library; the call throws <see cref="ArgumentException"/> for any other.
    /// </summary>
    /// <remarks>
    /// <para>The RabbitMQ publishers over AMQP 0.9.1 send to a queue. A dispatcher with another publisher leaves the message waiting, and so
    /// does one that does not know the name.</para>
    /// <para>Every dispatcher of the database must know metadata of version 3 before the first such message is written. An older one
    /// leaves the row waiting.</para>
    /// </remarks>
    public string? Queue { get; init; }

    // The last options of a call that gave only a queue. Nothing can change them, so a thread uses them again.
    [ThreadStatic] private static OutboxPublishOptions? t_toQueue;

    /// <summary><paramref name="options"/> with <paramref name="queue"/>.</summary>
    /// <exception cref="ArgumentException">The options name another queue.</exception>
    internal static OutboxPublishOptions To(string queue, OutboxPublishOptions? options)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (options is null) return t_toQueue is { } last && last.Queue == queue ? last : t_toQueue = new() { Queue = queue };
        if (options.Queue == queue) return options;
        if (options.Queue is { } other) throw new ArgumentException($"The message goes to the queue '{queue}', but its options name '{other}'.", nameof(options));
        // Every property above.
        return new() { EventId = options.EventId, MessageId = options.MessageId, CorrelationId = options.CorrelationId, Headers = options.Headers, Queue = queue };
    }
}
