namespace Princz.Outbox.Serialization
{
    /// <summary>Serializer that produced a row's content. Values are stored; never renumber. Every writer stores one (the column
    /// has no default), so readers never inspect the bytes.</summary>
    /// <remarks>Custom serializers may use values of 1000 and above; they then map their own content type in
    /// <see cref="IOutboxSerializer.GetContentType"/>.</remarks>
    public enum OutboxContentFormat : short { Json = 1, MessagePack = 2, MemoryPack = 3, Raw = 4 }

    /// <summary>Transformation applied on top of the format. Values are stored; never renumber.</summary>
    public enum OutboxContentEncoding : short { None = 0, MessagePackLz4BlockArray = 1 }

    /// <summary>A serialized message and the encoding the serializer applied to it.</summary>
    public readonly record struct OutboxSerializedContent(byte[] Content, OutboxContentEncoding Encoding);

    /// <summary>The AMQP <c>content-type</c> and <c>content-encoding</c> of the stored formats and encodings.</summary>
    public static class OutboxContentTypes
    {
        public const string Json = "application/json";
        public const string MessagePack = "application/x-msgpack";
        public const string MemoryPack = "application/x-memorypack";
        public const string OctetStream = "application/octet-stream";
        public const string MessagePackLz4BlockArrayEncoding = "x-msgpack-lz4blockarray";

        /// <summary>Null for custom formats: their serializer maps those.</summary>
        public static string? ContentType(OutboxContentFormat format) => format switch
        {
            OutboxContentFormat.Json => Json,
            OutboxContentFormat.MessagePack => MessagePack,
            OutboxContentFormat.MemoryPack => MemoryPack,
            OutboxContentFormat.Raw => OctetStream,
            _ => null,
        };

        /// <summary>Null for <see cref="OutboxContentEncoding.None"/>: the body is the format itself.</summary>
        public static string? ContentEncoding(OutboxContentEncoding encoding) => encoding switch
        {
            OutboxContentEncoding.MessagePackLz4BlockArray => MessagePackLz4BlockArrayEncoding,
            _ => null,
        };
    }
}
