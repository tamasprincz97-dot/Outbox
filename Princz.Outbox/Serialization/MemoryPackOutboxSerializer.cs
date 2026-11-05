using MemoryPack;
using System.Buffers;

namespace Princz.Outbox.Serialization
{
    public sealed class MemoryPackOutboxSerializer : IOutboxSerializer
    {
        public const string ContentType = "application/x-memorypack";
        public string GetContentType(ReadOnlySpan<byte> data) => ContentType;

        public object? Deserialize(ReadOnlySpan<byte> data, Type type)
        {
            return MemoryPackSerializer.Deserialize(type, data);
        }

        public byte[] Serialize<T>(T outboxMessagePayload)
        {
            return MemoryPackSerializer.Serialize(outboxMessagePayload);
        }

        public void Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
        {
            MemoryPackSerializer.Serialize(bufferWriter, outboxMessagePayload);
        }

        public byte[] Serialize(object message, Type type)
        {
            return MemoryPackSerializer.Serialize(type, message);
        }
    }
}
