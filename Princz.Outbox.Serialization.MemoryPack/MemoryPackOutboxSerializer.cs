using CommunityToolkit.Diagnostics;
using MemoryPack;
using System.Buffers;

namespace Princz.Outbox.Serialization.MemoryPack
{
    public sealed class MemoryPackOutboxSerializer : IOutboxSerializer
    {
        public const string ContentType = OutboxContentTypes.MemoryPack;
        public OutboxContentFormat Format => OutboxContentFormat.MemoryPack;


        public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
        {
            if (format != OutboxContentFormat.MemoryPack || encoding != OutboxContentEncoding.None)
                ThrowHelper.ThrowInvalidDataException($"The MemoryPack serializer cannot read content stored as {format}/{encoding}.");
            return MemoryPackSerializer.Deserialize(type, data);
        }

        public OutboxSerializedContent Serialize<T>(T outboxMessagePayload)
        {
            return new(MemoryPackSerializer.Serialize(outboxMessagePayload), OutboxContentEncoding.None);
        }

        public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
        {
            MemoryPackSerializer.Serialize(bufferWriter, outboxMessagePayload);
            return OutboxContentEncoding.None;
        }

        public OutboxSerializedContent Serialize(object message, Type type)
        {
            return new(MemoryPackSerializer.Serialize(type, message), OutboxContentEncoding.None);
        }

        public OutboxContentEncoding Serialize(object message, Type type, IBufferWriter<byte> bufferWriter)
        {
            MemoryPackSerializer.Serialize(type, bufferWriter, message);
            return OutboxContentEncoding.None;
        }
    }
}
