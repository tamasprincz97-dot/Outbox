namespace Princz.Outbox;

/// <summary>Serializer that produced a row's content. Values are stored; never renumber. Every writer stores one (the column
/// has no default), so readers never inspect the bytes.</summary>
/// <remarks>Custom serializers may use values of 1000 and above; they then map their own content type in
/// <see cref="IOutboxSerializer.GetContentType"/>.</remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1008:Enums should have zero value", Justification = "Zero is no format: every stored row names one.")]
public enum OutboxContentFormat : short
{
    Json = 1,
    /// <summary>MessagePack without the library's native formatters, written with the resolver of the serializer's options:
    /// the standard one by default, the contractless one in the RabbitMQ default. A reader needs a matching resolver and
    /// schema.</summary>
    MessagePack = 2,
    MemoryPack = 3,
    Raw = 4,
    /// <summary>MessagePack with the native Guid, decimal and DateTime formatters: .NET-only, little-endian-only.</summary>
    MessagePackNative = 5,
}

/// <summary>Transformation applied on top of the format. Values are stored; never renumber.</summary>
/// <remarks>The dispatcher hands no publisher a row whose encoding has no name here, because a consumer would get the body
/// without a word about its encoding. A newer version wrote such a row, so it waits for one, without spending a retry, like a
/// row of an unknown type. Unlike <see cref="OutboxContentFormat"/>, there is no range for encodings of your own.</remarks>
public enum OutboxContentEncoding : short
{
    None = 0,
    MessagePackLz4BlockArray = 1,
    /// <summary>One zstd frame compressed with a trained dictionary; the frame header carries the dictionary id.</summary>
    ZstdDictionary = 2,
}

/// <summary>A serialized message and the encoding the serializer applied to it.</summary>
public readonly record struct OutboxSerializedContent(byte[] Content, OutboxContentEncoding Encoding);

/// <summary>The AMQP <c>content-type</c> and <c>content-encoding</c> of the stored formats and encodings.</summary>
public static class OutboxContentTypes
{
    public const string Json = "application/json";
    public const string MessagePack = "application/x-msgpack";
    public const string MemoryPack = "application/x-memorypack";
    public const string MessagePackNative = "application/x-msgpack-native";
    public const string OctetStream = "application/octet-stream";
    public const string MessagePackLz4BlockArrayEncoding = "x-msgpack-lz4blockarray";
    public const string ZstdDictionaryEncoding = "x-zstd-dictionary";

    /// <summary>Null for custom formats: their serializer maps those.</summary>
    public static string? ContentType(OutboxContentFormat format) => format switch
    {
        OutboxContentFormat.Json => Json,
        OutboxContentFormat.MessagePack => MessagePack,
        OutboxContentFormat.MemoryPack => MemoryPack,
        OutboxContentFormat.Raw => OctetStream,
        OutboxContentFormat.MessagePackNative => MessagePackNative,
        _ => null,
    };

    /// <summary>Null for <see cref="OutboxContentEncoding.None"/>: the body is the format itself.</summary>
    public static string? ContentEncoding(OutboxContentEncoding encoding) => encoding switch
    {
        OutboxContentEncoding.MessagePackLz4BlockArray => MessagePackLz4BlockArrayEncoding,
        OutboxContentEncoding.ZstdDictionary => ZstdDictionaryEncoding,
        _ => null,
    };

    /// <summary>For a consumer of the direct publisher: the stored format a <c>content-type</c> header names.</summary>
    /// <remarks><see cref="OctetStream"/> maps to <see cref="OutboxContentFormat.Raw"/>; custom formats are not mapped.</remarks>
    public static bool TryGetFormat(string? contentType, out OutboxContentFormat format)
    {
        format = contentType switch
        {
            Json => OutboxContentFormat.Json,
            MessagePack => OutboxContentFormat.MessagePack,
            MemoryPack => OutboxContentFormat.MemoryPack,
            OctetStream => OutboxContentFormat.Raw,
            MessagePackNative => OutboxContentFormat.MessagePackNative,
            _ => default,
        };
        return format != default;
    }

    /// <summary>For a consumer of the direct publisher: the stored encoding a <c>content-encoding</c> header names (none when absent).</summary>
    public static bool TryGetEncoding(string? contentEncoding, out OutboxContentEncoding encoding)
    {
        encoding = OutboxContentEncoding.None;
        switch (contentEncoding)
        {
            case null or "": return true;
            case MessagePackLz4BlockArrayEncoding: encoding = OutboxContentEncoding.MessagePackLz4BlockArray; return true;
            case ZstdDictionaryEncoding: encoding = OutboxContentEncoding.ZstdDictionary; return true;
            default: return false;
        }
    }
}
