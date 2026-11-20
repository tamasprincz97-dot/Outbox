using System.Collections.Frozen;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.RabbitMQ;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Princz.Outbox.Transport.Wolverine;

internal sealed class WolverineOutboxGuard(IWolverineRuntime runtime, WolverineOutboxPublisherOptions options) : IHostedLifecycleService
{
    internal sealed record Route(Uri Uri, IDestinationEndpoint Endpoint);
    internal sealed record Routes(FrozenDictionary<Type, Route> ByType, Route? Default);

    internal const string StoredParentHeader = "princz-outbox-stored-parent";

    private readonly MessageBus _bus = new(runtime) { CorrelationId = null };
    private Routes? _routes;

    private sealed class RestoreStoredParent(MessageBus bus) : IEnvelopeRule
    {
        public void Modify(Envelope envelope) { }

        public void ApplyCorrelation(IMessageContext originator, Envelope outgoing)
        {
            if (!ReferenceEquals(originator, bus)) return;
            outgoing.ParentId = outgoing.HasHeaders && outgoing.Headers.Remove(StoredParentHeader, out var storedParent)
                ? storedParent : null;
        }
    }

    internal Routes? ValidatedRoutes => Volatile.Read(ref _routes);

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rabbitTransports = runtime.Options.Transports.OfType<RabbitMqTransport>().ToArray();
        var routes = new Dictionary<string, Route>(StringComparer.Ordinal);

        Route Resolve(string address)
        {
            if (routes.TryGetValue(address, out var route)) return route;
            var endpoint = Uri.TryCreate(address, UriKind.Absolute, out var uri)
                ? runtime.Endpoints.EndpointFor(uri)
                : runtime.Endpoints.EndpointByName(address);
            if (endpoint is null)
                throw new InvalidOperationException($"Wolverine outbox endpoint '{address}' is not configured. Configure it as a RabbitMQ publishing endpoint.");
            var rabbit = endpoint is RabbitMqEndpoint
                ? rabbitTransports.SingleOrDefault(transport => ((ITransport)transport).Endpoints().Any(candidate => ReferenceEquals(candidate, endpoint)))
                : null;
            if (rabbit is null) throw new InvalidOperationException($"Wolverine outbox endpoint '{address}' must use a configured RabbitMQ transport.");
            if (endpoint.Mode != EndpointMode.Inline)
            {
                var mode = runtime.DurabilitySettings.Mode;
                throw new InvalidOperationException($"Wolverine outbox endpoint '{address}' must use SendInline(). " +
                    $"Its effective endpoint mode is {endpoint.Mode} under {mode}. Select a host mode that preserves inline sending.");
            }
            if (!runtime.DurabilitySettings.UseSyncRetryBlock)
                throw new InvalidOperationException($"Wolverine outbox endpoint '{address}' requires Durability.UseSyncRetryBlock = true.");
            if (runtime.DurabilitySettings.Mode != DurabilityMode.ServerlessWithOutbox)
            {
                var channel = new WolverineRabbitMqChannelOptions();
                rabbit.ChannelCreationOptions?.Invoke(channel);
                if (!channel.PublisherConfirmationsEnabled || !channel.PublisherConfirmationTrackingEnabled)
                    throw new InvalidOperationException($"Wolverine outbox endpoint '{address}' requires publisher confirmations and tracking in ConfigureChannelCreation().");
            }

            // EndpointFor(Uri) can build an endpoint on demand, so only call it for an already configured URI.
            route = new Route(endpoint.Uri, _bus.EndpointFor(endpoint.Uri));
            // Wolverine's stub mode creates a NullSender even for a configured RabbitMQ endpoint.
            if (ConnectionState(endpoint.Uri) == TransportConnectionState.Unknown)
                throw new InvalidOperationException($"Wolverine outbox endpoint '{address}' has no RabbitMQ sending health. Enable the real transport instead of stubbing it.");
            routes.Add(address, route);
            return route;
        }

        var byType = options.EndpointForType.ToFrozenDictionary(static route => route.Key, route => Resolve(route.Value));
        var defaultRoute = options.DefaultEndpoint is { } address ? Resolve(address) : null;
        if (defaultRoute is null)
        {
            var missing = MessageTypeHelper.RegisteredTypes.FirstOrDefault(type => !byType.ContainsKey(type));
            if (missing is not null)
                throw new InvalidOperationException($"Wolverine outbox message type '{missing}' has no endpoint. Configure EndpointForType or DefaultEndpoint.");
        }
        Volatile.Write(ref _routes, new Routes(byType, defaultRoute));
        return Task.CompletedTask;
    }

    internal bool IsDisconnected(Uri uri) =>
        ConnectionState(uri) is TransportConnectionState.Disconnected or TransportConnectionState.Reconnecting;

    private TransportConnectionState ConnectionState(Uri uri) => runtime.Endpoints.CollectEndpointHealth()
        .FirstOrDefault(endpoint => endpoint.Uri == uri && endpoint.Direction == EndpointDirection.Sending)?.ConnectionState
        ?? TransportConnectionState.Unknown;

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        // Register before hosted services start. The rule only changes envelopes from the outbox's bus instance.
        runtime.Options.MetadataRules.Add(new RestoreStoredParent(_bus));
        return Task.CompletedTask;
    }
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _routes, null);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
