using BenchmarkDotNet.Attributes;
using Princz.Outbox.Transport.RabbitMqAmqp10;
using RabbitMQ.AMQP.Client;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>Compares plain and Wolverine-native AMQP 1.0 message construction over the same stored rows.</summary>
public class I03_Amqp10WireFormat : MicroBenchmark
{
    private readonly Amqp10WireFormat _format = new(new OutboxAmqpWireFormat
    {
        TypeName = "Shop.Contracts.OrderPlaced",
        ContentType = OutboxContentTypes.Json,
        Headers = [new("parent-id", OutboxWireValue.TraceParent)],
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
    public IMessage Control() => Amqp10Messages.Create(_message, null, null, OutboxWireText.TypeName(1), RabbitMqAmqp10IdFormat.Text, null);

    [Benchmark]
    public IMessage WolverineNative() => Amqp10Messages.Create(_message, null, null, OutboxWireText.TypeName(1),
        RabbitMqAmqp10IdFormat.Text, null, _format);
}
