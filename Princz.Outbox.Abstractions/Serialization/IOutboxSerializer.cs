using System.Buffers;

namespace Princz.Outbox;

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

    /// <summary>
    /// Appends the content of a message whose concrete type is known only at runtime to <paramref name="bufferWriter"/> and
    /// returns the encoding applied to it. Writes the same bytes as <see cref="Serialize(object, Type)"/>.
    /// </summary>
    /// <remarks>The default copies the result of <see cref="Serialize(object, Type)"/>; the built-in serializers write
    /// straight into <paramref name="bufferWriter"/>.</remarks>
    OutboxContentEncoding Serialize(object message, Type type, IBufferWriter<byte> bufferWriter)
    {
        var (content, encoding) = Serialize(message, type);
        bufferWriter.Write(content);
        return encoding;
    }

    /// <summary>Reads content stored with <paramref name="format"/> and <paramref name="encoding"/>.</summary>
    /// <exception cref="InvalidDataException">This serializer cannot read that format or encoding.</exception>
    object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding);

    /// <summary>Allows serializers that accept memory to avoid copying stored payloads.</summary>
    object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
        Deserialize(data.Span, type, format, encoding);

    /// <summary>
    /// The content as it was before <paramref name="encoding"/> was applied, for the comparison of a message with a stored one
    /// (<see cref="IStandaloneOutbox"/>). False when this serializer cannot undo that encoding.
    /// </summary>
    /// <remarks>The default knows only <see cref="OutboxContentEncoding.None"/>. A serializer that compresses overrides it;
    /// without that, a stored message whose compressed bytes differ cannot be compared, and the call fails.</remarks>
    /// <exception cref="InvalidDataException">The content is corrupt, or needs a dictionary that is not registered.</exception>
    bool TryDecompress(ReadOnlyMemory<byte> data, OutboxContentEncoding encoding, out ReadOnlyMemory<byte> plain)
    {
        plain = data;
        return encoding == OutboxContentEncoding.None;
    }
}
