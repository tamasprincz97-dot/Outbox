using MassTransit;

namespace Princz.Outbox.Transport.MassTransit;

/// <summary>Which id keys a message type in the inbox: the id in the body, or MassTransit's original message id.</summary>
internal static class InboxMessage<T> where T : class
{
    /// <summary>A constant for the JIT per message type, so a message with <see cref="IOutboxEvent"/> pays nothing for the check.</summary>
    internal static readonly bool IsOutboxEvent = typeof(IOutboxEvent).IsAssignableFrom(typeof(T));
}

/// <summary>The key and the sent time of an ordinary message: one without <see cref="IOutboxEvent"/>.</summary>
internal static class InboxMessage
{
    /// <summary>
    /// MassTransit's original message id: the header <c>MT-OriginalMessageId</c>, else the message id. A scheduled redelivery
    /// gets a new message id and carries the first one in the header; a delayed redelivery and a message moved back from the
    /// error queue keep the message id. So every delivery of a message has the same key.
    /// </summary>
    /// <exception cref="InboxMessageIdMissingException">The message has neither, or it is a scheduled redelivery
    /// (<c>MT-Redelivery-Count</c> and <c>MT-Scheduling-TokenId</c>) without <c>MT-OriginalMessageId</c>: its message id was
    /// made by the redelivery, so it is no key that stays the same for its deliveries.</exception>
    internal static Guid Key(ConsumeContext context)
    {
        var headers = context.Headers;
        if (context.GetOriginalMessageId() is { } id
            && (headers.TryGetHeader(MessageHeaders.OriginalMessageId, out _)
                || !headers.TryGetHeader(MessageHeaders.RedeliveryCount, out _)
                || !headers.TryGetHeader(MessageHeaders.SchedulingTokenId, out _)))
            return id;
        throw new InboxMessageIdMissingException();
    }

    /// <summary>
    /// MassTransit's sent time, or null when it has none. For raw JSON MassTransit reads it from the message id, so only a
    /// NewId gives a real time there.
    /// </summary>
    internal static DateTimeOffset? SentTime(ConsumeContext context) => context.SentTime is { } sent
        ? new DateTimeOffset(sent.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(sent, DateTimeKind.Utc) : sent)
        : null;
}
