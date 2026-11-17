using BenchmarkDotNet.Attributes;
using Princz.Outbox.Transport.RabbitMqAmqp10;

namespace Princz.Outbox.Benchmark.Outbox;

/// <summary>
/// What one message of the AMQP 1.0 publisher costs before it reaches the socket, split into the part this library owns
/// (<see cref="Build"/>: the message object of a stored row) and the part the client adds inside its publish call
/// (<see cref="BuildAndEncode"/>). In a real send <c>SenderLink.SendInternal</c> encodes with
/// <c>Message.Encode(bufferManager, reservedBytes)</c>, which allocates one buffer of the estimated message size (the
/// client sets no buffer manager; AMQPNetLite 2.5.4, <c>src/Message.cs</c>). That overload is internal, so this benchmark
/// calls the public <c>Message.Encode()</c>, which starts at 128 bytes and grows as it writes: it overstates the client's
/// share by those growth steps, up to about a kilobyte for a small message, and comes close for a large one.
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

    private RabbitMQ.AMQP.Client.IMessage Create() => Amqp10Messages.Create(_message, fixedContentType: null, serializer: null,
        OutboxWireText.TypeName(_message.TypeId), IdFormat, deliverAtUnixMilliseconds: null);
}
