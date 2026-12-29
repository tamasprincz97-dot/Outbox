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
    /// Creates a serializer that stores a message as MassTransit 8.5 writes it, for consumers and other readers of a native
    /// producer's queue. Nothing uses it unless an application registers it, for every type or with
    /// <c>AddOutboxSerializers(defaultSerializer, s => s.For&lt;T&gt;(...))</c> for some.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>The JSON is camelCase with letters outside ASCII as they are, <see cref="decimal"/> is text at every depth (other
    /// numbers and enums stay numbers), and a member of an interface type is written with every member of its object.
    /// A naming policy, an encoder or a converter in <paramref name="options"/> stays as it is set there.</item>
    /// <item>The correlation id follows MassTransit's rule: <see cref="OutboxPublishOptions.CorrelationId"/>, else the message's
    /// <see cref="IOutboxCorrelated"/>, else a rule of <see cref="CorrelateBy{T}"/>, else <c>CorrelatedBy&lt;Guid&gt;</c>, else the first property of
    /// type <see cref="Guid"/> or <c>Guid?</c> named CorrelationId, EventId or CommandId, in any case. The property is chosen once
    /// per type; when it holds no id, the message has none.</item>
    /// <item>A message published while <c>InboxFilter</c>, <c>InboxConsumer</c> or <c>InboxBatchConsumer</c> handles another one
    /// takes over its conversation id and its headers, and has its correlation id, else its request id, as the initiator.</item>
    /// </list>
    /// Such rows hold metadata of version 2, so every dispatcher of the database must know that version first. On the dispatcher's
    /// side the type's wire format gets <see cref="MassTransitWireFormat.NativeContent"/>.
    /// </remarks>
    public static SystemTextJsonOutboxSerializer CreateMassTransit(JsonSerializerOptions? options = null) =>
        new(MassTransitContent.Options(options)) { IsMassTransit = true };

    /// <summary>
    /// The correlation id of <typeparamref name="T"/>, for an application that gave MassTransit a rule of its own (for example
    /// <c>MessageCorrelation.UseCorrelationId</c>). Register the same rule here, before the first message is published. The type
    /// must match exactly. A rule that returns null or an empty id means that the message has none.
    /// </summary>
    /// <exception cref="InvalidOperationException">The serializer was not made by <see cref="CreateMassTransit"/>.</exception>
    public SystemTextJsonOutboxSerializer CorrelateBy<T>(Func<T, Guid?> rule) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!IsMassTransit)
            ThrowHelper.ThrowInvalidOperationException("Only a serializer made by CreateMassTransit reads a correlation id from the message.");
        _correlation[typeof(T)] = message => rule((T)message);
        return this;
    }

    /// <summary>Made by <see cref="CreateMassTransit"/>.</summary>
    internal bool IsMassTransit { get; private init; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<object, Guid?>> _correlation = new();

    /// <summary>The correlation id that MassTransit gives <paramref name="message"/>.</summary>
    internal Guid? CorrelationOf(object message) => _correlation.TryGetValue(message.GetType(), out var rule)
        ? rule(message) is { } id && id != Guid.Empty ? id : null
        : MassTransitContent.CorrelationOf(message);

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
