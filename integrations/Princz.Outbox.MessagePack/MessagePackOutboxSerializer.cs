using System.Buffers;
using System.Text.Json;
using MessagePack;
using MessagePack.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Serialization.MessagePack;

/// <summary>Versioned MessagePack with optional LZ4. Unmarked existing rows require their original serializer as a fallback.</summary>
public sealed class MessagePackOutboxSerializer : IOutboxSerializer
{
    public const string ContentType = "application/vnd.princz.outbox.messagepack";
    private static ReadOnlySpan<byte> Magic => "PBOXMPK\0"u8;
    private const int HeaderLength = 10;
    private static readonly ObjectPool<ArrayBufferWriter<byte>> Writers =
        new DefaultObjectPool<ArrayBufferWriter<byte>>(new WriterPolicy());
    // The default scratch pool does not retain large UTF-8 size hints.
    private static readonly MessagePackSerializerOptions RabbitMqDefaults = ContractlessStandardResolver.Options
        .WithPool(new SequencePool(Environment.ProcessorCount * 2, ArrayPool<byte>.Shared));
    private readonly MessagePackSerializerOptions _plain;
    private readonly MessagePackSerializerOptions _compressed;
    private readonly IOutboxSerializer? _legacy;
    private readonly bool _useCompression;

    public MessagePackOutboxSerializer(bool useLz4 = true, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null)
    {
        var selected = (options ?? MessagePackSerializerOptions.Standard).WithSecurity(MessagePackSecurity.UntrustedData);
        _plain = selected.WithCompression(MessagePackCompression.None);
        _compressed = selected.WithCompression(MessagePackCompression.Lz4BlockArray);
        _useCompression = useLz4;
        _legacy = legacySerializer;
    }

    /// <summary>Creates the direct RabbitMQ default with pooled MessagePack/LZ4, public POCO support and legacy JSON decoding.</summary>
    /// <remarks>Supply the original legacy serializer for custom JSON settings. Explicit MessagePack options, including their pool, are preserved.</remarks>
    public static MessagePackOutboxSerializer CreateRabbitMqDefault(bool useLz4 = true,
        IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null)
        => new(useLz4,
            legacySerializer ?? new SystemTextJsonOutboxSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            options ?? RabbitMqDefaults);

    [System.Diagnostics.CodeAnalysis.DoesNotReturn, System.Diagnostics.StackTraceHidden]
    private static void ThrowInvalidData(string message) => throw new InvalidDataException(message);

    private MessagePackSerializerOptions WriteOptions => _useCompression ? _compressed : _plain;
    public string GetContentType(ReadOnlySpan<byte> data) => data.StartsWith(Magic)
        ? ContentType
        : _legacy?.GetContentType(data) ?? "application/octet-stream";

    public byte[] Serialize<T>(T payload)
    {
        var writer = Writers.Get();
        try
        {
            Serialize(payload, writer);
            return writer.WrittenSpan.ToArray();
        }
        finally { Writers.Return(writer); }
    }

    public void Serialize<T>(T payload, IBufferWriter<byte> writer)
    {
        WriteHeader(writer);
        MessagePackSerializer.Serialize(writer, payload, WriteOptions);
    }

    public byte[] Serialize(object message, Type type)
    {
        var writer = Writers.Get();
        try
        {
            WriteHeader(writer);
            MessagePackSerializer.Serialize(type, writer, message, WriteOptions);
            return writer.WrittenSpan.ToArray();
        }
        finally { Writers.Return(writer); }
    }

    private void WriteHeader(IBufferWriter<byte> writer)
    {
        var header = writer.GetSpan(HeaderLength);
        Magic.CopyTo(header);
        header[8] = 1;
        header[9] = _useCompression ? (byte)1 : (byte)0;
        writer.Advance(HeaderLength);
    }

    private sealed class WriterPolicy : PooledObjectPolicy<ArrayBufferWriter<byte>>
    {
        public override ArrayBufferWriter<byte> Create() => new();

        public override bool Return(ArrayBufferWriter<byte> writer)
        {
            if (writer.Capacity > 64 * 1024)
                return false;
            writer.Clear();
            return true;
        }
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
        bool useLz4 = true, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null)
    {
        services.TryAddSingleton<IOutboxSerializer>(MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4, legacySerializer, options));
        return services;
    }

    public static IServiceCollection AddMessagePackOutboxSerializer(this IServiceCollection services,
        bool useLz4 = true, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null)
    {
        services.TryAddSingleton<IOutboxSerializer>(new MessagePackOutboxSerializer(useLz4, legacySerializer, options));
        return services;
    }
}
