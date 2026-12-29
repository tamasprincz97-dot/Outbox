namespace Princz.Outbox;

/// <summary>
/// The message that a MassTransit inbox class handles now, as far as a message published meanwhile takes something over from it:
/// its conversation, its initiator and its headers. It flows with the async call, so every way to publish finds it, until it is
/// disposed at the end of the delivery.
/// </summary>
/// <param name="conversationId">The conversation id of the consumed message.</param>
/// <param name="initiatorId">Its correlation id, else its request id.</param>
/// <param name="headers">The headers of the message, not those of the transport. Read once, at the first publish.</param>
internal sealed class OutboxConsumedMessage(Guid? conversationId, Guid? initiatorId, IEnumerable<KeyValuePair<string, object>> headers) : IDisposable
{
    private static readonly AsyncLocal<OutboxConsumedMessage?> s_current = new();

    // Work that a handler starts and does not await keeps the value, and could publish for other business much later.
    private volatile bool _ended;
    private readonly Lazy<SortedDictionary<string, object>?> _headers = new(() => OutboxHeaders.Copy(headers));

    /// <summary>Set it in an async method: the value ends with that method.</summary>
    internal static void SetCurrent(OutboxConsumedMessage message) => s_current.Value = message;

    public void Dispose() => _ended = true;

    /// <summary>The consumed message for a message that <paramref name="serializer"/> writes; null outside a consumer, and for a
    /// serializer without MassTransit's native content.</summary>
    internal static OutboxConsumedMessage? For(IOutboxSerializer serializer) =>
        serializer is SystemTextJsonOutboxSerializer { IsMassTransit: true } && s_current.Value is { _ended: false } current ? current : null;

    // MassTransit gives no empty ids, but another framework's message can carry one.
    internal Guid? ConversationId { get; } = conversationId == Guid.Empty ? null : conversationId;
    internal Guid? InitiatorId { get; } = initiatorId == Guid.Empty ? null : initiatorId;
    /// <summary>What <see cref="OutboxHeaders.Copy"/> keeps. Shared by all messages of the handler, so nobody writes to it.</summary>
    internal SortedDictionary<string, object>? Headers => _headers.Value;
}
