using BenchmarkDotNet.Attributes;
using NATS.Client.Core;
using Princz.Outbox.Transport.Nats;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>Warm JetStream header setup with and without the Wolverine headers.</summary>
public class I06_NatsWireFormat : MicroBenchmark
{
    private readonly NatsHeaders _headers = new();
    private readonly NatsWireFormat _wire = new(new OutboxHeaderWireFormat
    {
        TypeName = "Shop.Contracts.OrderPlaced",
        Headers =
        [
            new("message-type", OutboxWireValue.Constant, "Shop.Contracts.OrderPlaced"),
            new("id", OutboxWireValue.MessageId),
            new("parent-id", OutboxWireValue.TraceParent),
        ],
    });
    private OutboxStoredMessage _message;

    [GlobalSetup]
    public void Setup()
    {
        var ids = Ids(2);
        _message = new OutboxStoredMessage(ids[0], 1, "{}"u8.ToArray(), 0, OutboxContentFormat.Json,
            OutboxContentEncoding.None, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray(), ids[1]);
    }

    [Benchmark(Baseline = true)]
    public NatsHeaders Control() => Fill(null);

    [Benchmark]
    public NatsHeaders WolverineNative() => Fill(_wire);

    private NatsHeaders Fill(NatsWireFormat? wire)
    {
        _headers.Clear();
        NatsOutboxPublisher.FillHeaders(_headers, _message, OutboxContentTypes.Json, wire);
        return _headers;
    }
}
