using CommunityToolkit.Diagnostics;

namespace Princz.Outbox;

/// <summary>
/// How one type goes to MassTransit consumers. Without a destination the publisher's own routing applies. On RabbitMQ the
/// body is MassTransit's envelope unless <see cref="RawJson"/> is set; on Kafka it is always the stored JSON (the rider's
/// shape). Queue names are never computed: pass the consumer's queue.
/// </summary>
public sealed class MassTransitWireFormat
{
    private readonly OutboxWireDestinationBuilder _destination = new();
    private bool _rawJson;
    private string[]? _urns;
    private string? _entityName;
    private bool _publish;
    private TimeSpan? _retry;
    private string? _hostAddress;
    private string? _sourceAddress;

    /// <summary>To a consumer's queue, through the default exchange.</summary>
    public MassTransitWireFormat SendToQueue(string queue) => Set(() => _destination.Queue(queue));

    /// <summary>To the type's exchange (<see cref="EntityName"/>, by default <c>Namespace:Name</c>), as MassTransit's
    /// <c>Publish</c> does. A message published before any consumer has bound to it is retried, then dead-lettered.</summary>
    public MassTransitWireFormat Publish() => Set(() => { _destination.Exchange("publish", "x"); _publish = true; });

    /// <summary>To an exchange of your choosing.</summary>
    public MassTransitWireFormat ToExchange(string exchange, string routingKey = "") => Set(() => _destination.Exchange(exchange, routingKey));

    /// <summary>To a Kafka topic, for a rider <c>TopicEndpoint</c>.</summary>
    public MassTransitWireFormat ToTopic(string topic) => Set(() => _destination.Topic(topic));

    /// <summary>On RabbitMQ, the stored JSON as <c>application/json</c> with an <c>MT-MessageType</c> header, for an endpoint
    /// with <c>UseRawJsonDeserializer()</c>, instead of the envelope.</summary>
    public MassTransitWireFormat RawJson() => Set(() => _rawJson = true);

    /// <summary>The message type URNs, in place of the computed list (the type's URN, then its valid base classes and
    /// interfaces). Required for a nested, generic or <c>[MessageUrn]</c> type.</summary>
    public MassTransitWireFormat Urns(params string[] urns) => Set(() => _urns = OutboxWireNameRules.Urns(urns));

    /// <summary>The type exchange name for <see cref="Publish"/>, in place of <c>Namespace:Name</c>. Registering the type
    /// throws when this is set and <see cref="Publish"/> is not.</summary>
    public MassTransitWireFormat EntityName(string entityName) => Set(() => _entityName = OutboxWireNameRules.Name(entityName, nameof(entityName)));

    /// <summary>The retry delay of a message whose destination does not exist yet, in place of the dispatcher's retry
    /// intervals. Attempts are not added: the window a late consumer gets is (attempts - 1) × delay.</summary>
    public MassTransitWireFormat RetryMissingDestinationAfter(TimeSpan delay) => Set(() => _retry = OutboxWireNameRules.Delay(delay));

    /// <summary>
    /// On RabbitMQ, sends everything that a MassTransit 8.5 producer sends and this format leaves out otherwise: a conversation id
    /// for every message (the one of the consumed message, else the message id), the source and the destination address, and with
    /// <see cref="RawJson"/> also the message id and the correlation id as headers and an empty <c>MT-Host-Info</c>, without which a
    /// consumer finds no <c>Host</c>. Needs a RabbitMQ destination in the format.
    /// </summary>
    /// <remarks>The JSON style and the correlation id are fixed when a message is stored, so the producers register
    /// <see cref="SystemTextJsonOutboxSerializer.CreateMassTransit"/> for the type; a host that registers another serializer
    /// for it does not start.</remarks>
    /// <param name="hostAddress">The broker as MassTransit names it, with the virtual host: <c>rabbitmq://broker/orders</c>. No
    /// user name or password: every consumer sees it.</param>
    /// <param name="sourceName">The name of this application's endpoint, the last part of the source address.</param>
    public MassTransitWireFormat NativeContent(Uri hostAddress, string sourceName) => Set(() =>
    {
        ArgumentNullException.ThrowIfNull(hostAddress);
        if (!hostAddress.IsAbsoluteUri || hostAddress.Scheme is not ("rabbitmq" or "rabbitmqs" or "amqp" or "amqps")
            || hostAddress.UserInfo.Length > 0 || hostAddress.Query.Length > 0 || hostAddress.Fragment.Length > 0)
            ThrowHelper.ThrowArgumentException(nameof(hostAddress), "The host address is rabbitmq://host/virtual-host, without a user name, a password or a query.");
        var host = hostAddress.GetLeftPart(UriPartial.Path).TrimEnd('/');
        _sourceAddress = Address(host, OutboxWireNameRules.Name(sourceName, nameof(sourceName)));
        _hostAddress = host;
    });

    // MassTransit leaves the colon of a type's exchange as it is.
    private static string Address(string host, string name) => $"{host}/{Uri.EscapeDataString(name).Replace("%3A", ":", StringComparison.Ordinal)}";

    private MassTransitWireFormat Set(Action set)
    {
        set();
        return this;
    }

    internal OutboxWireRegistration Build(Type type)
    {
        // Without Publish the name would be dropped and the message would go somewhere else, reported as published.
        if (_entityName is not null && !_publish)
            ThrowHelper.ThrowArgumentException($"{type}: EntityName names the exchange of Publish(), and Publish() is not set. Add Publish(), or remove EntityName.");
        var destination = _destination.Build(_publish ? _entityName ?? OutboxWireNames.MassTransitEntityName(type) : null);
        OutboxWireNameRules.RetryNeedsDestination(type, _retry, destination);
        // A Kafka-only format sends no URN, so a type whose URN is not computed needs none.
        var onlyKafka = destination.Topic is not null && destination.Exchange is null;
        var urns = _urns ?? (onlyKafka ? null : OutboxWireNames.MassTransitUrns(type));
        if (_hostAddress is not null && destination.Exchange is null)
            ThrowHelper.ThrowArgumentException($"{type}: NativeContent writes the destination address on RabbitMQ, and the format names no RabbitMQ destination. Add Publish(), ToExchange or SendToQueue, or remove NativeContent.");
        // ! Checked above: with a host address there is an exchange.
        var destinationAddress = _hostAddress is null ? null
            : Address(_hostAddress, destination.Exchange!.Length > 0 ? destination.Exchange : destination.RoutingKey);
        var activity = new OutboxWireHeader("MT-Activity-Id", OutboxWireValue.TraceParent);
        var initiator = new OutboxWireHeader("MT-InitiatorId", OutboxWireValue.InitiatorId);
        // Only a row that was stored inside a consumer has these two ids, so other rows are sent as before.
        OutboxWireHeader[] raw = _hostAddress is null
            ? [activity, new("ConversationId", OutboxWireValue.StoredConversationId), initiator]
            : [activity, new("MessageId", OutboxWireValue.MessageId), new("CorrelationId", OutboxWireValue.CorrelationId),
                new("ConversationId", OutboxWireValue.ConversationId), initiator,
                new("MT-Source-Address", OutboxWireValue.Constant, _sourceAddress), new("MT-Host-Info", OutboxWireValue.Constant, "{}")];
        return new OutboxWireRegistration(
            Framework: "MassTransit",
            Envelope: _rawJson || urns is null ? null : new MassTransitEnvelope(urns, _sourceAddress, destinationAddress),
            AmqpContentType: _rawJson ? OutboxContentTypes.Json : OutboxWireFormats.MassTransitContentType,
            TypeName: null,
            AmqpHeaders: _rawJson && urns is not null ? [new("MT-MessageType", OutboxWireValue.Constant, string.Join(';', urns)), .. raw] : [activity],
            KafkaHeaders: [new("MessageId", OutboxWireValue.MessageId), new("CorrelationId", OutboxWireValue.CorrelationId),
                new("ConversationId", OutboxWireValue.StoredConversationId), initiator, activity],
            NatsHeaders: null,
            UnsupportedOnKafka: null,
            UnsupportedOnNats: "MassTransit has no NATS transport",
            Destination: destination,
            RetryMissingDestinationAfter: _retry,
            NativeContent: _hostAddress is not null);
    }
}

/// <summary>
/// How one type goes to Wolverine listeners. Without a destination the publisher's own routing applies. The body is the
/// stored JSON with Wolverine's type name (its full name by default) unless <see cref="RawJson"/> or
/// <see cref="MassTransitInterop"/> is set.
/// </summary>
public sealed class WolverineWireFormat
{
    private readonly OutboxWireDestinationBuilder _destination = new();
    private bool _rawJson;
    private bool _interop;
    private string[]? _urns;
    private string? _typeName;
    private string? _publishPrefix;
    private bool _publish;
    private TimeSpan? _retry;

    /// <summary>To a listener's queue, through the default exchange.</summary>
    public WolverineWireFormat SendToQueue(string queue) => Set(() => _destination.Queue(queue));

    /// <summary>To the conventional exchange named after the type name, with <paramref name="prefix"/> and a dash before it
    /// when Wolverine's <c>PrefixIdentifiers</c> is set. A message published before the listener has started is retried,
    /// then dead-lettered.</summary>
    public WolverineWireFormat Publish(string? prefix = null) => Set(() =>
    {
        // Checked first, so a refused prefix leaves the builder as it was.
        var checkedPrefix = prefix is null ? null : OutboxWireNameRules.Name(prefix, nameof(prefix));
        _destination.Exchange("publish", "x");
        _publish = true;
        _publishPrefix = checkedPrefix;
    });

    /// <summary>To an exchange of your choosing.</summary>
    public WolverineWireFormat ToExchange(string exchange, string routingKey = "") => Set(() => _destination.Exchange(exchange, routingKey));

    /// <summary>To a Kafka topic.</summary>
    public WolverineWireFormat ToTopic(string topic) => Set(() => _destination.Topic(topic));

    /// <summary>To a NATS subject, which cannot contain whitespace.</summary>
    public WolverineWireFormat ToSubject(string subject) => Set(() => _destination.Subject(subject));

    /// <summary>The stored JSON with no type name or extra header, for a listener with <c>DefaultIncomingMessage&lt;T&gt;()</c>.</summary>
    public WolverineWireFormat RawJson() => Set(() => _rawJson = true);

    /// <summary>On RabbitMQ, MassTransit's envelope with Wolverine's type name, for a listener with
    /// <c>UseMassTransitInterop()</c>; MassTransit consumers can read the same message. <paramref name="urns"/> replace the
    /// computed URN list.</summary>
    public WolverineWireFormat MassTransitInterop(params string[] urns) => Set(() =>
    {
        if (urns.Length > 0) _urns = OutboxWireNameRules.Urns(urns);
        _interop = true;
    });

    /// <summary>Wolverine's message type name, in place of the type's full name. Required for a nested, generic or
    /// <c>[MessageIdentity]</c> type.</summary>
    public WolverineWireFormat TypeName(string typeName) => Set(() => _typeName = OutboxWireNameRules.Name(typeName, nameof(typeName)));

    /// <inheritdoc cref="MassTransitWireFormat.RetryMissingDestinationAfter"/>
    public WolverineWireFormat RetryMissingDestinationAfter(TimeSpan delay) => Set(() => _retry = OutboxWireNameRules.Delay(delay));

    private WolverineWireFormat Set(Action set)
    {
        set();
        return this;
    }

    internal OutboxWireRegistration Build(Type type)
    {
        if (_rawJson && _interop)
            ThrowHelper.ThrowArgumentException($"{type}: RawJson and MassTransitInterop are two different bodies; choose one.");
        // RawJson sends no type name, so there the name only names the exchange of Publish(); without it, it would be dropped.
        if (_typeName is not null && _rawJson && !_publish)
            ThrowHelper.ThrowArgumentException($"{type}: RawJson() sends no type name, and TypeName is used only by Publish(), which is not set. Add Publish(), or remove TypeName.");
        var name = _typeName ?? (_rawJson && !_publish ? null : OutboxWireNames.WolverineTypeName(type));
        var destination = _destination.Build(_publish ? (_publishPrefix is null ? name : $"{_publishPrefix}-{name}") : null);
        OutboxWireNameRules.RetryNeedsDestination(type, _retry, destination);
        if (_rawJson)
            return Registration(null, null, null, [], [], [], null, destination);
        if (_interop)
        {
            var urns = _urns ?? OutboxWireNames.MassTransitUrns(type);
            const string onRabbitMqOnly = "the MassTransit envelope (MassTransitInterop) is sent on RabbitMQ only";
            return Registration(new MassTransitEnvelope(urns), OutboxWireFormats.MassTransitContentType, name,
                [new("MT-Activity-Id", OutboxWireValue.TraceParent)], null, null, onRabbitMqOnly, destination);
        }
        OutboxWireHeader[] headers = [new("message-type", OutboxWireValue.Constant, name), new("id", OutboxWireValue.MessageId), new("parent-id", OutboxWireValue.TraceParent)];
        return Registration(null, OutboxContentTypes.Json, name, [new("parent-id", OutboxWireValue.TraceParent)], headers, headers, null, destination);
    }

    private OutboxWireRegistration Registration(MassTransitEnvelope? envelope, string? contentType, string? name, OutboxWireHeader[] amqp,
        OutboxWireHeader[]? kafka, OutboxWireHeader[]? nats, string? unsupported, OutboxWireDestination destination) =>
        new("Wolverine", envelope, contentType, name, amqp, kafka, nats, unsupported, unsupported, destination, _retry);
}

/// <summary>Collects a registration's destinations: at most one per transport kind.</summary>
internal sealed class OutboxWireDestinationBuilder
{
    private string? _exchange;
    private string _routingKey = "";
    private string? _topic;
    private string? _subject;

    public void Queue(string queue)
    {
        OnlyOne(_exchange, "RabbitMQ destination");
        _routingKey = OutboxWireNameRules.Name(queue, nameof(queue));
        _exchange = "";
    }

    public void Exchange(string exchange, string routingKey)
    {
        OnlyOne(_exchange, "RabbitMQ destination");
        // Both are checked before either is set, so a refused call leaves the builder as it was.
        var name = OutboxWireNameRules.Name(exchange, nameof(exchange));
        _routingKey = routingKey ?? ThrowHelper.ThrowArgumentNullException<string>(nameof(routingKey));
        _exchange = name;
    }

    public void Topic(string topic)
    {
        OnlyOne(_topic, "Kafka topic");
        _topic = OutboxWireNameRules.Name(topic, nameof(topic));
    }

    public void Subject(string subject)
    {
        OnlyOne(_subject, "NATS subject");
        var name = OutboxWireNameRules.Name(subject, nameof(subject));
        // The client refuses such a subject on every publish, which would charge every message of the type.
        if (name.AsSpan().IndexOfAny(" \t\r\n") >= 0)
            ThrowHelper.ThrowArgumentException(nameof(subject), $"'{subject}' is not a usable NATS subject: it contains whitespace.");
        // Set once checked, so a refused subject leaves the builder as it was.
        _subject = name;
    }

    /// <summary><paramref name="publishExchange"/> replaces the placeholder that Publish() set, once the names are final.</summary>
    public OutboxWireDestination Build(string? publishExchange) =>
        new(publishExchange is null ? _exchange : OutboxWireNameRules.Name(publishExchange, "exchange"), publishExchange is null ? _routingKey : "", _topic, _subject);

    private static void OnlyOne(string? current, string what)
    {
        if (current is not null) ThrowHelper.ThrowArgumentException($"A wire format has one {what}; this one already has one.");
    }
}

internal static class OutboxWireNameRules
{
    /// <summary>A name the frameworks match exactly: not empty, and no leading or trailing whitespace.</summary>
    public static string Name(string value, string parameter)
    {
        ArgumentNullException.ThrowIfNull(value, parameter);
        if (value.Length == 0 || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
            ThrowHelper.ThrowArgumentException(parameter, $"'{value}' is not a usable name: it is empty or has leading or trailing whitespace.");
        return value;
    }

    /// <summary>URNs: names that also contain no ';', which separates them in MT-MessageType.</summary>
    public static string[] Urns(string[] urns)
    {
        ArgumentNullException.ThrowIfNull(urns);
        if (urns.Length == 0) ThrowHelper.ThrowArgumentException(nameof(urns), "The URN list is empty.");
        foreach (var urn in urns)
            if (Name(urn, nameof(urns)).Contains(';'))
                ThrowHelper.ThrowArgumentException(nameof(urns), $"The URN '{urn}' contains ';', which separates URNs in MT-MessageType.");
        return [.. urns];
    }

    /// <summary>The missing-destination delay applies to the format's own destination; without one it would be ignored.</summary>
    public static void RetryNeedsDestination(Type type, TimeSpan? retry, OutboxWireDestination destination)
    {
        if (retry is not null && destination is { Exchange: null, Topic: null, Subject: null })
            ThrowHelper.ThrowArgumentException($"{type}: RetryMissingDestinationAfter applies to the format's own destination, and it has none. Add one, or remove RetryMissingDestinationAfter.");
    }

    public static TimeSpan Delay(TimeSpan delay) =>
        delay > TimeSpan.Zero ? delay : ThrowHelper.ThrowArgumentOutOfRangeException<TimeSpan>(nameof(delay), delay, "The delay must be positive.");
}
