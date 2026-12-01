using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Benchmark.Micro;

/// <summary>
/// New idea 22: per-type serializers (interop design, section 9). Both arms run the Array writer's body for a unit of 100
/// messages, as <c>NpgsqlArrayOutboxUnitOfWork</c> does it: resolve the type's serializer, serialize into the payload buffer,
/// add the row with its format, then bind the insert (which scans the formats) and reset. Control has a plain JSON
/// serializer; the arm has an <see cref="OutboxSerializers"/> whose override is for another type, so every row still has
/// the default's format and the statement is the scalar one. The difference is what registering per-type serializers costs a
/// writer. Neither arm is the code before the change: both include the per-row format list and the scan.
/// </summary>
public class N22_PerTypeSerializerWrite : MicroBenchmark
{
    public sealed record Message(Guid OutboxMessageId, int Number, string Text) : IOutboxEvent;
    public sealed record Other(Guid OutboxMessageId) : IOutboxEvent;

    private const int Unit = 100;
    private static readonly SystemTextJsonOutboxSerializer Json = new(new JsonSerializerOptions());
    private readonly IOutboxSerializer _composite = new OutboxSerializers(Json, s => s.For<Other>(new SystemTextJsonOutboxSerializer(new JsonSerializerOptions())));
    private readonly NpgsqlArrayWriteBuffer _buffer = new(OutboxLayoutSql.Single);
    private Message[] _messages = null!;

    [GlobalSetup]
    public void Setup()
    {
        var ids = Ids(Unit);
        _messages = [.. ids.Select((id, i) => new Message(id, i, "order-" + i))];
    }

    [Benchmark(Baseline = true)]
    public int Control() => Write(Json);

    [Benchmark]
    public int Selector() => Write(_composite);

    private int Write(IOutboxSerializer registered)
    {
        var payload = _buffer.Payload;
        foreach (var message in _messages)
        {
            var serializer = registered.For(typeof(Message));
            var offset = payload.WrittenCount;
            var encoding = serializer.Serialize(message, payload);
            _buffer.Add(message.OutboxMessageId, 1, offset, payload.WrittenCount - offset, encoding, serializer.Format);
        }
        // ! Bind stores the connection and the transaction and never calls them; TryReset drops them again.
        var parameters = _buffer.Bind(null!, null!, payload.WrittenMemory, end: false).Parameters.Count;
        _buffer.TryReset();
        return parameters;
    }
}
