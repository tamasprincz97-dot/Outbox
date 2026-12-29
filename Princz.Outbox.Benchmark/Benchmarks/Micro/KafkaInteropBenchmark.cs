using BenchmarkDotNet.Attributes;
using Princz.Outbox.Transport.Kafka;

namespace Princz.Outbox.Benchmark.Micro;

internal static class KafkaInteropInput
{
    internal static readonly OutboxHeaderWireFormat Format = new()
    {
        Destination = "outbox-orders",
        Headers =
        [
            new("MessageId", OutboxWireValue.MessageId),
            new("CorrelationId", OutboxWireValue.CorrelationId),
            new("MT-Activity-Id", OutboxWireValue.TraceParent),
        ],
    };
    internal static readonly OutboxStoredMessage Message = new(
        Guid.Parse("019abff0-0000-7000-8000-000000000001"), 1, "{}"u8.ToArray(), 0, OutboxContentFormat.Json,
        OutboxContentEncoding.None, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray(),
        Guid.Parse("019abff0-0000-7000-8000-000000000002"));
    internal static byte[] TypeName => OutboxWireText.TypeNameUtf8(1);
    internal static byte[] ContentType => OutboxWireText.ContentTypeUtf8(null, null, OutboxContentFormat.Json);
}

/// <summary>Warm Confluent record setup with and without the MassTransit rider headers.</summary>
public class I04_ConfluentWireFormat : MicroBenchmark
{
    private readonly KafkaMessageScratch _scratch = new();
    private readonly KafkaWireFormat _wire = new(KafkaInteropInput.Format);

    [Benchmark(Baseline = true)]
    public Confluent.Kafka.Headers Control() => _scratch.Fill(KafkaInteropInput.Message, false,
        KafkaInteropInput.TypeName, KafkaInteropInput.ContentType, null).Headers;

    [Benchmark]
    public Confluent.Kafka.Headers MassTransit() => _scratch.Fill(KafkaInteropInput.Message, false,
        KafkaInteropInput.TypeName, KafkaInteropInput.ContentType, null, _wire).Headers;
}
