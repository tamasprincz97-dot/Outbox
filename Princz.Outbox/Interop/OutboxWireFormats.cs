using CommunityToolkit.Diagnostics;
using System.Collections.Frozen;
using System.Reflection;

namespace Princz.Outbox;

/// <summary>
/// The wire formats of one outbox's message types: which types go to MassTransit or Wolverine consumers, where, and in which
/// shape. A type with no entry keeps the publisher's own format. Register every type before a publisher first reads the
/// registry; it freezes then, and a later registration throws.
/// </summary>
/// <remarks>
/// A type may have one MassTransit and one Wolverine registration. They merge into one message when their body, content
/// type and destination agree (MassTransit raw JSON with Wolverine native, or the MassTransit envelope with Wolverine's
/// <see cref="WolverineWireFormat.MassTransitInterop"/>); otherwise the second throws. Every built-in format needs the
/// type's rows stored as JSON, and all but that of a <see cref="MessageAttribute"/> with no encoding.
/// </remarks>
public sealed class OutboxWireFormats
{
    internal const string MassTransitContentType = "application/vnd.masstransit+json";

    private readonly Dictionary<Type, OutboxWireRegistration> _registrations = [];
    private readonly Lock _gate = new();
    private FrozenDictionary<Type, Resolved>? _resolved;

    /// <summary>Sends <typeparamref name="T"/> to MassTransit consumers: the envelope by default on RabbitMQ, the rider's raw
    /// JSON with headers on Kafka. MassTransit has no NATS transport.</summary>
    public OutboxWireFormats MassTransit<T>(Action<MassTransitWireFormat>? configure = null)
    {
        var format = new MassTransitWireFormat();
        configure?.Invoke(format);
        return Add(typeof(T), format.Build(typeof(T)));
    }

    /// <summary>Sends <typeparamref name="T"/> to Wolverine listeners: the stored JSON with Wolverine's type name by default.</summary>
    public OutboxWireFormats Wolverine<T>(Action<WolverineWireFormat>? configure = null)
    {
        var format = new WolverineWireFormat();
        configure?.Invoke(format);
        return Add(typeof(T), format.Build(typeof(T)));
    }

    /// <summary>
    /// Sends <paramref name="type"/> under the name of its <see cref="MessageAttribute"/>: that name is the AMQP <c>type</c> and the
    /// exchange, with an empty routing key. A type without an id gets one from the name, which every process computes alike; an id
    /// that was registered before stays.
    /// </summary>
    /// <remarks>The id is stored in every outbox row. So every process that writes or dispatches the type must have the same id for it:
    /// where one registers a number, all do, before this call.</remarks>
    /// <exception cref="InvalidOperationException">The type has no <see cref="MessageAttribute"/>, or another type has the same
    /// name, or a name with the same id.</exception>
    internal OutboxWireFormats Named(Type type) => Named(type, NameOf(type));

    internal static string NameOf(Type type) => type.GetCustomAttribute<MessageAttribute>(inherit: false)?.Name
        ?? ThrowHelper.ThrowInvalidOperationException<string>($"{type} has no name on the wire. Add [Message(\"orders.placed.v1\")] with a name that never changes.");

    /// <summary>As above, for a type whose name does not stand in an attribute of its own.</summary>
    internal OutboxWireFormats Named(Type type, string name)
    {
        lock (_gate)
        {
            // Apart from the ids, which two types with one name can both have already.
            foreach (var (other, registration) in _registrations)
                if (other != type && registration.Framework == OutboxWireRegistration.NamedFramework && registration.TypeName == name)
                    ThrowHelper.ThrowInvalidOperationException($"{type} and {other} both have the message name '{name}'. A name means one message.");
        }
        Add(type, new OutboxWireRegistration(OutboxWireRegistration.NamedFramework, null, null, name, [], [], [], null, null, new(Exchange: name), null));
        if (!MessageTypeHelper.IsRegistered(type)) MessageTypeHelper.Add(InboxConsumerId.Of(name), type);
        return this;
    }

    private OutboxWireFormats Add(Type type, OutboxWireRegistration registration)
    {
        lock (_gate)
        {
            if (_resolved is not null)
                ThrowHelper.ThrowInvalidOperationException($"The wire formats are in use by a publisher, so {type} cannot be registered now. Register every type before the publishers are created.");
            _registrations[type] = _registrations.TryGetValue(type, out var first) ? OutboxWireRegistration.Merge(type, first, registration) : registration;
        }
        return this;
    }

    private FrozenDictionary<Type, Resolved> ByType
    {
        get
        {
            if (Volatile.Read(ref _resolved) is { } resolved) return resolved;
            lock (_gate)
                return _resolved ??= _registrations.ToFrozenDictionary(r => r.Key, r => new Resolved(r.Key, r.Value));
        }
    }

    /// <summary>The registered types. Freezes the registry.</summary>
    internal IEnumerable<Type> Types => ByType.Keys;

    /// <summary>The fixed header texts (type names and constant values) that <paramref name="transport"/> sends. Freezes the registry.</summary>
    internal IEnumerable<string> HeaderTexts(OutboxWireTransport transport) => ByType.Values
        .Select(resolved => resolved.ForHeaders(transport).Item1).OfType<OutboxHeaderWireFormat>()
        .SelectMany(format => format.Headers.Where(h => h.Value == OutboxWireValue.Constant).Select(h => h.Constant).Append(format.TypeName))
        .OfType<string>();

    /// <summary>The RabbitMQ format of a type id. Throws for a type this transport cannot send; <see cref="Validate"/> reports
    /// that when the publisher is created.</summary>
    internal OutboxWireResolution ResolveAmqp(int typeId, out OutboxAmqpWireFormat? format)
    {
        format = null;
        if (!MessageTypeHelper.TryGetTypeFromId(typeId, out var type)) return OutboxWireResolution.UnknownType;
        if (!ByType.TryGetValue(type, out var resolved)) return OutboxWireResolution.None;
        format = resolved.Amqp ?? ThrowHelper.ThrowInvalidOperationException<OutboxAmqpWireFormat>(resolved.AmqpError);
        return OutboxWireResolution.Format;
    }

    /// <summary>The RabbitMQ format of <paramref name="type"/>, or null without one. Freezes the registry.</summary>
    internal OutboxAmqpWireFormat? AmqpFormat(Type type) => ByType.TryGetValue(type, out var resolved) ? resolved.Amqp : null;

    /// <summary>The Kafka or NATS format of a type id; see <see cref="ResolveAmqp"/>.</summary>
    internal OutboxWireResolution ResolveHeaders(int typeId, OutboxWireTransport transport, out OutboxHeaderWireFormat? format)
    {
        format = null;
        if (!MessageTypeHelper.TryGetTypeFromId(typeId, out var type)) return OutboxWireResolution.UnknownType;
        if (!ByType.TryGetValue(type, out var resolved)) return OutboxWireResolution.None;
        var (headers, error) = resolved.ForHeaders(transport);
        format = headers ?? ThrowHelper.ThrowInvalidOperationException<OutboxHeaderWireFormat>(error);
        return OutboxWireResolution.Format;
    }

    /// <summary>Throws for the first registered type that <paramref name="transport"/> cannot send. Freezes the registry.</summary>
    internal void Validate(OutboxWireTransport transport)
    {
        foreach (var resolved in ByType.Values)
            if (resolved.Error(transport) is { } error) ThrowHelper.ThrowInvalidOperationException(error);
    }

    /// <summary>Whether <paramref name="type"/> was given MassTransit's native content, which its rows must hold too.</summary>
    internal bool NeedsMassTransitSerializer(Type type) => ByType[type].Registration.NativeContent;

    /// <summary>Whether the consumers of <paramref name="type"/> read compressed content. Freezes the registry.</summary>
    internal bool TakesEncodedRows(Type type) => ByType[type].Registration.TakesEncodedRows;

    /// <summary>One line on what <paramref name="type"/> sends, for the start-up log.</summary>
    internal string Describe(Type type) => ByType[type].Registration.Describe(type);

    /// <summary>
    /// Why a row cannot be sent in a wire format, or null when it can: every built-in format needs a row stored as JSON with
    /// no encoding (but see <paramref name="takesEncodedRows"/>), and the MassTransit envelope needs a JSON object (first non-whitespace byte <c>{</c>, so a BOM fails).
    /// </summary>
    internal static string? RejectReason(in OutboxStoredMessage message, bool envelope, bool takesEncodedRows = false)
    {
        if (message.Format != OutboxContentFormat.Json || (message.Encoding != OutboxContentEncoding.None && !takesEncodedRows))
            return $"Type id {message.TypeId} has a wire format, which needs rows stored as Json{(takesEncodedRows ? "" : " with no encoding")}, but this row is " +
                   $"{message.Format} with encoding {message.Encoding}. Give the type a JSON serializer " +
                   "(AddOutboxSerializers(..., s => s.For<T>(new SystemTextJsonOutboxSerializer(options)))). Replaying this row does not fix it.";
        if (envelope && !IsJsonObject(message.Content.Span))
            return $"Type id {message.TypeId} is sent in the MassTransit envelope, which needs the stored JSON to be an object, but this row's content is not one.";
        return null;
    }

    private static bool IsJsonObject(ReadOnlySpan<byte> content)
    {
        var start = content.IndexOfAnyExcept(" \t\r\n"u8);
        return start >= 0 && content[start] == (byte)'{';
    }

    /// <summary>One type's registrations, resolved for each transport once, when the registry freezes.</summary>
    private sealed class Resolved
    {
        public Resolved(Type type, OutboxWireRegistration registration)
        {
            Registration = registration;
            (Amqp, AmqpError) = registration.ResolveAmqp(type);
            (Kafka, KafkaError) = registration.ResolveHeaders(type, OutboxWireTransport.Kafka);
            (Nats, NatsError) = registration.ResolveHeaders(type, OutboxWireTransport.Nats);
        }

        public OutboxWireRegistration Registration { get; }
        public OutboxAmqpWireFormat? Amqp { get; }
        public string? AmqpError { get; }
        public OutboxHeaderWireFormat? Kafka { get; }
        public string? KafkaError { get; }
        public OutboxHeaderWireFormat? Nats { get; }
        public string? NatsError { get; }

        public (OutboxHeaderWireFormat?, string?) ForHeaders(OutboxWireTransport transport) => transport switch
        {
            OutboxWireTransport.Kafka => (Kafka, KafkaError),
            OutboxWireTransport.Nats => (Nats, NatsError),
            _ => ThrowHelper.ThrowArgumentOutOfRangeException<(OutboxHeaderWireFormat?, string?)>(nameof(transport)),
        };

        public string? Error(OutboxWireTransport transport) =>
            transport == OutboxWireTransport.RabbitMq ? AmqpError : ForHeaders(transport).Item2;
    }
}

/// <summary>Where a registration sends a type: at most one RabbitMQ destination, one Kafka topic and one NATS subject.</summary>
internal sealed record OutboxWireDestination(string? Exchange = null, string RoutingKey = "", string? Topic = null, string? Subject = null)
{
    public bool IsEmpty => Exchange is null && Topic is null && Subject is null;

    public override string ToString() => IsEmpty ? "the publisher's own destination" : string.Join(", ", new[]
    {
        Exchange is null ? null : Exchange.Length == 0 ? $"queue {RoutingKey}" : $"exchange {Exchange} key '{RoutingKey}'",
        Topic is null ? null : $"topic {Topic}",
        Subject is null ? null : $"subject {Subject}",
    }.Where(s => s is not null));
}

/// <summary>What one framework's registration (or a merged pair) puts on the wire, before it is resolved per transport.</summary>
internal sealed record OutboxWireRegistration(
    string Framework,
    MassTransitEnvelope? Envelope,
    string? AmqpContentType,
    string? TypeName,
    OutboxWireHeader[] AmqpHeaders,
    OutboxWireHeader[]? KafkaHeaders,
    OutboxWireHeader[]? NatsHeaders,
    string? UnsupportedOnKafka,
    string? UnsupportedOnNats,
    OutboxWireDestination Destination,
    TimeSpan? RetryMissingDestinationAfter,
    bool NativeContent = false)
{
    /// <summary>The <see cref="Framework"/> of a type registered by its <see cref="MessageAttribute"/>.</summary>
    public const string NamedFramework = "[Message]";

    /// <summary>The receiver of Princz.Messaging decodes. MassTransit and Wolverine read the stored bytes as JSON.</summary>
    public bool TakesEncodedRows => Framework == NamedFramework;

    /// <summary>One message for both frameworks: body, content type and destination must agree.</summary>
    public static OutboxWireRegistration Merge(Type type, OutboxWireRegistration first, OutboxWireRegistration second)
    {
        if (first.Framework == NamedFramework || second.Framework == NamedFramework)
            ThrowHelper.ThrowArgumentException($"{type} is sent under its [Message] name, so it cannot have another wire format or be registered twice.");
        // A merged pair's Framework names both, so a third registration of either framework is refused here too.
        if (first.Framework.Contains(second.Framework, StringComparison.Ordinal))
            ThrowHelper.ThrowArgumentException($"{type} already has a {second.Framework} wire format.");
        // The body and content type matter only where RabbitMQ can be reached: Kafka and NATS send the stored JSON as it is.
        var rabbitMq = first.Destination.Exchange is not null || first.Destination.IsEmpty;
        string? differs =
            first.Destination != second.Destination ? $"destination ({first.Destination} against {second.Destination})"
            : rabbitMq && (first.Envelope is null) != (second.Envelope is null) ? "body (the MassTransit envelope or the stored JSON)"
            : rabbitMq && first.Envelope is not null && !first.Envelope.Urns.SequenceEqual(second.Envelope!.Urns) ? "envelope URN list"
            : rabbitMq && first.AmqpContentType != second.AmqpContentType ? $"content type ({first.AmqpContentType ?? "as stored"} against {second.AmqpContentType ?? "as stored"})"
            : first.RetryMissingDestinationAfter is { } a && second.RetryMissingDestinationAfter is { } b && a != b ? "RetryMissingDestinationAfter"
            : null;
        if (differs is not null)
            ThrowHelper.ThrowArgumentException($"{type}: its {second.Framework} wire format differs from its {first.Framework} one in the {differs}. " +
                                        "One type is one message on the wire, so both must agree.");
        var (massTransit, wolverine) = first.Framework == "MassTransit" ? (first, second) : (second, first);
        return massTransit with
        {
            Framework = "MassTransit and Wolverine",
            TypeName = wolverine.TypeName,
            AmqpHeaders = Union(massTransit.AmqpHeaders, wolverine.AmqpHeaders)!,
            KafkaHeaders = Union(massTransit.KafkaHeaders, wolverine.KafkaHeaders),
            NatsHeaders = Union(massTransit.NatsHeaders, wolverine.NatsHeaders),
            UnsupportedOnKafka = massTransit.UnsupportedOnKafka ?? wolverine.UnsupportedOnKafka,
            UnsupportedOnNats = massTransit.UnsupportedOnNats ?? wolverine.UnsupportedOnNats,
            RetryMissingDestinationAfter = massTransit.RetryMissingDestinationAfter ?? wolverine.RetryMissingDestinationAfter,
        };
    }

    // Null means the transport is not supported by one side, so it is not supported by the pair.
    private static OutboxWireHeader[]? Union(OutboxWireHeader[]? a, OutboxWireHeader[]? b) =>
        a is null || b is null ? null : [.. a, .. b.Where(h => !a.Any(x => x.Name == h.Name))];

    public (OutboxAmqpWireFormat?, string?) ResolveAmqp(Type type)
    {
        if (Destination.Exchange is null && !Destination.IsEmpty)
            return (null, $"{type} has {Framework} wire formats only for {Destination}, so a RabbitMQ publisher cannot send it. Add a RabbitMQ destination or remove the type from this outbox's registry.");
        return (new OutboxAmqpWireFormat
        {
            Exchange = Destination.Exchange,
            RoutingKey = Destination.RoutingKey,
            TypeName = TypeName,
            ContentType = AmqpContentType,
            Headers = AmqpHeaders,
            Envelope = Envelope,
            RetryMissingDestinationAfter = RetryMissingDestinationAfter,
            TakesEncodedRows = TakesEncodedRows,
        }, null);
    }

    public (OutboxHeaderWireFormat?, string?) ResolveHeaders(Type type, OutboxWireTransport transport)
    {
        var (name, destination, headers, unsupported) = transport == OutboxWireTransport.Kafka
            ? ("Kafka", Destination.Topic, KafkaHeaders, UnsupportedOnKafka)
            : ("NATS", Destination.Subject, NatsHeaders, UnsupportedOnNats);
        if (headers is null)
            return (null, $"{type}: {unsupported ?? $"its {Framework} wire format cannot be sent on {name}"}.");
        if (destination is null && !Destination.IsEmpty)
            return (null, $"{type} has {Framework} wire formats only for {Destination}, so a {name} publisher cannot send it. Add a {name} destination or remove the type from this outbox's registry.");
        return (new OutboxHeaderWireFormat
        {
            Destination = destination,
            // Kafka and NATS send the stored body. MassTransitInterop, and on NATS every MassTransit format, is refused above;
            // the envelope of a plain MassTransit format is for RabbitMQ only, so on Kafka it is left out here.
            TypeName = TypeName,
            Headers = headers,
            RetryMissingDestinationAfter = RetryMissingDestinationAfter,
        }, null);
    }

    public string Describe(Type type) =>
        $"{type}: {Framework} to {Destination}; RabbitMQ body {(Envelope?.ToString() ?? "stored JSON")}, " +
        $"content type {AmqpContentType ?? "as stored"}, type {TypeName ?? "the type id"}, headers [{Headers(AmqpHeaders)}]";

    private static string Headers(OutboxWireHeader[] headers) =>
        string.Join(", ", headers.Select(h => h.Value == OutboxWireValue.Constant ? $"{h.Name}={h.Constant}" : $"{h.Name}=<{h.Value}>"));
}
