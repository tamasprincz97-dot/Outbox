using BenchmarkDotNet.Attributes;
using Princz.Outbox.Transport.RabbitMqAmqp10;

namespace Princz.Outbox.Benchmark.Outbox;

/// <summary>
/// What one message of the AMQP 1.0 publisher costs before it reaches the socket, split into the part this library owns
/// (<see cref="Build"/>: the message object of a stored row) and the part the client adds inside its publish call
/// (<see cref="BuildAndEncode"/>). The client's connection has no buffer manager, so <c>SenderLink.Send</c> encodes with
/// <c>Message.Encode(reservedBytes)</c>, which starts at 128 bytes and doubles as it writes; the public
/// <c>Message.Encode()</c> used here is that same path with no reserved bytes (AMQPNetLite 2.5.4, <c>src/Message.cs</c>).
/// It explains the publishers lane's lead of about 4 KB plus the payload per message, or shows that it is elsewhere.
/// </summary>
[MemoryDiagnoser]
public class Amqp10MessageBenchmark
{
    private OutboxStoredMessage _message;

    [Params(512, 65536)]
    public int PayloadBytes { get; set; }

    [Params(RabbitMqAmqp10IdFormat.Text, RabbitMqAmqp10IdFormat.Uuid)]
    public RabbitMqAmqp10IdFormat IdFormat { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var slab = new byte[PayloadBytes + 128];
        Random.Shared.NextBytes(slab);
        // A slice of a larger array, as the batch's slab hands it over; with a trace, as a row enqueued under an Activity.
        var traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray();
        _message = new OutboxStoredMessage(OutboxMessageIds.New(), 9102, slab.AsMemory(64, PayloadBytes), 0,
            OutboxContentFormat.Json, OutboxContentEncoding.None, traceParent, CorrelationId: Guid.NewGuid());
    }

    [Benchmark(Baseline = true)]
    public object Build() => Create();

    [Benchmark]
    public int BuildAndEncode() => ((RabbitMQ.AMQP.Client.Impl.AmqpMessage)Create()).NativeMessage.Encode().Length;

    private RabbitMQ.AMQP.Client.IMessage Create() => Amqp10Messages.Create(_message, "application/json", null,
        RabbitMqAmqp10OutboxPublisher.TypeName(_message.TypeId), IdFormat, deliverAtUnixMilliseconds: null);
}
