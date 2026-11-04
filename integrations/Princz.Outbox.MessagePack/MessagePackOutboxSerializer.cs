using System.Buffers;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Princz.Outbox.Serialization.MessagePack;

/// <summary>Versioned MessagePack with optional LZ4. Unmarked existing rows require their original serializer as a fallback.</summary>
public sealed class MessagePackOutboxSerializer : IOutboxSerializer
{
    public const string ContentType = "application/vnd.princz.outbox.messagepack";
    private static ReadOnlySpan<byte> Magic => "PBOXMPK\0"u8;
    private const int HeaderLength = 10;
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

    private MessagePackSerializerOptions WriteOptions => _useCompression ? _compressed : _plain;
    public byte[] Serialize<T>(T payload)
    {
        var writer = new ArrayBufferWriter<byte>();
        Serialize(payload, writer);
        return writer.WrittenSpan.ToArray();
    }

    public void Serialize<T>(T payload, IBufferWriter<byte> writer)
    {
        FillHeader(writer.GetSpan(HeaderLength));
        writer.Advance(HeaderLength);
        MessagePackSerializer.Serialize(writer, payload, WriteOptions);
    }

    public byte[] Serialize(object message, Type type)
    {
        var payload = MessagePackSerializer.Serialize(type, message, WriteOptions);
        var result = new byte[HeaderLength + payload.Length];
        FillHeader(result);
        payload.CopyTo(result, HeaderLength);
        return result;
    }

    private void FillHeader(Span<byte> header)
    {
        Magic.CopyTo(header);
        header[8] = 1;
        header[9] = _useCompression ? (byte)1 : (byte)0;
    }

    public object? Deserialize(ReadOnlySpan<byte> data, Type type) => DeserializeMemory(data.ToArray(), type);
    public object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type)
    {
        if (!data.Span.StartsWith(Magic))
        {
            if (_legacy is not null) return _legacy.DeserializeMemory(data, type);
            throw new InvalidDataException("Unmarked outbox payload; configure its original legacy serializer.");
        }
        if (data.Length < HeaderLength || data.Span[8] != 1 || data.Span[9] > 1)
            throw new InvalidDataException("Unsupported or truncated outbox MessagePack header.");
        return MessagePackSerializer.Deserialize(type, data[HeaderLength..], data.Span[9] == 1 ? _compressed : _plain);
    }
}

public static class MessagePackOutboxServiceCollectionExtensions
{
    public static IServiceCollection AddMessagePackOutboxSerializer(this IServiceCollection services,
        bool useLz4 = true, IOutboxSerializer? legacySerializer = null, MessagePackSerializerOptions? options = null)
    {
        services.TryAddSingleton<IOutboxSerializer>(new MessagePackOutboxSerializer(useLz4, legacySerializer, options));
        return services;
    }
}
