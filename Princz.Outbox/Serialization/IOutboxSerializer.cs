using System.Buffers;

namespace Princz.Outbox.Serialization
{
    public interface IOutboxSerializer
    {
        /// <summary>Identifies the stored representation when publishing it directly to a broker.</summary>
        /// <remarks>A serializer that reads legacy representations can inspect the bytes to identify each row.</remarks>
        string GetContentType(ReadOnlySpan<byte> data) => "application/octet-stream";

        byte[] Serialize<T>(T outboxMessagePayload);
        void Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter);

        /// <summary>Serialize a message whose concrete type is known only at runtime.</summary>
        byte[] Serialize(object message, Type type);

        object? Deserialize(ReadOnlySpan<byte> data, Type type);

        /// <summary>Allows serializers that accept memory to avoid copying stored payloads.</summary>
        object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type) => Deserialize(data.Span, type);
    }
}

