using System.Buffers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.ObjectPool;
using ZstdSharp;

namespace Princz.Outbox.Compression.Zstd;

/// <summary>
/// Zstandard level 3 with a trained dictionary on top of a MemoryPack or MessagePack serializer. Rows keep the inner serializer's
/// format and store <see cref="OutboxContentEncoding.ZstdDictionary"/>; the direct RabbitMQ publisher sends them with
/// <c>content-encoding: x-zstd-dictionary</c>.
/// </summary>
/// <remarks>
/// Writes compress with the current dictionary. Each zstd frame header carries its dictionary id, so reads pick the dictionary
/// by that id: keep every dictionary that still has rows (or messages in flight) registered as a previous dictionary. A frame
/// whose id is not registered fails with <see cref="InvalidDataException"/>. Rows of any other encoding go to the inner
/// serializer unchanged. The inner serializer must write plain content (MessagePack without LZ4).
/// </remarks>
public sealed class ZstdDictionaryOutboxSerializer : IOutboxSerializer
{
    public const int CompressionLevel = 3;
    /// <summary>A frame that declares a larger decompressed size is rejected rather than allocated.</summary>
    public const int DefaultMaxDecompressedBytes = 16 * 1024 * 1024;

    private readonly IOutboxSerializer _inner;
    private readonly ObjectPool<Compressor> _compressors;
    // ponytail: linear scan; a reader holds a handful of dictionary versions.
    private readonly (uint Id, ObjectPool<Decompressor> Pool)[] _decompressors;
    private readonly int _maxDecompressedBytes;

    /// <param name="inner">Writes the plain content: MemoryPack or MessagePack (either resolver, without LZ4).</param>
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
        foreach (var dictionary in (previousDictionaries ?? []).Prepend(currentDictionary))
        {
            var id = ZstdOutboxDictionaries.IdOf(dictionary);
            if (decompressors.Exists(entry => entry.Id == id))
                throw new ArgumentException($"Two registered zstd dictionaries have the id {id}.", nameof(previousDictionaries));
            decompressors.Add((id, provider.Create(new Policy<Decompressor>(() =>
            {
                var decompressor = new Decompressor();
                decompressor.LoadDictionary(dictionary);
                return decompressor;
            }))));
        }
        _decompressors = [.. decompressors];
    }

    /// <summary>The dictionary id new frames carry.</summary>
    public uint CurrentDictionaryId { get; }

    public OutboxContentFormat Format => _inner.Format;

    public string GetContentType(OutboxContentFormat format) => _inner.GetContentType(format);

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

    public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
    {
        if (encoding != OutboxContentEncoding.ZstdDictionary) return _inner.Deserialize(data, type, format, encoding);
        var id = ZstdOutboxDictionaries.FrameDictionaryId(data);
        var index = 0; // a loop, not Array.Find: its closure would allocate for every message read
        while (index < _decompressors.Length && _decompressors[index].Id != id) index++;
        if (index == _decompressors.Length)
            throw new InvalidDataException($"The zstd frame was compressed with dictionary id {id}, which is not registered. " +
                "Register every dictionary that still has rows or messages in flight as a previous dictionary.");
        var pool = _decompressors[index].Pool;
        ulong size;
        try { size = Decompressor.GetDecompressedSize(data); }
        catch (ZstdException e) { throw new InvalidDataException("The zstd frame is corrupt.", e); }
        if (size > (ulong)_maxDecompressedBytes)
            throw new InvalidDataException($"The zstd frame declares {size} decompressed bytes; the limit is {_maxDecompressedBytes}.");
        var buffer = ArrayPool<byte>.Shared.Rent((int)size);
        var decompressor = pool.Get();
        try
        {
            int written;
            try { written = decompressor.Unwrap(data, buffer); }
            catch (ZstdException e) { throw new InvalidDataException("The zstd frame is corrupt.", e); }
            // The formats copy what they read, so the pooled buffer can be returned once the object exists.
            return _inner.DeserializeMemory(buffer.AsMemory(0, written), type, format, OutboxContentEncoding.None);
        }
        finally
        {
            pool.Return(decompressor);
            ArrayPool<byte>.Shared.Return(buffer);
        }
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
            throw new InvalidOperationException($"The inner serializer applied {encoding}; zstd needs its plain content (turn its compression off).");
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
                : throw new InvalidOperationException("Train on plain content: turn the serializer's compression off.");
        }), maxBytes);
    }

    /// <summary>The id a trained dictionary stamps on its frames.</summary>
    /// <exception cref="ArgumentException">Not a trained zstd dictionary (raw content dictionaries carry no id).</exception>
    public static unsafe uint IdOf(ReadOnlySpan<byte> dictionary)
    {
        uint id;
        fixed (byte* p = dictionary) id = ZstdSharp.Unsafe.Methods.ZSTD_getDictID_fromDict(p, (nuint)dictionary.Length);
        return id != 0 ? id : throw new ArgumentException("Not a trained zstd dictionary: it carries no dictionary id.", nameof(dictionary));
    }

    /// <summary>The dictionary id in a zstd frame header; 0 when the frame names none or is not a zstd frame.</summary>
    public static unsafe uint FrameDictionaryId(ReadOnlySpan<byte> frame)
    {
        fixed (byte* p = frame) return ZstdSharp.Unsafe.Methods.ZSTD_getDictID_fromFrame(p, (nuint)frame.Length);
    }
}

public static class ZstdOutboxServiceCollectionExtensions
{
    /// <summary>Registers <see cref="ZstdDictionaryOutboxSerializer"/> over <paramref name="inner"/>. First serializer registration wins.</summary>
    public static IServiceCollection AddZstdDictionaryOutboxSerializer(this IServiceCollection services, IOutboxSerializer inner,
        byte[] currentDictionary, IEnumerable<byte[]>? previousDictionaries = null)
    {
        services.TryAddSingleton<IOutboxSerializer>(new ZstdDictionaryOutboxSerializer(inner, currentDictionary, previousDictionaries));
        return services;
    }
}
