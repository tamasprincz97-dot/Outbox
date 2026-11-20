namespace Princz.Outbox.Transport.Nats;

internal sealed class NatsWireFormat(OutboxHeaderWireFormat format)
{
    internal string? Subject => format.Destination;
    internal string? TypeName => format.TypeName;
    internal OutboxWireHeader[] Headers => format.Headers;

    internal OutboxPublishResult Missing(string error) => OutboxPublishResult.Failed(error, format.RetryMissingDestinationAfter);
}
