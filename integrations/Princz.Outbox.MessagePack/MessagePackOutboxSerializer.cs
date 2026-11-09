using System.Buffers;
using System.Text.Json;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Princz.Outbox.Serialization.MessagePack;

/// <summary>Versioned MessagePack, plain by default; with <c>useLz4</c>, LZ4 for payloads of at least <c>lz4MinBytes</c>. Unmarked existing rows require their original serializer as a fallback.</summary>
public sealed class MessagePackOutboxSerializer : IOutboxSerializer
{
    public const string ContentType = "application/vnd.princz.outbox.messagepack";
    /// <summary>Below this size LZ4 costs more CPU than it saves on the wire.</summary>
    public const int DefaultLz4MinBytes = 1024;
    private static ReadOnlySpan<byte> Magic => "PBOXMPK\0"u8;
    private const int HeaderLength = 10;
    // The default scratch pool does not retain large UTF-8 size hints.
    private static readonly MessagePackSerializerOptions RabbitMqDefaults = ContractlessStandardResolver.Options
        .WithPool(new SequencePool(Environment.ProcessorCount * 2, ArrayPool<byte>.Shared));
    private readonly MessagePackSerializerOptions _plain;
    private readonly MessagePackSerializerOptions _compressed;
    // Compresses an already serialized body, so large payloads are serialized only once.
    private readonly MessagePackSerializerOptions _compressRaw;
    private readonly IOutboxSerializer? _legacy;
    private readonly long _lz4MinBytes;

    public MessagePackOutboxSerializer(bool useLz4 = false, IOutboxSerializer? legacySerializer = null,
        MessagePackSerializerOptions? options = null, int lz4MinBytes = DefaultLz4MinBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lz4MinBytes);
        var selected = (options ?? MessagePackSerializerOptions.Standard).WithSecurity(MessagePackSecurity.UntrustedData);
        _plain = selected.WithCompression(MessagePackCompression.None);
        _compressed = selected.WithCompression(MessagePackCompression.Lz4BlockArray);
        _compressRaw = _compressed.WithResolver(CompositeResolver.Create(new IMessagePackFormatter[] { RawBodyFormatter.Instance }, Array.Empty<IFormatterResolver>()));
        _lz4MinBytes = useLz4 ? lz4MinBytes : long.MaxValue;
        _legacy = legacySerializer;
    }

    /// <summary>Creates the direct RabbitMQ default with pooled MessagePack/LZ4, public POCO support and legacy JSON decoding.</summary>
    /// <remarks>Supply the original legacy serializer for custom JSON settings. Explicit MessagePack options, including their pool, are preserved.</remarks>
    public static MessagePackOutboxSerializer CreateRabbitMqDefault(bool useLz4 = false,
        IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null, int lz4MinBytes = DefaultLz4MinBytes)
        => new(useLz4,
            legacySerializer ?? new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            options ?? RabbitMqDefaults, lz4MinBytes);

    [System.Diagnostics.CodeAnalysis.DoesNotReturn, System.Diagnostics.StackTraceHidden]
    private static void ThrowInvalidData(string message) => throw new InvalidDataException(message);

    public string GetContentType(ReadOnlySpan<byte> data) => data.StartsWith(Magic)
        ? ContentType
        : _legacy?.GetContentType(data) ?? "application/octet-stream";

    public byte[] Serialize<T>(T payload)
    {
        var writer = new ArrayBufferWriter<byte>();
        Serialize(payload, writer);
        return writer.WrittenSpan.ToArray();
    }

    public void Serialize<T>(T payload, IBufferWriter<byte> writer)
    {
        // The header byte depends on the body size, so serialize into per-thread scratch first.
        var scratch = RentScratch();
        MessagePackSerializer.Serialize(scratch, payload, _plain);
        WriteFramed(new ReadOnlySequence<byte>(scratch.WrittenMemory), writer);
        ReturnScratch(scratch);
    }

    public byte[] Serialize(object message, Type type)
    {
        var writer = new ArrayBufferWriter<byte>();
        var scratch = RentScratch();
        MessagePackSerializer.Serialize(type, scratch, message, _plain);
        WriteFramed(new ReadOnlySequence<byte>(scratch.WrittenMemory), writer);
        ReturnScratch(scratch);
        return writer.WrittenSpan.ToArray();
    }

    // One scratch buffer per thread. Serializing never re-enters this serializer, so a thread uses it once at a time.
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

    private void WriteFramed(ReadOnlySequence<byte> body, IBufferWriter<byte> writer)
    {
        var compress = body.Length >= _lz4MinBytes;
        FillHeader(writer.GetSpan(HeaderLength), compress);
        writer.Advance(HeaderLength);
        if (compress)
            MessagePackSerializer.Serialize(writer, new RawBody(body), _compressRaw);
        else
            foreach (var segment in body) writer.Write(segment.Span);
    }

    private static void FillHeader(Span<byte> header, bool compressed)
    {
        Magic.CopyTo(header);
        header[8] = 1;
        header[9] = compressed ? (byte)1 : (byte)0;
    }

    private readonly record struct RawBody(ReadOnlySequence<byte> Bytes);

    // Copies already serialized MessagePack bytes as-is so the LZ4 options can compress them.
    private sealed class RawBodyFormatter : IMessagePackFormatter<RawBody>
    {
        public static readonly RawBodyFormatter Instance = new();
        public void Serialize(ref MessagePackWriter writer, RawBody value, MessagePackSerializerOptions options)
        {
            foreach (var segment in value.Bytes) writer.WriteRaw(segment.Span);
        }
        public RawBody Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options) => throw new NotSupportedException();
    }

    public object? Deserialize(ReadOnlySpan<byte> data, Type type) => DeserializeMemory(data.ToArray(), type);
    public object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type)
    {
        if (!data.Span.StartsWith(Magic))
        {
            if (_legacy is not null) return _legacy.DeserializeMemory(data, type);
            ThrowInvalidData("Unmarked outbox payload; configure its original legacy serializer.");
        }
        if (data.Length < HeaderLength || data.Span[8] != 1 || data.Span[9] > 1)
            ThrowInvalidData("Unsupported or truncated outbox MessagePack header.");
        return MessagePackSerializer.Deserialize(type, data[HeaderLength..], data.Span[9] == 1 ? _compressed : _plain);
    }
}

public static class MessagePackOutboxServiceCollectionExtensions
{
    /// <summary>Registers the direct RabbitMQ default: versioned MessagePack/LZ4 for public POCOs, with legacy JSON decoding.</summary>
    /// <remarks>First serializer registration wins. Pass the resolved serializer to the RabbitMQ publisher options as well.</remarks>
    public static IServiceCollection AddRabbitMqOutboxSerializer(this IServiceCollection services,
        bool useLz4 = false, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null,
        int lz4MinBytes = MessagePackOutboxSerializer.DefaultLz4MinBytes)
    {
        services.TryAddSingleton<IOutboxSerializer>(MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4, legacySerializer, options, lz4MinBytes));
        return services;
    }

    public static IServiceCollection AddMessagePackOutboxSerializer(this IServiceCollection services,
        bool useLz4 = false, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null,
        int lz4MinBytes = MessagePackOutboxSerializer.DefaultLz4MinBytes)
    {
        services.TryAddSingleton<IOutboxSerializer>(new MessagePackOutboxSerializer(useLz4, legacySerializer, options, lz4MinBytes));
        return services;
    }
}
