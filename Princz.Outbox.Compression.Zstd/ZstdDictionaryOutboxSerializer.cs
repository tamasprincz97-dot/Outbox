using System.Buffers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.ObjectPool;
using ZstdSharp;
using ThrowHelper = CommunityToolkit.Diagnostics.ThrowHelper;

namespace Princz.Outbox.Compression.Zstd;

/// <summary>
/// Zstandard level 3 with a trained dictionary on top of a serializer for MemoryPack, MessagePack or JSON. Rows keep the inner serializer's
/// format and store <see cref="OutboxContentEncoding.ZstdDictionary"/>; the direct RabbitMQ publisher sends them with
/// <c>content-encoding: x-zstd-dictionary</c>.
/// </summary>
/// <remarks>
/// Writes compress with the current dictionary. Each zstd frame header carries its dictionary id, so reads pick the dictionary
/// by that id: keep every dictionary that still has rows (or messages in flight) registered as a previous dictionary. A frame
/// whose id is not registered fails with <see cref="InvalidDataException"/>. Rows of any other encoding go to the inner
/// serializer unchanged. The inner serializer must write plain content (MessagePack without LZ4). A message with a <c>[Message]</c> name
/// of Princz.Messaging needs a <see cref="SystemTextJsonOutboxSerializer"/> inside.
/// </remarks>
public sealed class ZstdDictionaryOutboxSerializer : IOutboxSerializer, IOutboxContentDecoder
{
    /// <summary>The zstd level every frame is compressed with.</summary>
    public const int CompressionLevel = 3;
    /// <summary>A frame that declares a larger decompressed size is rejected rather than allocated.</summary>
    public const int DefaultMaxDecompressedBytes = 16 * 1024 * 1024;

    private readonly IOutboxSerializer _inner;
    private readonly ObjectPool<Compressor> _compressors;
    // ponytail: linear scan; a reader holds a handful of dictionary versions.
    private readonly (uint Id, ObjectPool<Decompressor> Pool)[] _decompressors;
    private readonly int _maxDecompressedBytes;

    /// <summary>Wraps a serializer: its content is compressed with a trained zstd dictionary.</summary>
    /// <param name="inner">Writes the plain content: MemoryPack, MessagePack (either resolver, without LZ4) or JSON.</param>
    /// <param name="currentDictionary">Compresses every new row: a trained dictionary (see <see cref="ZstdOutboxDictionaries"/>).</param>
    /// <param name="previousDictionaries">Older dictionaries whose rows or messages may still be read.</param>
    /// <param name="maxDecompressedBytes">Frames declaring a larger decompressed size are rejected.</param>
    public ZstdDictionaryOutboxSerializer(IOutboxSerializer inner, byte[] currentDictionary,
        IEnumerable<byte[]>? previousDictionaries = null, int maxDecompressedBytes = DefaultMaxDecompressedBytes)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(currentDictionary);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDecompressedBytes);
        _inner = inner;
        _maxDecompressedBytes = maxDecompressedBytes;
        CurrentDictionaryId = ZstdOutboxDictionaries.IdOf(currentDictionary);
        // Compressor and Decompressor are not thread-safe: each call rents one.
        var provider = new DefaultObjectPoolProvider();
        _compressors = provider.Create(new Policy<Compressor>(() =>
        {
            var compressor = new Compressor(CompressionLevel);
            compressor.LoadDictionary(currentDictionary);
            return compressor;
        }));
        var decompressors = new List<(uint Id, ObjectPool<Decompressor> Pool)>();
#pragma warning disable ZA0502 // Runs once per dictionary, at construction; each pool needs its own dictionary.
        foreach (var dictionary in (previousDictionaries ?? []).Prepend(currentDictionary))
        {
            var id = ZstdOutboxDictionaries.IdOf(dictionary);
            if (decompressors.Exists(entry => entry.Id == id))
                ThrowHelper.ThrowArgumentException(nameof(previousDictionaries), $"Two registered zstd dictionaries have the id {id}.");
            decompressors.Add((id, provider.Create(new Policy<Decompressor>(() =>
            {
                var decompressor = new Decompressor();
                decompressor.LoadDictionary(dictionary);
                return decompressor;
            }))));
        }
#pragma warning restore ZA0502
        _decompressors = [.. decompressors];
    }

    /// <summary>The dictionary id new frames carry.</summary>
    public uint CurrentDictionaryId { get; }

    /// <inheritdoc />
    public OutboxContentFormat Format => _inner.Format;

    /// <inheritdoc />
    public string GetContentType(OutboxContentFormat format) => _inner.GetContentType(format);

    /// <inheritdoc />
    public OutboxSerializedContent Serialize<T>(T outboxMessagePayload)
    {
        var scratch = RentScratch();
        try
        {
            RequirePlain(_inner.Serialize(outboxMessagePayload, scratch));
            return new(CompressToArray(scratch.WrittenSpan), OutboxContentEncoding.ZstdDictionary);
        }
        finally { ReturnScratch(scratch); }
    }

    /// <inheritdoc />
    public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
    {
        var scratch = RentScratch();
        try
        {
            RequirePlain(_inner.Serialize(outboxMessagePayload, scratch));
            Compress(scratch.WrittenSpan, bufferWriter);
        }
        finally { ReturnScratch(scratch); }
        return OutboxContentEncoding.ZstdDictionary;
    }

    /// <inheritdoc />
    public OutboxSerializedContent Serialize(object message, Type type)
    {
        var scratch = RentScratch();
        try
        {
            RequirePlain(_inner.Serialize(message, type, scratch));
            return new(CompressToArray(scratch.WrittenSpan), OutboxContentEncoding.ZstdDictionary);
        }
        finally { ReturnScratch(scratch); }
    }

    /// <inheritdoc />
    public OutboxContentEncoding Serialize(object message, Type type, IBufferWriter<byte> bufferWriter)
    {
        var scratch = RentScratch();
        try
        {
            RequirePlain(_inner.Serialize(message, type, scratch));
            Compress(scratch.WrittenSpan, bufferWriter);
        }
        finally { ReturnScratch(scratch); }
        return OutboxContentEncoding.ZstdDictionary;
    }

    /// <summary>Rows of another encoding reach the inner serializer as memory, so it need not copy them.</summary>
    public object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
        encoding == OutboxContentEncoding.ZstdDictionary
            ? Deserialize(data.Span, type, format, encoding)
            : _inner.DeserializeMemory(data, type, format, encoding);

    /// <inheritdoc />
    public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
    {
        if (encoding != OutboxContentEncoding.ZstdDictionary) return _inner.Deserialize(data, type, format, encoding);
        var buffer = Decompress(data, out var written);
        // The formats copy what they read, so the pooled buffer can be returned once the object exists.
        try { return _inner.DeserializeMemory(buffer.AsMemory(0, written), type, format, OutboxContentEncoding.None); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <inheritdoc />
    public bool TryDecompress(ReadOnlyMemory<byte> data, OutboxContentEncoding encoding, out ReadOnlyMemory<byte> plain)
    {
        if (encoding != OutboxContentEncoding.ZstdDictionary) return _inner.TryDecompress(data, encoding, out plain);
        var buffer = Decompress(data.Span, out var written);
        plain = buffer.AsSpan(0, written).ToArray();
        ArrayPool<byte>.Shared.Return(buffer);
        return true;
    }

    OutboxContentEncoding IOutboxContentDecoder.Encoding => OutboxContentEncoding.ZstdDictionary;

    IOutboxSerializer IOutboxContentDecoder.Inner => _inner;

    OutboxContentState IOutboxContentDecoder.Inspect(ReadOnlySpan<byte> content, int limit, out long size, out uint dictionary)
    {
        size = 0;
        dictionary = ZstdOutboxDictionaries.FrameDictionaryId(content);
        // Every frame of this serializer names its dictionary, and no format writes nothing.
        if (dictionary == 0 || !ZstdOutboxDictionaries.TryGetFrameContentSize(content, out var declared) || declared == 0) return OutboxContentState.Corrupt;
        size = (long)Math.Min(declared, long.MaxValue);
        if (PoolOf(dictionary) is null) return OutboxContentState.UnknownDictionary;
        return size > Math.Min(limit, _maxDecompressedBytes) ? OutboxContentState.TooLarge : OutboxContentState.Readable;
    }

    void IOutboxContentDecoder.Decode(ReadOnlySpan<byte> content, Span<byte> destination)
    {
        var pool = PoolOf(ZstdOutboxDictionaries.FrameDictionaryId(content)) ?? throw new InvalidDataException("The zstd dictionary of the frame is not registered.");
        var decompressor = pool.Get();
        try
        {
            var written = decompressor.Unwrap(content, destination);
            if (written != destination.Length) ThrowHelper.ThrowInvalidDataException($"The zstd frame has {written} decompressed bytes and declares {destination.Length}.");
        }
        catch (ZstdException e) { throw new InvalidDataException("The zstd frame is corrupt.", e); }
        finally { pool.Return(decompressor); }
    }

    private ObjectPool<Decompressor>? PoolOf(uint id)
    {
        // a loop, not Array.Find: its closure would allocate for every message read
        foreach (var entry in _decompressors)
            if (entry.Id == id) return entry.Pool;
        return null;
    }

    /// <summary>Decompresses a frame into a buffer of the shared array pool, which the caller returns.</summary>
    private byte[] Decompress(ReadOnlySpan<byte> data, out int written)
    {
        var id = ZstdOutboxDictionaries.FrameDictionaryId(data);
        var pool = PoolOf(id) ?? throw new InvalidDataException($"The zstd frame was compressed with dictionary id {id}, which is not registered. " +
            "Register every dictionary that still has rows or messages in flight as a previous dictionary.");
        ulong size;
        try { size = Decompressor.GetDecompressedSize(data); }
        catch (ZstdException e) { throw new InvalidDataException("The zstd frame is corrupt.", e); }
        if (size > (ulong)_maxDecompressedBytes)
            ThrowHelper.ThrowInvalidDataException($"The zstd frame declares {size} decompressed bytes; the limit is {_maxDecompressedBytes}.");
        var buffer = ArrayPool<byte>.Shared.Rent((int)size);
        var decompressor = pool.Get();
        try
        {
            written = decompressor.Unwrap(data, buffer);
            return buffer;
        }
        catch (ZstdException e)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw new InvalidDataException("The zstd frame is corrupt.", e);
        }
        finally { pool.Return(decompressor); }
    }

    private void Compress(ReadOnlySpan<byte> source, IBufferWriter<byte> writer) =>
        writer.Advance(Compress(source, writer.GetSpan(Compressor.GetCompressBound(source.Length))));

    private int Compress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        var compressor = _compressors.Get();
        try { return compressor.Wrap(source, destination); }
        finally { _compressors.Return(compressor); }
    }

    // The frame is compressed into a rented buffer, so the row is the only array allocated.
    private byte[] CompressToArray(ReadOnlySpan<byte> source)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Compressor.GetCompressBound(source.Length));
        try { return buffer.AsSpan(0, Compress(source, buffer)).ToArray(); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void RequirePlain(OutboxContentEncoding encoding)
    {
        if (encoding != OutboxContentEncoding.None)
            ThrowHelper.ThrowInvalidOperationException($"The inner serializer applied {encoding}; zstd needs its plain content (turn its compression off).");
    }

    // One scratch buffer per thread; serializing never re-enters this method on the same thread.
    [ThreadStatic] private static ArrayBufferWriter<byte>? t_scratch;
    private const int RetainedScratchBytes = 1 << 20;

    private static ArrayBufferWriter<byte> RentScratch()
    {
        var scratch = t_scratch ?? new ArrayBufferWriter<byte>(4096);
        t_scratch = null;
        return scratch;
    }

    private static void ReturnScratch(ArrayBufferWriter<byte> scratch)
    {
        // An oversized buffer is dropped rather than kept for the thread's lifetime.
        if (scratch.Capacity > RetainedScratchBytes) return;
        scratch.ResetWrittenCount();
        t_scratch = scratch;
    }

    private sealed class Policy<T>(Func<T> create) : PooledObjectPolicy<T> where T : notnull
    {
        public override T Create() => create();
        public override bool Return(T obj) => true;
    }
}

/// <summary>Training and inspecting zstd dictionaries for <see cref="ZstdDictionaryOutboxSerializer"/>.</summary>
/// <remarks>Train offline on real payloads, ship the file with the application and version it: a new dictionary becomes the
/// current one and the old one stays registered as previous until no row or message uses it.</remarks>
public static class ZstdOutboxDictionaries
{
    /// <summary>zstd's default dictionary size (110 KiB); about a tenth to a hundredth of the sample bytes works best.</summary>
    public const int DefaultMaxBytes = 112_640;

    /// <summary>Trains a dictionary from serialized plain payloads (for example the <c>content</c> of plain rows).</summary>
    /// <exception cref="ZstdException">Too few or too uniform samples; use hundreds or thousands of real payloads.</exception>
    public static byte[] Train(IEnumerable<byte[]> samples, int maxBytes = DefaultMaxBytes) =>
        DictBuilder.TrainFromBuffer(samples, maxBytes);

    /// <summary>Serializes <paramref name="samples"/> with the inner serializer and trains on the plain bytes.</summary>
    public static byte[] Train<T>(IOutboxSerializer serializer, IEnumerable<T> samples, int maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        return Train(samples.Select(sample =>
        {
            var content = serializer.Serialize(sample);
            return content.Encoding == OutboxContentEncoding.None ? content.Content
                : ThrowHelper.ThrowInvalidOperationException<byte[]>("Train on plain content: turn the serializer's compression off.");
        }), maxBytes);
    }

#pragma warning disable S6640 // ZstdSharp exposes these two header readers only through pointers.
    /// <summary>The id a trained dictionary stamps on its frames.</summary>
    /// <exception cref="ArgumentException">Not a trained zstd dictionary (raw content dictionaries carry no id).</exception>
    public static unsafe uint IdOf(ReadOnlySpan<byte> dictionary)
    {
        uint id;
        fixed (byte* p = dictionary) id = ZstdSharp.Unsafe.Methods.ZSTD_getDictID_fromDict(p, (nuint)dictionary.Length);
        return id != 0 ? id : ThrowHelper.ThrowArgumentException<uint>(nameof(dictionary), "Not a trained zstd dictionary: it carries no dictionary id.");
    }

    /// <summary>The dictionary id in a zstd frame header; 0 when the frame names none or is not a zstd frame.</summary>
    public static unsafe uint FrameDictionaryId(ReadOnlySpan<byte> frame)
    {
        fixed (byte* p = frame) return ZstdSharp.Unsafe.Methods.ZSTD_getDictID_fromFrame(p, (nuint)frame.Length);
    }

    /// <summary>The decompressed size in a zstd frame header. False when it has none, or the frame is not one.</summary>
    internal static unsafe bool TryGetFrameContentSize(ReadOnlySpan<byte> frame, out ulong size)
    {
        fixed (byte* p = frame) size = ZstdSharp.Unsafe.Methods.ZSTD_getFrameContentSize(p, (nuint)frame.Length);
        // ZSTD_CONTENTSIZE_UNKNOWN is the largest number, and ZSTD_CONTENTSIZE_ERROR the one before it.
        return size < ulong.MaxValue - 1;
    }
#pragma warning restore S6640
}

/// <summary>Registration of the zstd dictionary serializer (Princz.Outbox.Compression.Zstd).</summary>
public static class ZstdOutboxServiceCollectionExtensions
{
    /// <summary>Registers <see cref="ZstdDictionaryOutboxSerializer"/> over <paramref name="inner"/>.</summary>
    /// <exception cref="InvalidOperationException">Another <see cref="IOutboxSerializer"/> is already registered.</exception>
    public static IServiceCollection AddZstdDictionaryOutboxSerializer(this IServiceCollection services, IOutboxSerializer inner,
        byte[] currentDictionary, IEnumerable<byte[]>? previousDictionaries = null)
    {
        // The outbox resolves one unkeyed serializer, so a second one would be ignored and the writers would store the
        // first one's format. A keyed serializer is the application's own.
        if (services.Any(static d => d.ServiceType == typeof(IOutboxSerializer) && !d.IsKeyedService))
        {
            throw new InvalidOperationException($"An {nameof(IOutboxSerializer)} is already registered. Register one serializer, " +
                "or call AddOutboxSerializers instead of the serializer registrations to give a type a serializer of its own.");
        }
        services.AddSingleton<IOutboxSerializer>(new ZstdDictionaryOutboxSerializer(inner, currentDictionary, previousDictionaries));
        return services;
    }
}
