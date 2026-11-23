using BenchmarkDotNet.Attributes;
using Princz.Outbox.Transport.Kafka;
using Princz.Outbox.Transport.KafkaDekaf;

namespace Princz.Outbox.Benchmark.Outbox;

/// <summary>
/// What each Kafka publisher does to a stored row before its client takes it. The Confluent publisher fills its
/// per-thread message and copies the payload into an array of the exact length, because Confluent.Kafka sends whole
/// arrays (<see cref="ConfluentFill"/>); the Dekaf publisher writes the headers and hands the payload over as it is,
/// because the client takes a <see cref="ReadOnlyMemory{T}"/> (<see cref="DekafFill"/>). Each client then copies the
/// record into its own buffer, which is not measured here: the publishers lane and E17 measure the whole send.
/// The Confluent side keeps its last payload array and one earlier array of 16 KiB or less, so every row here is its
/// best case; N24_KafkaPayloadReuse measures streams of different lengths.
/// </summary>
[MemoryDiagnoser]
public class KafkaClientMessageBenchmark
{
    // Not readonly: the headers are a mutable value, and a readonly field would fill a copy.
    private KafkaDekafRecordHeaders _dekafHeaders = new();
    private OutboxStoredMessage _message;
    private byte[] _type = [];
    private byte[] _contentType = [];

    [Params(512, 8192, 65536)]
    public int PayloadBytes { get; set; }

    /// <summary>Whether the row carries a traceparent and a correlation id, which add two headers.</summary>
    [Params(false, true)]
    public bool Traced { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var slab = new byte[PayloadBytes + 128];
        Random.Shared.NextBytes(slab);
        // A slice of a larger array, as the batch's slab hands it over.
        _message = new OutboxStoredMessage(OutboxMessageIds.New(), 9102, slab.AsMemory(64, PayloadBytes), 0, OutboxContentFormat.Json,
            OutboxContentEncoding.None, Traced ? "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray() : default,
            CorrelationId: Traced ? Guid.NewGuid() : null);
        _type = OutboxWireText.TypeNameUtf8(_message.TypeId);
        _contentType = OutboxWireText.Utf8(OutboxContentTypes.Json);
    }

    [Benchmark(Baseline = true)]
    public object ConfluentFill() => KafkaMessageScratch.Current.Fill(_message, keyByCorrelationId: false, _type, _contentType, contentEncoding: null);

    [Benchmark]
    public object DekafFill() => _dekafHeaders.Fill(_message, keyByCorrelationId: false, _type, _contentType, contentEncoding: null, out _);
}
