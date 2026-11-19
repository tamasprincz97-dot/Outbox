using System.Buffers;
using System.Text;
using BenchmarkDotNet.Attributes;
using Princz.Outbox.Transport.RabbitMq;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// I01, interop step 3: the MassTransit envelope a formatted AMQP 0.9.1 send builds per message, against handing on the stored
/// bytes as a plain send does. Both arms rent and return a pooled buffer of their length, as the publisher does.
/// </summary>
public class I01_MassTransitEnvelopeWrite : MicroBenchmark
{
    private readonly MassTransitEnvelope _envelope = new(["urn:message:Shop.Contracts:OrderPlaced", "urn:message:Shop.Contracts:IOrderEvent"]);
    private OutboxStoredMessage[] _messages = null!;

    [Params(256, 4096)]
    public int Bytes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var ids = Ids(Rows);
        var json = Encoding.UTF8.GetBytes("{\"orderId\":\"8d2b5f8e-0000-0000-0000-000000000001\",\"pad\":\"" + new string('x', Math.Max(0, Bytes - 60)) + "\"}");
        _messages = [.. ids.Select((id, i) => new OutboxStoredMessage(id, 1, json, 0, OutboxContentFormat.Json, OutboxContentEncoding.None,
            CorrelationId: i % 2 == 0 ? id : null))];
    }

    [Benchmark(Baseline = true)]
    public int Control()
    {
        var total = 0;
        foreach (var message in _messages)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(message.Content.Length);
            message.Content.Span.CopyTo(buffer);
            total += buffer[0];
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return total;
    }

    [Benchmark]
    public int Envelope()
    {
        var total = 0;
        foreach (var message in _messages)
        {
            var length = _envelope.GetLength(message);
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            _envelope.Write(message, buffer.AsSpan(0, length));
            total += buffer[0];
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return total;
    }
}

/// <summary>
/// I02, interop step 3: the per-message property setup of an AMQP 0.9.1 send (the confirm waiter's <c>Arm</c>) without a
/// format, against a Wolverine-native format, which adds its type name, content type and a <c>parent-id</c> header.
/// The envelope's own cost is I01.
/// </summary>
public class I02_FormattedPublishSetup : MicroBenchmark
{
    // Arm touches neither the channel nor the pool; the waiter is never released here.
    private readonly RabbitMqConfirmedChannel.ConfirmWaiter _waiter = new(null!);
    private readonly RabbitMqWireFormat _wolverine = new(new OutboxAmqpWireFormat
    {
        Exchange = "", RoutingKey = "shipments", TypeName = "Shop.Contracts.ShipmentRequested", ContentType = OutboxContentTypes.Json,
        Headers = [new OutboxWireHeader("parent-id", OutboxWireValue.TraceParent)],
    });
    private OutboxStoredMessage[] _messages = null!;

    [GlobalSetup]
    public void Setup()
    {
        var trace = Encoding.UTF8.GetBytes("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        _messages = [.. Ids(Rows).Select(id => new OutboxStoredMessage(id, 1, new byte[64], 0, OutboxContentFormat.Json,
            OutboxContentEncoding.None, trace))];
    }

    [Benchmark(Baseline = true)]
    public int Control()
    {
        ulong sequence = 0;
        foreach (var message in _messages)
            _waiter.Arm(++sequence, message, OutboxContentTypes.Json, null, OutboxWireText.TypeName(1), null);
        return (int)sequence;
    }

    [Benchmark]
    public int WolverineNative()
    {
        ulong sequence = 0;
        foreach (var message in _messages)
            _waiter.Arm(++sequence, message, _wolverine.ContentType!, null, _wolverine.TypeName!, _wolverine);
        return (int)sequence;
    }
}
