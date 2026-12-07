using System.Buffers;
using CommunityToolkit.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Princz.Outbox;

public sealed class SystemTextJsonOutboxSerializer : IOutboxSerializer
{
    public const string ContentType = OutboxContentTypes.Json;
    public OutboxContentFormat Format => OutboxContentFormat.Json;

    /// <summary>Creates a JSON serializer using one or more generated contexts supplied at startup.</summary>
    /// <remarks>
    /// Contexts are checked in order before the input options' resolver. If no resolver was supplied, reflection handles
    /// unlisted types when the application enables it. The contexts must generate metadata for deserialization.
    /// </remarks>
    public static SystemTextJsonOutboxSerializer CreateSourceGenerated(JsonSerializerOptions options,
        params JsonSerializerContext[] contexts)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(contexts);
        if (contexts.Length == 0)
            throw new ArgumentException("Supply at least one source-generated JSON context.", nameof(contexts));

        var configured = new JsonSerializerOptions(options);
        if (configured.TypeInfoResolver is null && JsonSerializer.IsReflectionEnabledByDefault)
            configured.TypeInfoResolver = new DefaultJsonTypeInfoResolver();

        for (var index = contexts.Length - 1; index >= 0; index--)
        {
            var context = contexts[index];
            ArgumentNullException.ThrowIfNull(context, nameof(contexts));
            configured.TypeInfoResolverChain.Insert(0, context);
        }

        configured.MakeReadOnly();
        return new SystemTextJsonOutboxSerializer(configured);
    }

    /// <summary>
    /// Creates a JSON serializer with a read-only copy of <paramref name="jsonSerializerOptions"/>, taken now: a later change
    /// to the caller's instance does not reach it. Options that are already read-only are used as they are.
    /// </summary>
    /// <exception cref="InvalidOperationException">The options have no type resolver and reflection is disabled.</exception>
    public SystemTextJsonOutboxSerializer(JsonSerializerOptions jsonSerializerOptions)
    {
        ArgumentNullException.ThrowIfNull(jsonSerializerOptions);
        // Both write paths read these options, so neither may see a change the other does not.
        if (!jsonSerializerOptions.IsReadOnly)
        {
            jsonSerializerOptions = new JsonSerializerOptions(jsonSerializerOptions);
            jsonSerializerOptions.MakeReadOnly(populateMissingResolver: true);
        }
        _options = jsonSerializerOptions;
        // The writer's options win over the serializer options for escaping and indentation, so they come from them: the
        // buffer path then writes the same bytes as SerializeToUtf8Bytes.
        _writerOptions = new JsonWriterOptions
        {
            Encoder = _options.Encoder,
            Indented = _options.WriteIndented,
            IndentCharacter = _options.IndentCharacter,
            IndentSize = _options.IndentSize,
            NewLine = _options.NewLine,
            MaxDepth = _options.MaxDepth,
            SkipValidation = true,
        };
    }

    private readonly JsonSerializerOptions _options;

    /// <summary>The options it serializes with, for the wire formats' start-up check.</summary>
    internal JsonSerializerOptions Options => _options;

    private readonly JsonWriterOptions _writerOptions;

    // One parked writer per thread, with the key of the instance whose options it carries; a call on another instance makes
    // its own. The key, not the instance, so the slot does not keep a serializer (and its options' converters) alive.
    // A call takes the writer out of the slot, so a converter that re-enters the serializer gets a writer of its own.
    // ponytail: one slot per thread, so threads that alternate between instances create a writer per switch.
    [ThreadStatic] private static Utf8JsonWriter? t_writer;
    [ThreadStatic] private static object? t_owner;
    private readonly object _slotKey = new();

    public object? Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)
    {
        if (format != OutboxContentFormat.Json || encoding != OutboxContentEncoding.None)
            ThrowHelper.ThrowInvalidDataException($"The JSON serializer cannot read content stored as {format}/{encoding}.");
        return JsonSerializer.Deserialize(data, type, _options);
    }

    public OutboxSerializedContent Serialize<T>(T outboxMessagePayload)
    {
        return new(JsonSerializer.SerializeToUtf8Bytes(outboxMessagePayload, _options), OutboxContentEncoding.None);
    }

    public OutboxContentEncoding Serialize<T>(T outboxMessagePayload, IBufferWriter<byte> bufferWriter)
    {
        var jsonWriter = Rent(bufferWriter);
        try
        {
            JsonSerializer.Serialize(jsonWriter, outboxMessagePayload, _options);
        }
        finally
        {
            Return(jsonWriter);
        }
        return OutboxContentEncoding.None;
    }

    public OutboxSerializedContent Serialize(object message, Type type)
    {
        return new(JsonSerializer.SerializeToUtf8Bytes(message, type, _options), OutboxContentEncoding.None);
    }

    public OutboxContentEncoding Serialize(object message, Type type, IBufferWriter<byte> bufferWriter)
    {
        var jsonWriter = Rent(bufferWriter);
        try
        {
            JsonSerializer.Serialize(jsonWriter, message, type, _options);
        }
        finally
        {
            Return(jsonWriter);
        }
        return OutboxContentEncoding.None;
    }

    private Utf8JsonWriter Rent(IBufferWriter<byte> destination)
    {
        var writer = t_writer;
        if (writer is null || !ReferenceEquals(t_owner, _slotKey)) return new Utf8JsonWriter(destination, _writerOptions);
        t_writer = null;
        writer.Reset(destination);
        return writer;
    }

    private void Return(Utf8JsonWriter writer)
    {
        // Release the caller's destination and discard any partial converter state; a writer a converter disposed is dropped.
        try
        {
            writer.Reset(ParkingBuffer.Instance);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        t_owner = _slotKey;
        t_writer = writer;
    }

    private sealed class ParkingBuffer : IBufferWriter<byte>
    {
        public static readonly ParkingBuffer Instance = new();
        public void Advance(int count) => ThrowHelper.ThrowInvalidOperationException("The parked JSON writer cannot be written to.");
        public Memory<byte> GetMemory(int sizeHint = 0) => ThrowHelper.ThrowInvalidOperationException<Memory<byte>>("The parked JSON writer cannot be written to.");
        public Span<byte> GetSpan(int sizeHint = 0)
        {
            ThrowHelper.ThrowInvalidOperationException("The parked JSON writer cannot be written to.");
            return default;
        }
    }
}
