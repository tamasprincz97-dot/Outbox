using CommunityToolkit.Diagnostics;
using MemoryPack;
using System.Buffers;

namespace Princz.Outbox.Serialization.MemoryPack;

/// <summary>Plain MemoryPack: rows are stored as <see cref="OutboxContentFormat.MemoryPack"/> without an encoding.</summary>
public sealed class MemoryPackOutboxSerializer : IOutboxSerializer
{
    /// <summary>The content type of MemoryPack content (<see cref="OutboxContentTypes.MemoryPack"/>).</summary>
    public const string ContentType = OutboxContentTypes.MemoryPack;
    /// <inheritdoc />
    public OutboxContentFormat Format => OutboxContentFormat.MemoryPack;

    /// <inheritdoc />
    public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
    {
        if (format != OutboxContentFormat.MemoryPack || encoding != OutboxContentEncoding.None)
            ThrowHelper.ThrowInvalidDataException($"The MemoryPack serializer cannot read content stored as {format}/{encoding}.");
        return MemoryPackSerializer.Deserialize(type, data);
    }

    /// <inheritdoc />
    public OutboxSerializedContent Serialize<T>(T outboxMessagePayload)
    {
        return new(MemoryPackSerializer.Serialize(outboxMessagePayload), OutboxContentEncoding.None);
    }

    /// <inheritdoc />
    public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
    {
        MemoryPackSerializer.Serialize(bufferWriter, outboxMessagePayload);
        return OutboxContentEncoding.None;
    }

    /// <inheritdoc />
    public OutboxSerializedContent Serialize(object message, Type type)
    {
        return new(MemoryPackSerializer.Serialize(type, message), OutboxContentEncoding.None);
    }

    /// <inheritdoc />
    public OutboxContentEncoding Serialize(object message, Type type, IBufferWriter<byte> bufferWriter)
    {
        MemoryPackSerializer.Serialize(type, bufferWriter, message);
        return OutboxContentEncoding.None;
    }
}
