using Princz.Outbox;

namespace Samples.Contracts;

/// <summary>
/// Published once an order is stored. <see cref="OutboxEvent"/> gives it a new time-ordered
/// <see cref="IOutboxEvent.OutboxMessageId"/>: the outbox row id, the AMQP message-id and the consumer's inbox key.
/// </summary>
/// <remarks>
/// No <c>required</c> members: during a rolling deploy an older payload may lack a newer member.
/// <see cref="IOutboxCorrelated"/> stores the order id as the AMQP correlation-id, a business key that survives trace sampling.
/// </remarks>
public sealed record OrderPlaced : OutboxEvent, IOutboxCorrelated
{
    /// <summary>The stable type id stored in each outbox row. Never reuse or change it while rows of it may exist.</summary>
    public const int TypeId = 1;

    public Guid OrderId { get; init; }
    public string Customer { get; init; } = "";
    public decimal Total { get; init; }

    /// <summary>
    /// The order's version when the event was raised. Delivery has no per-entity order (batches publish concurrently and
    /// retries take their own lane), so a consumer compares versions and drops stale events.
    /// </summary>
    public int Version { get; init; } = 1;

    Guid? IOutboxCorrelated.CorrelationId => OrderId;
}

/// <summary>Published when an order is cancelled. Written through an explicit EF unit of work, not the interceptor.</summary>
public sealed record OrderCancelled : OutboxEvent, IOutboxCorrelated
{
    public const int TypeId = 2;

    public Guid OrderId { get; init; }
    public string Reason { get; init; } = "";
    public int Version { get; init; }

    Guid? IOutboxCorrelated.CorrelationId => OrderId;
}

/// <summary>The RabbitMQ names producer and consumer agree on. The application owns its topology.</summary>
public static class OrderTopology
{
    public const string Exchange = "sample.orders";
    public const string OrderPlacedRoutingKey = "order.placed";
    public const string OrderCancelledRoutingKey = "order.cancelled";

    public const string ShippingOrderPlacedQueue = "sample.shipping.order-placed";
    public const string ShippingOrderCancelledQueue = "sample.shipping.order-cancelled";
    public const string BillingOrderPlacedQueue = "sample.billing.order-placed";

    /// <summary>
    /// Every queue that must receive the exchange's events, with its routing key. The worker declares them before it
    /// publishes: RabbitMQ drops a message for a binding that does not exist yet, even when another queue took it and the
    /// broker confirmed it, so a consumer that starts after the first publish would never see that event.
    /// </summary>
    public static readonly IReadOnlyList<(string Queue, string RoutingKey)> Subscriptions =
    [
        (ShippingOrderPlacedQueue, OrderPlacedRoutingKey),
        (ShippingOrderCancelledQueue, OrderCancelledRoutingKey),
        (BillingOrderPlacedQueue, OrderPlacedRoutingKey),
    ];

    /// <summary>For <c>RabbitMqOutboxPublisherOptions.RoutingKeyForType</c>; null falls back to the default routing key.</summary>
    public static string? RoutingKeyFor(int typeId) => typeId switch
    {
        OrderPlaced.TypeId => OrderPlacedRoutingKey,
        OrderCancelled.TypeId => OrderCancelledRoutingKey,
        _ => null,
    };
}
