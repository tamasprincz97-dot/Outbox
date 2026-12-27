using Princz.Outbox;

namespace Samples.Contracts;

/// <summary>
/// Published by the shipping service when a paid shipment may leave. It is written inside an EF Core inbox handler, in the
/// transaction of the shipment and the inbox marker.
/// </summary>
public sealed record ShipmentReleased : OutboxEvent, IOutboxCorrelated
{
    public const int TypeId = 20;

    public Guid OrderId { get; init; }

    Guid? IOutboxCorrelated.CorrelationId => OrderId;
}

/// <summary>
/// The queue that receives <see cref="ShipmentReleased"/>; shipping declares it before it publishes. No sample app reads it:
/// it stands for a further service, such as one that sends notifications.
/// </summary>
public static class ShipmentTopology
{
    public const string NotificationsShipmentReleasedQueue = "sample.notifications.shipment-released";
}
