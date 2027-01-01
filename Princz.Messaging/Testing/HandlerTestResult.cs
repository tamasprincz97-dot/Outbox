using System.Text;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging.Testing;

/// <summary>What a handler recorded, in its order. These are copies: nothing that runs later changes them.</summary>
public sealed class HandlerTestResult
{
    private HandlerTestResult(IReadOnlyList<RecordedStatement> statements, IReadOnlyList<RecordedEvent> events, IReadOnlyList<ScheduledEvent> scheduled,
        IReadOnlyList<Guid> cancelled) => (Statements, Events, Scheduled, Cancelled) = (statements, events, scheduled, cancelled);

    /// <summary>The statements of <see cref="MessageContext.Execute"/> and <see cref="MessageContext.ExecuteOne"/>.</summary>
    public IReadOnlyList<RecordedStatement> Statements { get; }

    /// <summary>The messages of <see cref="MessageContext.Publish"/> and <see cref="MessageContext.Send"/>.</summary>
    public IReadOnlyList<RecordedEvent> Events { get; }

    /// <summary>The messages of <see cref="MessageContext.Schedule"/>, also those that the handler cancelled again.</summary>
    public IReadOnlyList<ScheduledEvent> Scheduled { get; }

    /// <summary>The ids of <see cref="MessageContext.CancelScheduled"/>.</summary>
    public IReadOnlyList<Guid> Cancelled { get; }

    internal static HandlerTestResult Copy(NpgsqlRecordedBatch batch, RecordedSqlPool pool, IOutboxSerializer serializer)
    {
        var (commands, events, scheduled, cancelled) = batch.Snapshot();
        // By the batch and not by the pool, which also holds what the batch refused.
        return new([.. commands.Select(command => CopyOf(pool.Used.First(used => ReferenceEquals(used.Command, command))))],
            [.. events.Select(row => new RecordedEvent(serializer, row))],
            [.. scheduled.Select(one => new ScheduledEvent(one.DueAt, new(serializer, one.Row)))], cancelled);
    }

    private static RecordedStatement CopyOf(RecordedSqlPool.Pooled recorded) => new(recorded.Sql,
        // Each is an NpgsqlParameter<T>.
        [.. recorded.Command.Parameters.Select(static parameter => new RecordedParameter(parameter.GetType().GenericTypeArguments[0], CopyOf(parameter.Value)))],
        recorded.One);

    private static object? CopyOf(object? value) => value switch
    {
        Array array => array.Clone(),
        ReadOnlyMemory<byte> memory => new ReadOnlyMemory<byte>(memory.ToArray()),
        Memory<byte> memory => new Memory<byte>(memory.ToArray()),
        not null when value.GetType() is { IsConstructedGenericType: true } type && type.GetGenericTypeDefinition() == typeof(List<>) => Activator.CreateInstance(type, value),
        _ => value,
    };
}

/// <summary>One recorded statement.</summary>
/// <param name="Sql">The text, with <c>$1</c>, <c>$2</c> and so on for the values.</param>
/// <param name="Parameters">The values, in the order of their numbers.</param>
/// <param name="ExactlyOne">Whether it must change exactly one row (<see cref="MessageContext.ExecuteOne"/>).</param>
public sealed record RecordedStatement(string Sql, IReadOnlyList<RecordedParameter> Parameters, bool ExactlyOne);

/// <summary>One value of a statement.</summary>
/// <param name="Type">The type that the handler gave it, which chooses the PostgreSQL type, also when the value is null.</param>
/// <param name="Value">The value. Arrays, lists and memory of bytes are copied; any other object is the handler's own.</param>
public readonly record struct RecordedParameter(Type Type, object? Value);

/// <summary>One scheduled message.</summary>
/// <param name="DueAt">The earliest time at which it is sent, in UTC.</param>
/// <param name="Event">The message.</param>
public sealed record ScheduledEvent(DateTimeOffset DueAt, RecordedEvent Event);

/// <summary>One recorded event.</summary>
public sealed class RecordedEvent
{
    private readonly IOutboxSerializer _serializer;
    private readonly NpgsqlArrayWriteBuffer.Row _row;

    internal RecordedEvent(IOutboxSerializer serializer, NpgsqlArrayWriteBuffer.Row row)
    {
        (_serializer, _row) = (serializer, row);
        _ = MessageTypeHelper.TryGetTypeFromId(row.TypeId, out var type);
        // ! An event of a type without an id is refused.
        Type = type!;
        OutboxMetadata.ReadAll(Encoding.UTF8.GetBytes(row.Metadata ?? ""), out var metadata);
        MessageId = metadata.MessageId ?? row.Id;
        Queue = metadata.Queue.IsEmpty ? null : Encoding.UTF8.GetString(metadata.Queue);
        Headers = new Dictionary<string, object>(OutboxMetadata.ReadHeaders(metadata.Headers), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The id that <see cref="MessageContext.Publish"/> or <see cref="MessageContext.Schedule"/> returned.</summary>
    public Guid Id => _row.Id;

    /// <summary>The id on the wire: <see cref="OutboxPublishOptions.MessageId"/>, or else <see cref="Id"/>.</summary>
    public Guid MessageId { get; }

    /// <summary>The queue that gets it, or null when the subscribers of its type get it.</summary>
    public string? Queue { get; }

    /// <summary>The correlation id on the wire, or null.</summary>
    public Guid? CorrelationId => _row.CorrelationId;

    /// <summary>The class of the message.</summary>
    public Type Type { get; }

    /// <summary>The name of its <see cref="MessageAttribute"/>, or null without one; for a <see cref="Faulted{T}"/>, that of <c>T</c> with <c>.faulted</c>.</summary>
    public string? Name => MessagingNames.TryOf(Type);

    /// <summary>The serialized message.</summary>
    public ReadOnlyMemory<byte> Content => _row.Content;

    /// <summary>The headers of the call, as they are stored: an id or a time is a text.</summary>
    public IReadOnlyDictionary<string, object> Headers { get; }

    /// <summary>Reads <see cref="Content"/> back, as a consumer with the same serializer would.</summary>
    /// <exception cref="InvalidCastException">The event is of another <see cref="Type"/>.</exception>
    // ! The content is never the JSON null, because a message is not null.
    public T Read<T>() where T : notnull => (T)_serializer.Deserialize(_row.Content, Type, _row.Format, _row.Encoding)!;
}
