using Amqp.Types;

namespace Princz.Outbox.Transport.RabbitMqAmqp10;

/// <summary>The constants used to build every AMQP 1.0 message of a formatted type.</summary>
internal sealed class Amqp10WireFormat(OutboxAmqpWireFormat format)
{
    internal (string Exchange, string Key)? Address { get; } = format.Exchange is { } exchange
        ? (exchange, format.RoutingKey) : null;

    internal string? TypeName => format.TypeName;
    internal Symbol? ContentType { get; } = format.ContentType is { } contentType ? new Symbol(contentType) : null;
    internal OutboxWireHeader[] Headers => format.Headers;
    internal MassTransitEnvelope? Envelope => format.Envelope;

    internal OutboxPublishResult Missing(string error) => OutboxPublishResult.Failed(error, format.RetryMissingDestinationAfter);
}
