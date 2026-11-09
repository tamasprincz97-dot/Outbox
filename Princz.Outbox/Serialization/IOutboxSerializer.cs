using System.Buffers;

namespace Princz.Outbox.Serialization
{
    /// <summary>
    /// Produces and reads a row's content. Every row stores the serializer's <see cref="Format"/> and the
    /// <see cref="OutboxContentEncoding"/> it applied, so readers and publishers never inspect the bytes.
    /// </summary>
    public interface IOutboxSerializer
    {
        /// <summary>Stored with every row this serializer writes. Constant for an instance.</summary>
        OutboxContentFormat Format { get; }

        /// <summary>The AMQP content type of a stored row, for publishing it directly to a broker.</summary>
        /// <remarks>Known formats map through <see cref="OutboxContentTypes"/>; a serializer with a custom format maps its own.</remarks>
        string GetContentType(OutboxContentFormat format) =>
            OutboxContentTypes.ContentType(format) ?? OutboxContentTypes.OctetStream;

        OutboxSerializedContent Serialize<T>(T outboxMessagePayload);

        /// <summary>Appends the content to <paramref name="bufferWriter"/> and returns the encoding applied to it.</summary>
        OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter);

        /// <summary>Serialize a message whose concrete type is known only at runtime.</summary>
        OutboxSerializedContent Serialize(object message, Type type);

        /// <summary>Reads content stored with <paramref name="format"/> and <paramref name="encoding"/>.</summary>
        /// <exception cref="InvalidDataException">This serializer cannot read that format or encoding.</exception>
        object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding);

        /// <summary>Allows serializers that accept memory to avoid copying stored payloads.</summary>
        object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
            Deserialize(data.Span, type, format, encoding);
    }
}
