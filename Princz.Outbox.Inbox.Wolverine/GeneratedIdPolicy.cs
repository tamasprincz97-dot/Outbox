using System.Reflection;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;
using Wolverine.Transports.Local;

namespace Princz.Outbox.Inbox.Wolverine;

/// <summary>
/// Marks an incoming message whose id Wolverine made up. A transport does that when the message carries no id that is a GUID: the
/// handler then sees a good id that is another one at the next delivery. The mapper of each listener therefore maps such a message
/// a second time, and an id that differs between the two did not come from the message. This needs no reference to a transport.
/// </summary>
/// <remarks>
/// The mark is a header that holds the made-up id. When a later step gives the envelope an id that does belong to the message (its
/// place in a Kafka topic, the id in a CloudEvents body), the two differ and the mark says nothing any more. The mark is not an empty
/// id, because Wolverine's durable inbox replaces that with a new one. Not found: an id that a mapper of the application for a
/// transport without <see cref="IEnvelopeMapper{TIncoming,TOutgoing}"/> (Amazon SQS) makes up.
/// </remarks>
internal sealed class GeneratedIdPolicy : IEndpointPolicy
{
    internal const string Header = "princz-outbox-generated-id";

    internal static bool IsGenerated(Envelope envelope) =>
        envelope.Headers.TryGetValue(Header, out var id) && id == envelope.Id.ToString();

    private static void Mark(Envelope envelope) => envelope.Headers[Header] = envelope.Id.ToString();

    // Wolverine applies the policies before the endpoint's own settings, and builds the listener after both.
    public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
    {
        if (endpoint is not LocalQueue) _ = new LastSetting(endpoint, runtime);
    }

    // The base constructor registers the instance with the endpoint.
    private sealed class LastSetting : DelayedEndpointConfiguration<Endpoint>
    {
        public LastSetting(Endpoint endpoint, IWolverineRuntime runtime) : base(endpoint) => add(last => Check(last, runtime));

        private static void Check(Endpoint endpoint, IWolverineRuntime runtime)
        {
            if (!endpoint.IsListener) return;
            endpoint.IncomingRules.Add(new EmptyIdRule());
            CheckMapper(endpoint, runtime);
            // After the mapper, because InteropWithCloudEvents() sets the serializer while Wolverine builds that.
            if ((endpoint.DefaultSerializer ?? runtime.Options.DefaultSerializer) is IUnwrapsMetadataMessageSerializer serializer)
                endpoint.DefaultSerializer = new CheckedSerializer(serializer);
        }

        private static void CheckMapper(Endpoint endpoint, IWolverineRuntime runtime)
        {
            // Endpoint<,> has this property, and so has the endpoint of MQTT, which does not derive from it.
            if (endpoint.GetType().GetProperty("EnvelopeMapper") is not { } property) return;
            if (!property.PropertyType.GetInterfaces().Any(static type => Closes(type, typeof(IEnvelopeMapper<,>)))) return;
            if ((property.GetValue(endpoint) ?? endpoint.GetType().GetMethod("BuildMapper")?.Invoke(endpoint, [runtime])) is not { } mapper) return;
            if (BaseOf(mapper.GetType(), typeof(EnvelopeMapper<,>)) is { } core)
            {
                // ! The method exists, see below.
                typeof(GeneratedIdPolicy).GetMethod(nameof(CheckIds), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(core.GenericTypeArguments).Invoke(null, [mapper]);
            }
            else
            {
                var inner = mapper;
                mapper = DispatchProxy.Create(property.PropertyType, typeof(CheckedMapper));
                ((CheckedMapper)mapper).Inner = inner;
            }

            property.SetValue(endpoint, mapper);
        }
    }

    // The readers of single properties run in the order in which they were added, so this one comes after the id. KeepUntil only
    // names it: no transport maps that property.
    // ! The expression is only read for its property.
    private static void CheckIds<TIncoming, TOutgoing>(EnvelopeMapper<TIncoming, TOutgoing> mapper) =>
        mapper.MapIncomingProperty(static envelope => envelope.KeepUntil!, (envelope, incoming) =>
            CheckId(envelope, probe => mapper.MapIncomingToEnvelope(probe, incoming)));

    private static void CheckId(Envelope envelope, Action<Envelope> mapAgain)
    {
        if (envelope is Probe) return;
        var probe = new Probe();
        mapAgain(probe);
        if (probe.Id != envelope.Id) Mark(envelope);
    }

    private sealed class Probe : Envelope;

    /// <summary>For a mapper that only implements the interface of its transport, such as the one for raw JSON on Kafka.</summary>
    // Not sealed: DispatchProxy derives from it.
    internal class CheckedMapper : DispatchProxy
    {
        internal object Inner = null!; // ! Set directly after the creation; DispatchProxy needs a constructor without parameters.

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // ! A proxy for an interface always gets the method.
            var result = targetMethod!.Invoke(Inner, BindingFlags.DoNotWrapExceptions, null, args, null);
            if (targetMethod.Name == nameof(IIncomingMapper<object>.MapIncomingToEnvelope) && args is [Envelope envelope, var incoming])
                CheckId(envelope, probe => targetMethod.Invoke(Inner, BindingFlags.DoNotWrapExceptions, null, [probe, incoming], null));
            return result;
        }
    }

    /// <summary>For a format with the id in the body (CloudEvents): Wolverine reads that only when it reads the message.</summary>
    private sealed class CheckedSerializer(IUnwrapsMetadataMessageSerializer inner) : IUnwrapsMetadataMessageSerializer
    {
        public string ContentType => inner.ContentType;
        public byte[] Write(Envelope envelope) => inner.Write(envelope);
        public byte[] WriteMessage(object message) => inner.WriteMessage(message);
        public object ReadFromData(byte[] data) => inner.ReadFromData(data);

        public object ReadFromData(Type messageType, Envelope envelope)
        {
            var before = envelope.Id;
            var message = inner.ReadFromData(messageType, envelope);
            CheckNewId(envelope, before, probe => inner.ReadFromData(messageType, probe));
            return message;
        }

        public void Unwrap(Envelope envelope)
        {
            var before = envelope.Id;
            inner.Unwrap(envelope);
            CheckNewId(envelope, before, inner.Unwrap);
        }

        private static void CheckNewId(Envelope envelope, Guid before, Action<Envelope> readAgain)
        {
            if (envelope.Id == before) return;
            var probe = new Probe { Data = envelope.Data };
            readAgain(probe);
            if (probe.Id != envelope.Id) Mark(envelope);
        }
    }

    /// <summary>
    /// Many mappers leave an empty id for a missing one. A listener that knows the message by its place in the broker has replaced it
    /// before this rule runs. Wolverine's durable inbox would replace it afterwards, and nobody could tell.
    /// </summary>
    private sealed class EmptyIdRule : IEnvelopeRule
    {
        public void Modify(Envelope envelope)
        {
            if (envelope.Id != Guid.Empty) return;
            envelope.Id = Guid.NewGuid();
            Mark(envelope);
        }
    }

    private static bool Closes(Type type, Type definition) => type.IsGenericType && type.GetGenericTypeDefinition() == definition;

    private static Type? BaseOf(Type? type, Type definition)
    {
        while (type is not null && !Closes(type, definition)) type = type.BaseType;
        return type;
    }
}
