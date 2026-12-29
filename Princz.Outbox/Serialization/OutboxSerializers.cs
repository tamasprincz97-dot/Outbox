using System.Buffers;
using System.Collections.Frozen;
using CommunityToolkit.Diagnostics;

namespace Princz.Outbox;

/// <summary>The per-type serializers of an <see cref="OutboxSerializers"/>.</summary>
public sealed class OutboxSerializersBuilder
{
    internal readonly Dictionary<Type, IOutboxSerializer> Overrides = [];

    /// <summary>Writes <typeparamref name="T"/> with <paramref name="serializer"/> instead of the default serializer.</summary>
    public OutboxSerializersBuilder For<T>(IOutboxSerializer serializer) => For(typeof(T), serializer);

    /// <summary>Writes <paramref name="messageType"/> with <paramref name="serializer"/> instead of the default serializer.</summary>
    public OutboxSerializersBuilder For(Type messageType, IOutboxSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(serializer);
        if (serializer is IOutboxSerializerSelector)
            ThrowHelper.ThrowArgumentException(nameof(serializer), $"The serializer for {messageType} is itself a selector; register its types here instead.");
        if (!Overrides.TryAdd(messageType, serializer))
            ThrowHelper.ThrowArgumentException(nameof(messageType), $"{messageType} already has a serializer.");
        return this;
    }
}

/// <summary>
/// A default serializer plus per-type serializers. Writers store each row with the format of the serializer its type
/// resolves to (<see cref="IOutboxSerializerSelector"/>); readers pick a serializer by the row's stored format, the
/// type's own first, then any other of that format when the first cannot read the row's encoding.
/// </summary>
/// <remarks>
/// The plain <c>Serialize</c> methods throw for a type with its own serializer: a writer that did not ask the selector
/// would store that type's bytes under the default's <see cref="Format"/>, mislabelling its rows. This is the outermost
/// serializer: wrap a type's serializer (zstd, for example), never this one.
/// </remarks>
public sealed class OutboxSerializers : IOutboxSerializer, IOutboxSerializerSelector
{
    private readonly IOutboxSerializer _default;
    private readonly FrozenDictionary<Type, IOutboxSerializer> _overrides;
    // Default first, then each distinct override in registration order: the order in which a read looks for the row's format.
    private readonly IOutboxSerializer[] _readers;

    public OutboxSerializers(IOutboxSerializer defaultSerializer, Action<OutboxSerializersBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(defaultSerializer);
        ArgumentNullException.ThrowIfNull(configure);
        if (defaultSerializer is IOutboxSerializerSelector)
            ThrowHelper.ThrowArgumentException(nameof(defaultSerializer), "The default serializer is itself a selector.");
        var builder = new OutboxSerializersBuilder();
        configure(builder);
        _default = defaultSerializer;
        _overrides = builder.Overrides.ToFrozenDictionary();
        _readers = [defaultSerializer, .. builder.Overrides.Values.Distinct().Where(s => !ReferenceEquals(s, defaultSerializer))];
    }

    /// <summary>The default serializer's format.</summary>
    public OutboxContentFormat Format => _default.Format;

    public IOutboxSerializer For(Type messageType) => _overrides.GetValueOrDefault(messageType, _default);

    public string GetContentType(OutboxContentFormat format) => (Writer(format) ?? _default).GetContentType(format);

    public OutboxSerializedContent Serialize<T>(T outboxMessagePayload) => Plain(typeof(T)).Serialize(outboxMessagePayload);

    public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter) =>
        Plain(typeof(T)).Serialize(outboxMessagePayload, bufferWriter);

    public OutboxSerializedContent Serialize(object message, Type type) => Plain(type).Serialize(message, type);

    public OutboxContentEncoding Serialize(object message, Type type, IBufferWriter<byte> bufferWriter) =>
        Plain(type).Serialize(message, type, bufferWriter);

    // Two serializers can write one format (plain and compressed JSON), and a type moved from one to the other still has rows
    // of the older one. A reader says it cannot read a row with InvalidDataException, so the others of that format are asked
    // before the first refusal is reported.
    public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
    {
        var first = Reader(type, format);
        try { return first.Deserialize(data, type, format, encoding); }
        catch (InvalidDataException)
        {
            foreach (var other in _readers)
            {
                if (ReferenceEquals(other, first) || other.Format != format) continue;
                try { return other.Deserialize(data, type, format, encoding); }
                catch (InvalidDataException) { }
            }
            throw;
        }
    }

    public object? DeserializeMemory(ReadOnlyMemory<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
    {
        var first = Reader(type, format);
        try { return first.DeserializeMemory(data, type, format, encoding); }
        catch (InvalidDataException)
        {
            foreach (var other in _readers)
            {
                if (ReferenceEquals(other, first) || other.Format != format) continue;
                try { return other.DeserializeMemory(data, type, format, encoding); }
                catch (InvalidDataException) { }
            }
            throw;
        }
    }

    /// <summary>Asks each serializer: a type that moved from one to another still has rows of the older one.</summary>
    public bool TryDecompress(ReadOnlyMemory<byte> data, OutboxContentEncoding encoding, out ReadOnlyMemory<byte> plain)
    {
        foreach (var reader in _readers)
        {
            try { if (reader.TryDecompress(data, encoding, out plain)) return true; }
            catch (InvalidDataException) { }
        }
        plain = default;
        return false;
    }

    private IOutboxSerializer Plain(Type type)
    {
        if (_overrides.ContainsKey(type))
            ThrowHelper.ThrowInvalidOperationException($"{type} has its own serializer, so its rows need its format. Resolve the " +
                $"serializer with {nameof(IOutboxSerializerSelector)}.{nameof(For)} (or {nameof(OutboxSerializerSelection)}.{nameof(OutboxSerializerSelection.For)}) and serialize with that.");
        return _default;
    }

    private IOutboxSerializer Reader(Type type, OutboxContentFormat format)
    {
        var own = For(type);
        if (own.Format == format) return own;
        return Writer(format) ?? ThrowHelper.ThrowInvalidDataException<IOutboxSerializer>(
            $"No registered serializer writes {format}, so content of {type} stored in it cannot be read.");
    }

    private IOutboxSerializer? Writer(OutboxContentFormat format)
    {
        foreach (var serializer in _readers)
            if (serializer.Format == format) return serializer;
        return null;
    }
}
