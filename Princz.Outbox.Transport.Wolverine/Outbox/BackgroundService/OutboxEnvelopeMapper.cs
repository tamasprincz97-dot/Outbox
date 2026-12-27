using RabbitMQ.Client;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;

namespace Princz.Outbox.Transport.Wolverine;

/// <summary>
/// The mapper of every outbox endpoint, around the one that the host configured. It makes each message persistent, because
/// Wolverine does that only for a durable endpoint and the outbox needs an inline one: a broker restart would delete the
/// message from a classic queue after its row counted as published. It also changes the type of a mapper's
/// <see cref="NotSupportedException"/>: with telemetry on, Wolverine ignores exactly that type and the send would look successful.
/// Last, it tells the publisher that RabbitMQ's sender has the envelope: the broker's answer is all that can still end the send.
/// </summary>
internal sealed class OutboxEnvelopeMapper(IRabbitMqEnvelopeMapper inner, Uri endpoint) : IRabbitMqEnvelopeMapper
{
    public void MapEnvelopeToOutgoing(Envelope envelope, IBasicProperties outgoing)
    {
        // The rules of the host may use this property, some of them after the publisher's callback, and so may its mapper. So the
        // mark goes on after all of them, around their value, and comes off when Wolverine maps the envelope for another try.
        var routing = envelope.RoutingInformation is Reached earlier ? earlier.Replaced : envelope.RoutingInformation;
        envelope.RoutingInformation = routing;
        try { inner.MapEnvelopeToOutgoing(envelope, outgoing); }
        catch (NotSupportedException ex)
        {
            throw new InvalidOperationException($"The envelope mapper of the Wolverine endpoint {endpoint} failed: {ex.Message}", ex);
        }
        outgoing.Persistent = true;
        envelope.RoutingInformation = routing is null ? Reached.Unused : new Reached(routing);
    }

    /// <summary>The mark in <see cref="Envelope.RoutingInformation"/>: RabbitMQ's sender has the envelope.</summary>
    /// <param name="Replaced">What the property held before.</param>
    internal sealed record Reached(object? Replaced)
    {
        /// <summary>For an envelope whose property nobody used, so that the usual send allocates nothing.</summary>
        public static readonly Reached Unused = new((object?)null);
    }

    public void MapIncomingToEnvelope(Envelope envelope, IReadOnlyBasicProperties incoming) => inner.MapIncomingToEnvelope(envelope, incoming);

    /// <summary>
    /// Wolverine applies the policies of an endpoint before the endpoint's own settings, and builds the sender after both. So the
    /// policy adds one more setting, which runs last and finds the mapper that the host chose.
    /// </summary>
    internal sealed class Policy(IReadOnlySet<string> addresses) : IEndpointPolicy
    {
        public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
        {
            if (endpoint is RabbitMqEndpoint rabbit) _ = new LastSetting(rabbit, runtime, addresses);
        }
    }

    // The base constructor registers the instance with the endpoint.
    private sealed class LastSetting : DelayedEndpointConfiguration<RabbitMqEndpoint>
    {
        public LastSetting(RabbitMqEndpoint endpoint, IWolverineRuntime runtime, IReadOnlySet<string> addresses) : base(endpoint) =>
            add(rabbit =>
            {
                // A name can be one of the endpoint's own settings, so it is known only here.
                if (rabbit.EnvelopeMapper is not OutboxEnvelopeMapper && (addresses.Contains(rabbit.EndpointName)
                    || addresses.Any(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri == rabbit.Uri)))
                    rabbit.EnvelopeMapper = new OutboxEnvelopeMapper(rabbit.BuildMapper(runtime), rabbit.Uri);
            });
    }
}
