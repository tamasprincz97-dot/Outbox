using System.Runtime.InteropServices;

namespace Princz.Outbox.Persistence.Npgsql;

[StructLayout(LayoutKind.Auto)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815:Override equals and operator equals on value types", Justification = "Never compared or used as a key.")]
public readonly struct OutboxContentMetadata(
    Guid messageId,
    int typeId,
    int offset,
    int size,
    OutboxContentEncoding encoding,
    OutboxContentFormat format,
    string? traceParent = null,
    Guid? correlationId = null)
{
    public readonly Guid MessageId = messageId;
    public readonly int TypeId = typeId;
    public readonly int Offset = offset;
    public readonly int Size = size;
    /// <summary>What the serializer applied to this message.</summary>
    public readonly OutboxContentEncoding Encoding = encoding;
    /// <summary>The format of the serializer that wrote this message; per message, because a type can have its own serializer.</summary>
    public readonly OutboxContentFormat Format = format;
    /// <summary>The enqueuing Activity's W3C traceparent; null when none was recorded.</summary>
    public readonly string? TraceParent = traceParent;
    /// <summary>The event's business correlation id (<see cref="IOutboxCorrelated"/>); null when it has none.</summary>
    public readonly Guid? CorrelationId = correlationId;
    /// <summary>The text of the <c>metadata</c> column (<see cref="OutboxMetadata"/>); null when the row needs none.</summary>
    internal string? Metadata { get; init; }
}
