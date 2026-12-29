namespace Princz.Outbox;

/// <summary>
/// The message that a MassTransit inbox class handles now, as far as a message published meanwhile takes something over from it:
/// its conversation, its initiator and its headers. It flows with the async call, so every way to publish finds it, until it is
/// disposed at the end of the delivery.
/// </summary>
/// <param name="delivery">What <paramref name="read"/> reads.</param>
/// <param name="read">Reads the delivery, once, at the first publish: a handler that publishes nothing pays only for this object.</param>
internal sealed class OutboxConsumedMessage(object delivery, Func<object, OutboxConsumedMessage.Content> read) : IDisposable
{
    private static readonly AsyncLocal<OutboxConsumedMessage?> s_current = new();

    // Null when the delivery has ended. Work that a handler starts and does not await keeps this object, and could publish for
    // other business much later: it finds nothing then, and does not keep the delivery in memory.
    private object? _delivery = delivery;
    private volatile Content? _content;

    internal OutboxConsumedMessage(Content content) : this(content, static content => (Content)content) { }

    /// <summary>Set it in an async method: the value ends with that method.</summary>
    internal static void SetCurrent(OutboxConsumedMessage message) => s_current.Value = message;

    public void Dispose()
    {
        lock (this)
        {
            _delivery = null;
            _content = null;
        }
    }

    /// <summary>What a message that <paramref name="serializer"/> writes takes over; null outside a consumer, and for a serializer
    /// without MassTransit's native content.</summary>
    internal static Content? For(IOutboxSerializer serializer) =>
        serializer is SystemTextJsonOutboxSerializer { IsMassTransit: true } && s_current.Value is { } current ? current.Read() : null;

    private Content? Read()
    {
        if (_content is { } content) return content;
        // A handler may publish from several threads, and the headers that cannot be copied are counted once.
        lock (this) return _delivery is null ? null : _content ??= read(_delivery);
    }

    /// <param name="conversationId">The conversation id of the consumed message.</param>
    /// <param name="initiatorId">Its correlation id, else its request id.</param>
    /// <param name="headers">The headers of the message, not those of the transport.</param>
    internal sealed class Content(Guid? conversationId, Guid? initiatorId, IEnumerable<KeyValuePair<string, object>> headers)
    {
        // MassTransit gives no empty ids, but another framework's message can carry one.
        internal Guid? ConversationId { get; } = conversationId == Guid.Empty ? null : conversationId;
        internal Guid? InitiatorId { get; } = initiatorId == Guid.Empty ? null : initiatorId;
        /// <summary>What <see cref="OutboxHeaders.Copy"/> keeps. Shared by all messages of the handler, so nobody writes to it.</summary>
        internal SortedDictionary<string, object>? Headers { get; } = OutboxHeaders.Copy(headers);
    }
}
