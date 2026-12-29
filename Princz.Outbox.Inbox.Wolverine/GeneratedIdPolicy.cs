using System.Reflection;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Local;

namespace Princz.Outbox.Inbox.Wolverine;

/// <summary>
/// Marks an incoming message whose id Wolverine made up. The RabbitMQ transport does that when the message id is missing or not a
/// GUID: the handler then sees a good id that is another one at the next delivery. The mapper of each listener therefore maps
/// such a message a second time, and an id that differs between the two did not come from the message. This needs no reference to
/// a transport. The mark is a header and not an empty id, because Wolverine's durable inbox takes a second message with the same
/// id, also the empty one, for a duplicate and drops it. A mapper that does not derive from Wolverine's own is left alone.
/// </summary>
internal sealed class GeneratedIdPolicy : IEndpointPolicy
{
    internal const string Header = "princz-outbox-generated-id";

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
            if (!endpoint.IsListener || BaseOf(endpoint.GetType(), typeof(Endpoint<,>)) is not { } mapped) return;
            // ! Both members are public in every version of the supported range, and BuildMapper never returns null.
            var mapper = mapped.GetMethod(nameof(Endpoint<IEnvelopeMapper, IEnvelopeMapper>.BuildMapper))!.Invoke(endpoint, [runtime])!;
            if (BaseOf(mapper.GetType(), typeof(EnvelopeMapper<,>)) is not { } core) return;
            // ! The method and the property exist, see above.
            typeof(GeneratedIdPolicy).GetMethod(nameof(MarkGeneratedIds), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(core.GenericTypeArguments).Invoke(null, [mapper]);
            mapped.GetProperty(nameof(Endpoint<IEnvelopeMapper, IEnvelopeMapper>.EnvelopeMapper))!.SetValue(endpoint, mapper);
        }
    }

    // The readers of single properties run in the order in which they were added, so this one comes after the id. KeepUntil only
    // names it: no transport maps that property.
    // ! The expression is only read for its property.
    private static void MarkGeneratedIds<TIncoming, TOutgoing>(EnvelopeMapper<TIncoming, TOutgoing> mapper) =>
        mapper.MapIncomingProperty(static envelope => envelope.KeepUntil!, (envelope, incoming) =>
        {
            if (envelope is Probe) return;
            var probe = new Probe();
            mapper.MapIncomingToEnvelope(probe, incoming);
            if (probe.Id != envelope.Id) envelope.Headers[Header] = "true";
        });

    private sealed class Probe : Envelope;

    private static Type? BaseOf(Type? type, Type definition)
    {
        while (type is not null && !(type.IsGenericType && type.GetGenericTypeDefinition() == definition)) type = type.BaseType;
        return type;
    }
}
