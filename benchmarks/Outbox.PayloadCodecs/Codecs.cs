using CommunityToolkit.Diagnostics;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using MemoryPack;
using MemoryPack.Compression;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;
using Outbox.Experiments.Shared;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.LZMA;
using Princz.Outbox;
using ScMode = SharpCompress.Compressors.CompressionMode;

namespace Outbox.PayloadCodecs;

/// <summary>Event sets. Small/Medium/Large are one event shape each; Mix is the 60/30/10 production mix.</summary>
public static class Data
{
    public const int TrainOffset = 100_000; // dictionary training indexes, disjoint from the measured 0..N-1

    public static readonly string[] Sets = ["Small", "Medium", "Large", "Mix"];

    public static IOutboxEvent Make(string set, int index) => set switch
    {
        "Small" => SyntheticOrders.StatusChanged(index),
        "Medium" => SyntheticOrders.Create(index, lines: 2),
        "Large" => SyntheticOrders.Create(index, lines: 10),
        "Mix" => SyntheticOrders.Mixed(index),
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<IOutboxEvent>(nameof(set), set, null),
    };

    public static IOutboxEvent[] Events(string set, int start, int count) =>
        Enumerable.Range(start, count).Select(i => Make(set, i)).ToArray();

    private static readonly JsonSerializerOptions CompareJson = new(JsonSerializerDefaults.Web);

    /// <summary>Structural equality: records hold arrays and dictionaries, so record Equals would compare references.</summary>
    public static void AssertSame(IOutboxEvent expected, IOutboxEvent actual, string what)
    {
        if (expected.GetType() != actual.GetType())
            ThrowHelper.ThrowInvalidOperationException($"{what}: type {actual.GetType().Name}, expected {expected.GetType().Name}");
        var a = JsonSerializer.Serialize(expected, expected.GetType(), CompareJson);
        var b = JsonSerializer.Serialize(actual, actual.GetType(), CompareJson);
        if (a != b) ThrowHelper.ThrowInvalidOperationException($"{what}: round trip mismatch\n expected {a}\n actual   {b}");
    }
}

public abstract class PayloadSerializer(string name)
{
    public string Name { get; } = name;
    public abstract void Serialize(ArrayBufferWriter<byte> writer, IOutboxEvent value);
    public abstract IOutboxEvent Deserialize(ReadOnlyMemory<byte> data, bool small);

    public byte[] ToBytes(ArrayBufferWriter<byte> writer, IOutboxEvent value)
    {
        writer.ResetWrittenCount();
        Serialize(writer, value);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>Serializes every event, checks the round trip, returns the bytes.</summary>
    public byte[][] SerializeChecked(IOutboxEvent[] events)
    {
        var writer = new ArrayBufferWriter<byte>(1 << 16);
        var result = new byte[events.Length][];
        for (var i = 0; i < events.Length; i++)
        {
            result[i] = ToBytes(writer, events[i]);
            Data.AssertSame(events[i], Deserialize(result[i], events[i] is OrderStatusChanged), $"{Name} message {i}");
        }
        return result;
    }
}

public sealed class StjSerializer() : PayloadSerializer("S1-STJ")
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly Utf8JsonWriter _json = new(new ArrayBufferWriter<byte>(), new JsonWriterOptions { SkipValidation = true });

    public override void Serialize(ArrayBufferWriter<byte> writer, IOutboxEvent value)
    {
        _json.Reset(writer);
        if (value is OrderStatusChanged s) JsonSerializer.Serialize(_json, s, Options);
        else JsonSerializer.Serialize(_json, (OrderPlaced)value, Options);
    }

    public override IOutboxEvent Deserialize(ReadOnlyMemory<byte> data, bool small) => small
        ? JsonSerializer.Deserialize<OrderStatusChanged>(data.Span, Options)!
        : JsonSerializer.Deserialize<OrderPlaced>(data.Span, Options)!;
}

public sealed class MsgPackSerializer(string name, MessagePackSerializerOptions options) : PayloadSerializer(name)
{
    public override void Serialize(ArrayBufferWriter<byte> writer, IOutboxEvent value)
    {
        if (value is OrderStatusChanged s) MessagePackSerializer.Serialize(writer, s, options);
        else MessagePackSerializer.Serialize(writer, (OrderPlaced)value, options);
    }

    public override IOutboxEvent Deserialize(ReadOnlyMemory<byte> data, bool small) => small
        ? MessagePackSerializer.Deserialize<OrderStatusChanged>(data, options)
        : MessagePackSerializer.Deserialize<OrderPlaced>(data, options);
}

public sealed class MemPackSerializer(string name, MemoryPackSerializerOptions options) : PayloadSerializer(name)
{
    public override void Serialize(ArrayBufferWriter<byte> writer, IOutboxEvent value)
    {
        if (value is OrderStatusChanged s) MemoryPackSerializer.Serialize(writer, s, options);
        else MemoryPackSerializer.Serialize(writer, (OrderPlaced)value, options);
    }

    public override IOutboxEvent Deserialize(ReadOnlyMemory<byte> data, bool small) => small
        ? MemoryPackSerializer.Deserialize<OrderStatusChanged>(data.Span)!
        : MemoryPackSerializer.Deserialize<OrderPlaced>(data.Span)!;
}

/// <summary>MemoryPack serializing straight into its pooled BrotliCompressor (fused serialize+compress).</summary>
public sealed class MemPackBrotliSerializer(string name, int quality) : PayloadSerializer(name)
{
    public override void Serialize(ArrayBufferWriter<byte> writer, IOutboxEvent value)
    {
        using var compressor = new BrotliCompressor(quality, 22);
        if (value is OrderStatusChanged s) MemoryPackSerializer.Serialize(compressor, s);
        else MemoryPackSerializer.Serialize(compressor, (OrderPlaced)value);
        compressor.CopyTo(writer);
    }

    public override IOutboxEvent Deserialize(ReadOnlyMemory<byte> data, bool small)
    {
        using var decompressor = new BrotliDecompressor();
        var sequence = decompressor.Decompress(data.Span);
        return small
            ? MemoryPackSerializer.Deserialize<OrderStatusChanged>(sequence)!
            : MemoryPackSerializer.Deserialize<OrderPlaced>(sequence)!;
    }
}

public static class Serializers
{
    public const string Stj = "S1-STJ", MpStd = "S2-MP-Std", MemPackUtf8 = "S8-MemPack-Utf8";

    public static readonly string[] Names =
    [
        Stj, MpStd, "S3-MP-Native", "S4-MP-Unsafe", "S5-MP-Contractless", "S6-MP-Lz4Block", "S7-MP-Lz4BlockArray",
        MemPackUtf8, "S9-MemPack-Utf16", "S10-MemPack-Brotli1", "S10-MemPack-Brotli4",
    ];

    /// <summary>Serializers whose output is already compressed (no separate compressor step).</summary>
    public static bool IsFused(string name) => name.StartsWith("S6", StringComparison.Ordinal)
        || name.StartsWith("S7", StringComparison.Ordinal) || name.StartsWith("S10", StringComparison.Ordinal);

    private static readonly MessagePackSerializerOptions Std = MessagePackSerializerOptions.Standard.WithResolver(StandardResolver.Instance);

    private static readonly MessagePackSerializerOptions Native = MessagePackSerializerOptions.Standard.WithResolver(CompositeResolver.Create(
        NativeGuidResolver.Instance, NativeDecimalResolver.Instance, NativeDateTimeResolver.Instance, StandardResolver.Instance));

    private static readonly MessagePackSerializerOptions Unsafe = MessagePackSerializerOptions.Standard.WithResolver(CompositeResolver.Create(
        [
            new UnsafeUnmanagedStructFormatter<Guid>(10),
            new UnsafeUnmanagedStructFormatter<decimal>(11),
            new UnsafeUnmanagedStructFormatter<DateTimeOffset>(12),
        ],
        [StandardResolver.Instance]));

    // The types carry [MessagePackObject]/[Key(int)], which ContractlessStandardResolver would honour (array layout).
    // Putting DynamicContractlessObjectResolver ahead of the attribute/source-generated resolvers forces name-keyed maps.
    private static readonly MessagePackSerializerOptions Contractless = MessagePackSerializerOptions.Standard.WithResolver(CompositeResolver.Create(
        BuiltinResolver.Instance, DynamicEnumResolver.Instance, DynamicGenericResolver.Instance, DynamicContractlessObjectResolver.Instance));

    public static PayloadSerializer Create(string name) => name switch
    {
        Stj => new StjSerializer(),
        MpStd => new MsgPackSerializer(name, Std),
        "S3-MP-Native" => new MsgPackSerializer(name, Native),
        "S4-MP-Unsafe" => new MsgPackSerializer(name, Unsafe),
        "S5-MP-Contractless" => new MsgPackSerializer(name, Contractless),
        "S6-MP-Lz4Block" => new MsgPackSerializer(name, Std.WithCompression(MessagePackCompression.Lz4Block)),
        "S7-MP-Lz4BlockArray" => new MsgPackSerializer(name, Std.WithCompression(MessagePackCompression.Lz4BlockArray)),
        MemPackUtf8 => new MemPackSerializer(name, MemoryPackSerializerOptions.Utf8),
        "S9-MemPack-Utf16" => new MemPackSerializer(name, MemoryPackSerializerOptions.Utf16),
        "S10-MemPack-Brotli1" => new MemPackBrotliSerializer(name, 1),
        "S10-MemPack-Brotli4" => new MemPackBrotliSerializer(name, 4),
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<PayloadSerializer>(nameof(name), name, null),
    };

    /// <summary>Checks that a variant really produces what it claims (not just that it round-trips).</summary>
    public static void AssertShape(string name, byte[] sample, byte[] stdSample)
    {
        var failure = name switch
        {
            "S5-MP-Contractless" when !(sample[0] is >= 0x80 and <= 0x8f || sample[0] is 0xde or 0xdf) =>
                $"{name}: expected a msgpack map, got header 0x{sample[0]:x2}",
            "S3-MP-Native" or "S4-MP-Unsafe" when sample.AsSpan().SequenceEqual(stdSample) =>
                $"{name}: output identical to S2, the custom resolver was not used",
            "S6-MP-Lz4Block" or "S7-MP-Lz4BlockArray" when sample.AsSpan().SequenceEqual(stdSample) =>
                $"{name}: output identical to S2, compression not applied",
            _ => null,
        };
        if (failure is not null) ThrowHelper.ThrowInvalidOperationException(failure);
    }
}

/// <summary>A byte-buffer codec. Compress writes the stored form into dst; Decompress restores the original bytes.</summary>
public abstract class Compressor(string name)
{
    public string Name { get; } = name;
    public abstract int Compress(ReadOnlySpan<byte> source, byte[] destination);
    public abstract int Decompress(byte[] source, byte[] destination);

    public byte[][] CompressChecked(byte[][] raw, string what)
    {
        var buffer = new byte[1 << 17];
        var result = new byte[raw.Length][];
        for (var i = 0; i < raw.Length; i++)
        {
            result[i] = buffer.AsSpan(0, Compress(raw[i], buffer)).ToArray();
            var n = Decompress(result[i], buffer);
            if (!buffer.AsSpan(0, n).SequenceEqual(raw[i]))
                ThrowHelper.ThrowInvalidOperationException($"{Name} on {what} message {i}: round trip mismatch ({n} vs {raw[i].Length} bytes)");
        }
        return result;
    }

    protected static int ReadLength(byte[] source) => BinaryPrimitives.ReadInt32LittleEndian(source);
    protected static void WriteLength(byte[] destination, int length) => BinaryPrimitives.WriteInt32LittleEndian(destination, length);
}

public sealed class SnappyCompressor() : Compressor("Snappy")
{
    public override int Compress(ReadOnlySpan<byte> source, byte[] destination) => Snappier.Snappy.Compress(source, destination);
    public override int Decompress(byte[] source, byte[] destination) => Snappier.Snappy.Decompress(source, destination);
}

/// <summary>Raw LZ4 block plus a 4-byte original-length prefix (the block format does not store it).</summary>
public sealed class K4osLz4Compressor(string name, K4os.Compression.LZ4.LZ4Level level) : Compressor(name)
{
    public override int Compress(ReadOnlySpan<byte> source, byte[] destination)
    {
        WriteLength(destination, source.Length);
        return 4 + K4os.Compression.LZ4.LZ4Codec.Encode(source, destination.AsSpan(4), level);
    }

    public override int Decompress(byte[] source, byte[] destination)
    {
        var length = ReadLength(source);
        return K4os.Compression.LZ4.LZ4Codec.Decode(source.AsSpan(4), destination.AsSpan(0, length));
    }
}

public sealed class NativeLz4BlockCompressor() : Compressor("LZ4-Native-Block")
{
    public override int Compress(ReadOnlySpan<byte> source, byte[] destination)
    {
        WriteLength(destination, source.Length);
        return 4 + NativeCompressions.LZ4.Block.Compress(source, destination.AsSpan(4));
    }

    public override int Decompress(byte[] source, byte[] destination)
    {
        var length = ReadLength(source);
        return NativeCompressions.LZ4.Block.Decompress(source.AsSpan(4), destination.AsSpan(0, length), null!);
    }
}

public sealed class ZstdSharpCompressor : Compressor
{
    private readonly ZstdSharp.Compressor _compressor;
    private readonly ZstdSharp.Decompressor _decompressor = new();

    public ZstdSharpCompressor(string name, int level, byte[]? dictionary = null) : base(name)
    {
        _compressor = new ZstdSharp.Compressor(level);
        if (dictionary is null) return;
        _compressor.LoadDictionary(dictionary);
        _decompressor.LoadDictionary(dictionary);
    }

    public override int Compress(ReadOnlySpan<byte> source, byte[] destination) => _compressor.Wrap(source, destination);
    public override int Decompress(byte[] source, byte[] destination) => _decompressor.Unwrap(source, destination);
}

public sealed class NativeZstdCompressor() : Compressor("Zstd3-Native")
{
    private readonly NativeCompressions.ZstandardEncoder _encoder = new(3);
    private readonly NativeCompressions.ZstandardDecoder _decoder = new();

    public override int Compress(ReadOnlySpan<byte> source, byte[] destination) =>
        NativeCompressions.Zstandard.Compress(source, destination, _encoder);

    public override int Decompress(byte[] source, byte[] destination)
    {
        var status = _decoder.Decompress(source, destination, out var consumed, out var written);
        if (status != OperationStatus.Done || consumed != source.Length)
        {
            _decoder.Reset();
            ThrowHelper.ThrowInvalidOperationException($"zstd native decode: {status}, consumed {consumed}/{source.Length}");
        }
        return written;
    }
}

public sealed class BrotliCodec(string name, int quality) : Compressor(name)
{
    public override int Compress(ReadOnlySpan<byte> source, byte[] destination) =>
        BrotliEncoder.TryCompress(source, destination, out var written, quality, 22) ? written : ThrowHelper.ThrowInvalidOperationException<int>("brotli");

    public override int Decompress(byte[] source, byte[] destination) =>
        BrotliDecoder.TryDecompress(source, destination, out var written) ? written : ThrowHelper.ThrowInvalidOperationException<int>("brotli");
}

/// <summary>A reusable stream over a byte[] whose Dispose does nothing, so codec streams can close it freely.</summary>
public sealed class ArrayStream : Stream
{
    private byte[] _buffer = [];
    private int _length;
    private int _position;

    public ArrayStream For(byte[] buffer, int length)
    {
        (_buffer, _length, _position) = (buffer, length, 0);
        return this;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        var n = Math.Min(buffer.Length, _length - _position);
        _buffer.AsSpan(_position, n).CopyTo(buffer);
        _position += n;
        return n;
    }

    public override int ReadByte() => _position < _length ? _buffer[_position++] : -1;
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        buffer.CopyTo(_buffer.AsSpan(_position));
        _position += buffer.Length;
        _length = Math.Max(_length, _position);
    }

    public override void WriteByte(byte value) { _buffer[_position++] = value; _length = Math.Max(_length, _position); }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _length;
    public override long Position { get => _position; set => _position = checked((int)value); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => ThrowHelper.ThrowNotSupportedException<long>();
    public override void SetLength(long value) => ThrowHelper.ThrowNotSupportedException();
    protected override void Dispose(bool disposing) { }
}

public abstract class StreamCompressor(string name) : Compressor(name)
{
    protected readonly ArrayStream Output = new();
    protected readonly ArrayStream Input = new();

    protected static int ReadAll(Stream stream, byte[] destination)
    {
        var total = 0;
        int n;
        while ((n = stream.Read(destination, total, destination.Length - total)) > 0) total += n;
        return total;
    }
}

public sealed class ZLibCompressor(string name, int level) : StreamCompressor(name)
{
    private readonly ZLibCompressionOptions _options = new() { CompressionLevel = level };

    public override int Compress(ReadOnlySpan<byte> source, byte[] destination)
    {
        using (var z = new ZLibStream(Output.For(destination, 0), _options, leaveOpen: true)) z.Write(source);
        return (int)Output.Position;
    }

    public override int Decompress(byte[] source, byte[] destination)
    {
        using var z = new ZLibStream(Input.For(source, source.Length), CompressionMode.Decompress, leaveOpen: true);
        return ReadAll(z, destination);
    }
}

public sealed class BZip2Compressor() : StreamCompressor("BZip2")
{
    public override int Compress(ReadOnlySpan<byte> source, byte[] destination)
    {
        using (var z = BZip2Stream.Create(Output.For(destination, 0), ScMode.Compress, false, true, false)) z.Write(source);
        return (int)Output.Position;
    }

    public override int Decompress(byte[] source, byte[] destination)
    {
        using var z = BZip2Stream.Create(Input.For(source, source.Length), ScMode.Decompress, false, true, false);
        return ReadAll(z, destination);
    }
}

/// <summary>
/// Raw LZMA (not .lzma/.xz container), 64 KB dictionary (every payload fits), no end marker: a 4-byte original-length
/// prefix is stored instead. The 5 property bytes are fixed by the settings, so they are not stored per message.
/// </summary>
public sealed class LzmaCompressor() : StreamCompressor("LZMA")
{
    private readonly LzmaEncoderProperties _encoder = new(false, 1 << 16);
    private byte[]? _properties;

    public override int Compress(ReadOnlySpan<byte> source, byte[] destination)
    {
        WriteLength(destination, source.Length);
        Output.For(destination, 4).Position = 4;
        using (var z = LzmaStream.Create(_encoder, false, Output))
        {
            z.Write(source);
            _properties ??= z.Properties;
        }
        return (int)Output.Position;
    }

    public override int Decompress(byte[] source, byte[] destination)
    {
        var length = ReadLength(source);
        Input.For(source, source.Length).Position = 4;
        using var z = LzmaStream.Create(_properties!, Input, source.Length - 4, length, true);
        return ReadExactly(z, destination, length);
    }

    private static int ReadExactly(Stream stream, byte[] destination, int length)
    {
        var total = 0;
        int n;
        while (total < length && (n = stream.Read(destination, total, length - total)) > 0) total += n;
        return total;
    }
}

public static class Compressors
{
    public const string ZstdDict = "Zstd3-Dict";

    public static readonly string[] Names =
    [
        "Snappy", "LZ4-K4os-Fast", "LZ4-K4os-HC9", "LZ4-Native-Block", "Zstd1", "Zstd3", "Zstd19", "Zstd3-Native", ZstdDict,
        "Brotli1", "Brotli4", "Brotli11", "ZLib1", "ZLib6", "LZMA", "BZip2",
    ];

    public static Compressor Create(string name, Func<byte[]> dictionary) => name switch
    {
        "Snappy" => new SnappyCompressor(),
        "LZ4-K4os-Fast" => new K4osLz4Compressor(name, K4os.Compression.LZ4.LZ4Level.L00_FAST),
        "LZ4-K4os-HC9" => new K4osLz4Compressor(name, K4os.Compression.LZ4.LZ4Level.L09_HC),
        "LZ4-Native-Block" => new NativeLz4BlockCompressor(),
        "Zstd1" => new ZstdSharpCompressor(name, 1),
        "Zstd3" => new ZstdSharpCompressor(name, 3),
        "Zstd19" => new ZstdSharpCompressor(name, 19),
        "Zstd3-Native" => new NativeZstdCompressor(),
        ZstdDict => new ZstdSharpCompressor(name, 3, dictionary()),
        "Brotli1" => new BrotliCodec(name, 1),
        "Brotli4" => new BrotliCodec(name, 4),
        "Brotli11" => new BrotliCodec(name, 11),
        "ZLib1" => new ZLibCompressor(name, 1),
        "ZLib6" => new ZLibCompressor(name, 6),
        "LZMA" => new LzmaCompressor(),
        "BZip2" => new BZip2Compressor(),
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<Compressor>(nameof(name), name, null),
    };

    /// <summary>
    /// A zstd dictionary trained on 1,000 messages of the same serializer and event set, taken from indexes
    /// <see cref="Data.TrainOffset"/>.. so the training set never overlaps the measured messages.
    /// </summary>
    public static byte[] TrainDictionary(string serializer, string set)
    {
        var samples = Serializers.Create(serializer).SerializeChecked(Data.Events(set, Data.TrainOffset, 1000));
        var total = samples.Sum(s => s.Length);
        var capacity = Math.Clamp(total / 20, 4096, 112_640); // zstd guidance: dictionary ~1/10..1/100 of the samples
        return ZstdSharp.DictBuilder.TrainFromBuffer(samples, capacity);
    }
}
