using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Princz.Outbox.Transport.RabbitMq;

/// <summary>
/// One type's wire format, resolved once for this publisher: the strings it sends, cached, and its constant headers already
/// encoded as UTF-8. Read by every send of the type, so nothing here changes after construction.
/// </summary>
internal sealed class RabbitMqWireFormat
{
    internal readonly record struct Header(string Name, OutboxWireValue Value, byte[]? Constant);

    public RabbitMqWireFormat(OutboxAmqpWireFormat format)
    {
        ExchangeName = format.Exchange;
        Exchange = format.Exchange is null ? null : new CachedString(format.Exchange);
        RoutingKey = new CachedString(format.RoutingKey);
        TypeName = format.TypeName;
        ContentType = format.ContentType;
        Envelope = format.Envelope;
        RetryAfter = format.RetryMissingDestinationAfter;
        Headers = Array.ConvertAll(format.Headers, static h =>
            new Header(h.Name, h.Value, h.Value == OutboxWireValue.Constant ? Encoding.UTF8.GetBytes(h.Constant!) : null));
    }

    /// <summary>Null: the publisher's own exchange and routing key. Non-null (also <c>""</c>, a queue through the default
    /// exchange) marks the destination as one a wire format chose.</summary>
    public string? ExchangeName { get; }
    public CachedString? Exchange { get; }
    public CachedString RoutingKey { get; }
    public string? TypeName { get; }
    public string? ContentType { get; }
    public MassTransitEnvelope? Envelope { get; }
    public TimeSpan? RetryAfter { get; }
    public Header[] Headers { get; }

    /// <summary>A missing destination of this format: charged and retried, after the format's own delay when it has one.</summary>
    public OutboxPublishResult Missing(string error) => OutboxPublishResult.Failed(error, RetryAfter);
}

/// <summary>
/// A <c>404</c> closed a channel while a message sent to a wire format's exchange was in flight on it. The close names no
/// message, so only the one message in flight owns it (<see cref="OwnMessage"/>); with others in flight each of them is
/// republished alone, which tells them apart.
/// </summary>
internal sealed class RabbitMqFormatDestinationException(ShutdownEventArgs reason, bool ownMessage)
    : Exception($"The broker closed the channel: {reason.ReplyCode} {reason.ReplyText}")
{
    public ShutdownEventArgs Reason { get; } = reason;
    public bool OwnMessage { get; } = ownMessage;
}
