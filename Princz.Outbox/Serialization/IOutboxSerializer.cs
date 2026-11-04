using System.Buffers;

namespace Princz.Outbox.Serialization
{
    public interface IOutboxSerializer
    {
        byte[] Serialize<T>(T outboxMessagePayload);
        void Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter);

        /// <summary>Serialize a message whose concrete type is known only at runtime.</summary>
        byte[] Serialize(object message, Type type);

        object? Deserialize(ReadOnlySpan<byte> data, Type type);

        /// <summary>Allows serializers that accept memory to avoid copying stored payloads.</summary>
        object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type) => Deserialize(data.Span, type);
    }
}

