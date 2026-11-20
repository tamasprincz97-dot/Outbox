using System.Text;
using Confluent.Kafka;

namespace Princz.Outbox.Transport.Kafka;

internal sealed class KafkaWireFormat(OutboxHeaderWireFormat format)
{
    internal TopicPartition? Topic { get; } = format.Destination is { } topic ? new(topic, Partition.Any) : null;
    internal byte[]? TypeName { get; } = format.TypeName is { } name ? Encoding.UTF8.GetBytes(name) : null;
    internal WireHeader[] Headers { get; } = [.. format.Headers.Select(static h => new WireHeader(h.Name, h.Value,
        h.Constant is { } text ? Encoding.UTF8.GetBytes(text) : null))];

    internal OutboxPublishResult Missing(string error) => OutboxPublishResult.Failed(error, format.RetryMissingDestinationAfter);

    internal readonly record struct WireHeader(string Name, OutboxWireValue Value, byte[]? Constant);
}
