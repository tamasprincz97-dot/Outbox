namespace Princz.Outbox.Transport.Wolverine;

/// <summary>Routes a stored message to a Wolverine RabbitMQ publishing endpoint.</summary>
public sealed class WolverineOutboxPublisherOptions
{
    /// <summary>Endpoint name or absolute URI for each message type that overrides the default.</summary>
    public IDictionary<Type, string> EndpointForType { get; } = new Dictionary<Type, string>();

    /// <summary>Endpoint name or absolute URI for the registered types without an explicit route.</summary>
    public string? DefaultEndpoint { get; set; }
}
