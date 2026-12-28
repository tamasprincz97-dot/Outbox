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
    /// <exception cref="ArgumentException">The message has neither, so no key that stays the same for its deliveries.</exception>
    internal static Guid Key(ConsumeContext context) =>
        context.GetOriginalMessageId() ?? throw new ArgumentException(
            "The message has no id: MassTransit's message id and the MT-OriginalMessageId header are both missing, so the inbox " +
            "cannot recognise its next delivery. Send it with a message id.", nameof(context));

    /// <summary>The transport's sent time, never a time read from the id, or null when the message carries none.</summary>
    internal static DateTimeOffset? SentTime(ConsumeContext context) => context.SentTime is { } sent
        ? new DateTimeOffset(sent.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(sent, DateTimeKind.Utc) : sent)
        : null;
}
