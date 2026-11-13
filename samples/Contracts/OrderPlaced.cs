using Princz.Outbox;

namespace Samples.Contracts;

/// <summary>
/// Published once an order is stored. <see cref="OutboxEvent"/> gives it a new time-ordered
/// <see cref="IOutboxEvent.OutboxMessageId"/>: the outbox row id, the AMQP message-id and the consumer's inbox key.
/// </summary>
/// <remarks>No <c>required</c> members: during a rolling deploy an older payload may lack a newer member.</remarks>
public sealed record OrderPlaced : OutboxEvent
{
    /// <summary>The stable type id stored in each outbox row. Never reuse or change it while rows of it may exist.</summary>
    public const int TypeId = 1;

    public Guid OrderId { get; init; }
    public string Customer { get; init; } = "";
    public decimal Total { get; init; }
}

/// <summary>The RabbitMQ names producer and consumer agree on. The application owns its topology.</summary>
public static class OrderTopology
{
    public const string Exchange = "sample.orders";
    public const string OrderPlacedRoutingKey = "order.placed";
}
