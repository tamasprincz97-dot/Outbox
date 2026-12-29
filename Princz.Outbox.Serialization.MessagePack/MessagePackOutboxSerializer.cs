using System.Buffers;
using System.Text.Json;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace Princz.Outbox.Serialization.MessagePack;

/// <summary>Which formatters write Guid, decimal and DateTime.</summary>
public enum MessagePackOutboxResolver
{
    /// <summary>The options' resolver (StandardResolver, with its source-generated formatters, by default). Stored as
    /// <see cref="OutboxContentFormat.MessagePack"/>: any MessagePack reader decodes it.</summary>
    Standard,
    /// <summary>NativeGuidResolver, NativeDecimalResolver and NativeDateTimeResolver ahead of the options' resolver: smaller and
    /// faster, but the bytes are .NET memory layouts, so only a .NET reader on a little-endian machine decodes them. Stored as
    /// <see cref="OutboxContentFormat.MessagePackNative"/>.</summary>
    Native,
}

/// <summary>Plain MessagePack by default; with <c>useLz4</c>, LZ4 block arrays for payloads of at least <c>lz4MinBytes</c>.</summary>
/// <remarks>
/// The body is plain MessagePack (or an Lz4BlockArray extension) that any MessagePack reader understands: the format and the
/// compression live in the row's <c>content_format</c> and <c>content_encoding</c> columns. Rows of another format (for example
/// rows still pending when the application switched serializers) go to <c>legacySerializer</c>.
/// </remarks>
public sealed class MessagePackOutboxSerializer : IOutboxSerializer
{
    /// <summary>The content type of standard MessagePack content (<see cref="OutboxContentTypes.MessagePack"/>).</summary>
    public const string ContentType = OutboxContentTypes.MessagePack;
    /// <summary>Below this size LZ4 costs more CPU than it saves on the wire.</summary>
    public const int DefaultLz4MinBytes = 1024;
    // The default scratch pool does not retain large UTF-8 size hints.
    private static readonly MessagePackSerializerOptions RabbitMqDefaults = ContractlessStandardResolver.Options
        .WithPool(new SequencePool(Environment.ProcessorCount * 2, ArrayPool<byte>.Shared));
    private readonly MessagePackSerializerOptions _plain;
    private readonly MessagePackSerializerOptions _compressed;
    // Readers of the other resolver's rows: a serializer reads both MessagePack formats.
    private readonly MessagePackSerializerOptions _otherPlain;
    private readonly MessagePackSerializerOptions _otherCompressed;
    // Compresses an already serialized body, so large payloads are serialized only once.
    private readonly MessagePackSerializerOptions _compressRaw;
    private readonly IOutboxSerializer? _legacy;
    private readonly long _lz4MinBytes;

    /// <summary>
    /// Creates the serializer. With <paramref name="useLz4"/>, payloads of at least <paramref name="lz4MinBytes"/> are stored as
    /// LZ4 block arrays; rows of another format go to <paramref name="legacySerializer"/>.
    /// </summary>
    public MessagePackOutboxSerializer(bool useLz4 = false, IOutboxSerializer? legacySerializer = null,
        MessagePackSerializerOptions? options = null, int lz4MinBytes = DefaultLz4MinBytes,
        MessagePackOutboxResolver resolver = MessagePackOutboxResolver.Standard)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lz4MinBytes);
        var standard = (options ?? MessagePackSerializerOptions.Standard).WithSecurity(MessagePackSecurity.UntrustedData);
        var native = standard.WithResolver(CompositeResolver.Create(NativeGuidResolver.Instance, NativeDecimalResolver.Instance,
            NativeDateTimeResolver.Instance, standard.Resolver));
        var (selected, other) = resolver == MessagePackOutboxResolver.Native ? (native, standard) : (standard, native);
        Format = resolver == MessagePackOutboxResolver.Native ? OutboxContentFormat.MessagePackNative : OutboxContentFormat.MessagePack;
        _plain = selected.WithCompression(MessagePackCompression.None);
        _compressed = selected.WithCompression(MessagePackCompression.Lz4BlockArray);
        _otherPlain = other.WithCompression(MessagePackCompression.None);
        _otherCompressed = other.WithCompression(MessagePackCompression.Lz4BlockArray);
        _compressRaw = _compressed.WithResolver(CompositeResolver.Create(new IMessagePackFormatter[] { RawBodyFormatter.Instance }, Array.Empty<IFormatterResolver>()));
        _lz4MinBytes = useLz4 ? lz4MinBytes : long.MaxValue;
        _legacy = legacySerializer;
    }

    /// <summary>Creates the direct RabbitMQ default: pooled MessagePack (LZ4 only with <paramref name="useLz4"/>, from
    /// <paramref name="lz4MinBytes"/> bytes), public POCO support and JSON decoding of rows another serializer wrote.</summary>
    /// <remarks>Supply the original legacy serializer for custom JSON settings. Explicit MessagePack options, including their pool, are preserved.</remarks>
    public static MessagePackOutboxSerializer CreateRabbitMqDefault(bool useLz4 = false,
        IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null, int lz4MinBytes = DefaultLz4MinBytes,
        MessagePackOutboxResolver resolver = MessagePackOutboxResolver.Standard)
        => new(useLz4,
            legacySerializer ?? new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            options ?? RabbitMqDefaults, lz4MinBytes, resolver);

    /// <summary><see cref="OutboxContentFormat.MessagePack"/>, or <see cref="OutboxContentFormat.MessagePackNative"/> with the native resolver.</summary>
    public OutboxContentFormat Format { get; }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn, System.Diagnostics.StackTraceHidden]
    private static void ThrowInvalidData(string message) => throw new InvalidDataException(message);

    /// <summary>Known formats map through <see cref="OutboxContentTypes"/>; a custom format through the legacy serializer.</summary>
    public string GetContentType(OutboxContentFormat format) =>
        OutboxContentTypes.ContentType(format) ?? _legacy?.GetContentType(format) ?? OutboxContentTypes.OctetStream;

#pragma warning disable S927, CA1725 // Public parameter names: renaming them to the interface's would break callers that name arguments.
    /// <inheritdoc />
    public OutboxSerializedContent Serialize<T>(T payload)
    {
        // The row is written into per-thread output scratch and copied out once: the result is the only array allocated.
        var output = Rent(ref t_output);
        try
        {
            var encoding = Serialize(payload, output);
            return new(output.WrittenSpan.ToArray(), encoding);
        }
        finally { Return(ref t_output, output); }
    }

    /// <inheritdoc />
    public OutboxContentEncoding Serialize<T>(T payload, IBufferWriter<byte> writer)
#pragma warning restore S927, CA1725
    {
        if (_lz4MinBytes == long.MaxValue)
        {
            MessagePackSerializer.Serialize(writer, payload, _plain);
            return OutboxContentEncoding.None;
        }
        // Compression depends on the body size, so serialize into per-thread scratch first.
        var scratch = Rent(ref t_scratch);
        try
        {
            MessagePackSerializer.Serialize(scratch, payload, _plain);
            return WriteBody(new ReadOnlySequence<byte>(scratch.WrittenMemory), writer);
        }
        finally { Return(ref t_scratch, scratch); }
    }

    /// <inheritdoc />
    public OutboxSerializedContent Serialize(object message, Type type)
    {
        var output = Rent(ref t_output);
        try
        {
            var encoding = Serialize(message, type, output);
            return new(output.WrittenSpan.ToArray(), encoding);
        }
        finally { Return(ref t_output, output); }
    }

    /// <inheritdoc />
    public OutboxContentEncoding Serialize(object message, Type type, IBufferWriter<byte> bufferWriter)
    {
        if (_lz4MinBytes == long.MaxValue)
        {
            MessagePackSerializer.Serialize(type, bufferWriter, message, _plain);
            return OutboxContentEncoding.None;
        }
        var scratch = Rent(ref t_scratch);
        try
        {
            MessagePackSerializer.Serialize(type, scratch, message, _plain);
            return WriteBody(new ReadOnlySequence<byte>(scratch.WrittenMemory), bufferWriter);
        }
        finally { Return(ref t_scratch, scratch); }
    }

    // Per-thread buffers: the plain body (scratch) and the row the array overloads copy out (output). Serializing never
    // re-enters this serializer; if it did, a rented slot is empty and the nested call gets a fresh buffer.
    [ThreadStatic] private static ArrayBufferWriter<byte>? t_scratch;
    [ThreadStatic] private static ArrayBufferWriter<byte>? t_output;
    private const int RetainedScratchBytes = 1 << 20;

    private static ArrayBufferWriter<byte> Rent(ref ArrayBufferWriter<byte>? slot)
    {
        var buffer = slot ?? new ArrayBufferWriter<byte>(4096);
        slot = null;
        return buffer;
    }

    private static void Return(ref ArrayBufferWriter<byte>? slot, ArrayBufferWriter<byte> buffer)
    {
        // An oversized buffer is dropped rather than kept for the thread's lifetime.
        if (buffer.Capacity > RetainedScratchBytes) return;
        buffer.ResetWrittenCount();
        slot = buffer;
    }

    private OutboxContentEncoding WriteBody(ReadOnlySequence<byte> body, IBufferWriter<byte> writer)
    {
        if (body.Length >= _lz4MinBytes)
        {
            MessagePackSerializer.Serialize(writer, new RawBody(body), _compressRaw);
            return OutboxContentEncoding.MessagePackLz4BlockArray;
        }
        foreach (var segment in body) writer.Write(segment.Span);
        return OutboxContentEncoding.None;
    }

    internal readonly record struct RawBody(ReadOnlySequence<byte> Bytes);

    // Copies already serialized MessagePack bytes as-is, so the LZ4 options can compress them and decompress them again.
    internal sealed class RawBodyFormatter : IMessagePackFormatter<RawBody>
    {
        public static readonly RawBodyFormatter Instance = new();
        public void Serialize(ref MessagePackWriter writer, RawBody value, MessagePackSerializerOptions options)
        {
            foreach (var segment in value.Bytes) writer.WriteRaw(segment.Span);
        }
        // Copied: the reader's memory goes back to a pool.
        public RawBody Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options) => new(new(reader.ReadRaw().ToArray()));
    }

    /// <inheritdoc />
    public bool TryDecompress(ReadOnlyMemory<byte> data, OutboxContentEncoding encoding, out ReadOnlyMemory<byte> plain)
    {
        plain = data;
        if (encoding == OutboxContentEncoding.MessagePackLz4BlockArray)
        {
            try { plain = MessagePackSerializer.Deserialize<RawBody>(data, _compressRaw).Bytes.First; }
            catch (MessagePackSerializationException e) { throw new InvalidDataException("The LZ4 content is corrupt.", e); }
            return true;
        }
        return encoding == OutboxContentEncoding.None;
    }

    /// <inheritdoc />
    public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding) =>
        DeserializeMemory(data.ToArray(), type, format, encoding);

    /// <inheritdoc />
    public object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
    {
        if (format is OutboxContentFormat.MessagePack or OutboxContentFormat.MessagePackNative)
        {
            if (encoding is not (OutboxContentEncoding.None or OutboxContentEncoding.MessagePackLz4BlockArray))
                ThrowInvalidData($"Unsupported MessagePack content encoding {encoding}.");
            var own = format == Format;
            return MessagePackSerializer.Deserialize(type, data, encoding == OutboxContentEncoding.None
                ? own ? _plain : _otherPlain
                : own ? _compressed : _otherCompressed);
        }
        if (_legacy is not null) return _legacy.DeserializeMemory(data, type, format, encoding);
        ThrowInvalidData($"Content stored as {format} needs a legacy serializer for that format.");
        return null;
    }
}

/// <summary>Registration of the MessagePack serializer (Princz.Outbox.Serialization.MessagePack).</summary>
public static class MessagePackOutboxServiceCollectionExtensions
{
    /// <summary>Registers the direct RabbitMQ default: MessagePack for public POCOs (LZ4 only with <paramref name="useLz4"/>,
    /// from <paramref name="lz4MinBytes"/> bytes), with legacy JSON decoding.</summary>
    /// <remarks>Pass the resolved serializer to the RabbitMQ publisher options as well.</remarks>
    /// <exception cref="InvalidOperationException">Another <see cref="IOutboxSerializer"/> is already registered.</exception>
    public static IServiceCollection AddRabbitMqOutboxSerializer(this IServiceCollection services,
        bool useLz4 = false, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null,
        int lz4MinBytes = MessagePackOutboxSerializer.DefaultLz4MinBytes, MessagePackOutboxResolver resolver = MessagePackOutboxResolver.Standard)
    {
        return AddSerializer(services, MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4, legacySerializer, options, lz4MinBytes, resolver));
    }

    /// <summary>Registers <see cref="MessagePackOutboxSerializer"/> with the given settings.</summary>
    /// <exception cref="InvalidOperationException">Another <see cref="IOutboxSerializer"/> is already registered.</exception>
    public static IServiceCollection AddMessagePackOutboxSerializer(this IServiceCollection services,
        bool useLz4 = false, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null,
        int lz4MinBytes = MessagePackOutboxSerializer.DefaultLz4MinBytes, MessagePackOutboxResolver resolver = MessagePackOutboxResolver.Standard)
    {
        return AddSerializer(services, new MessagePackOutboxSerializer(useLz4, legacySerializer, options, lz4MinBytes, resolver));
    }

    // The outbox resolves one unkeyed serializer, so a second one would be ignored and the writers would store the first
    // one's format. A keyed serializer is the application's own.
    private static IServiceCollection AddSerializer(IServiceCollection services, IOutboxSerializer serializer)
    {
        if (services.Any(static d => d.ServiceType == typeof(IOutboxSerializer) && !d.IsKeyedService))
        {
            throw new InvalidOperationException($"An {nameof(IOutboxSerializer)} is already registered. Register one serializer, " +
                "or call AddOutboxSerializers instead of the serializer registrations to give a type a serializer of its own.");
        }
        services.AddSingleton(serializer);
        return services;
    }
}
