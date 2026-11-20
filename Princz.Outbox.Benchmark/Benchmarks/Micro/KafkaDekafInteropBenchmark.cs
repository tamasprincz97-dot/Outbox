using BenchmarkDotNet.Attributes;
using Princz.Outbox.Transport.KafkaDekaf;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>Warm Dekaf record setup with and without the MassTransit rider headers.</summary>
public class I05_DekafWireFormat : MicroBenchmark
{
    private KafkaDekafRecordHeaders _headers = new();
    private readonly KafkaDekafWireFormat _wire = new(KafkaInteropInput.Format);

    [Benchmark(Baseline = true)]
    public Dekaf.Serialization.Headers Control() => _headers.Fill(KafkaInteropInput.Message, false,
        KafkaInteropInput.TypeName, KafkaInteropInput.ContentType, null, out _);

    [Benchmark]
    public Dekaf.Serialization.Headers MassTransit() => _headers.Fill(KafkaInteropInput.Message, false,
        KafkaInteropInput.TypeName, KafkaInteropInput.ContentType, null, out _, _wire);
}
