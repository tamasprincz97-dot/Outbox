namespace Princz.Outbox;

/// <summary>What a look at the header of encoded content says.</summary>
internal enum OutboxContentState
{
    Readable,

    /// <summary>It needs a dictionary that is not registered here. Another instance can have it.</summary>
    UnknownDictionary,

    /// <summary>Decoded, it is larger than the limit.</summary>
    TooLarge,

    /// <summary>It is no such content, or does not say how large it is. Nobody can read it.</summary>
    Corrupt,
}

/// <summary>An <see cref="IOutboxSerializer"/> that encodes what another one writes, for a receiver that decodes into memory of its own and
/// decides what to do with a message before it does.</summary>
internal interface IOutboxContentDecoder
{
    OutboxContentEncoding Encoding { get; }

    /// <summary>Writes and reads the content before it is encoded.</summary>
    IOutboxSerializer Inner { get; }

    /// <summary>Reads only the header of <paramref name="content"/>.</summary>
    /// <param name="content">The encoded content.</param>
    /// <param name="limit">The most bytes that the caller takes. The limit of the serializer counts too.</param>
    /// <param name="size">The decoded size, 0 when it is not known.</param>
    /// <param name="dictionary">The id of the dictionary, 0 for none.</param>
    OutboxContentState Inspect(ReadOnlySpan<byte> content, int limit, out long size, out uint dictionary);

    /// <summary>Decodes <paramref name="content"/>, which was <see cref="OutboxContentState.Readable"/>.</summary>
    /// <param name="content">The encoded content.</param>
    /// <param name="destination">Exactly as large as <see cref="Inspect"/> said.</param>
    /// <exception cref="InvalidDataException">The content is corrupt, or has another size than it says.</exception>
    void Decode(ReadOnlySpan<byte> content, Span<byte> destination);
}
