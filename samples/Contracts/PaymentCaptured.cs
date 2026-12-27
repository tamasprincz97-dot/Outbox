using MemoryPack;
using MessagePack;
using Princz.Outbox;

namespace Samples.Contracts;

/// <summary>
/// Published by the billing service when it captures an order's payment. Billing can store it as JSON, MessagePack,
/// MemoryPack or zstd-compressed MemoryPack (its <c>Billing:Serializer</c> setting); MassTransitOutboxPublisher decodes
/// the row and sends MassTransit's normal envelope, so the consumer is the same for every format.
/// </summary>
/// <remarks>
/// MemoryPack writes members by position: add new members only at the end, never remove or reorder one.
/// The MessagePack keys are explicit for the same reason. Implementing <see cref="IOutboxEvent"/> directly (not deriving
/// from <see cref="OutboxEvent"/>) keeps the id inside the generated MemoryPack formatter.
/// </remarks>
[MemoryPackable, MessagePackObject]
public sealed partial record PaymentCaptured : IOutboxEvent, IOutboxCorrelated
{
    public const int TypeId = 10;

    [Key(0)] public Guid OutboxMessageId { get; init; } = Guid.CreateVersion7();
    [Key(1)] public Guid OrderId { get; init; }
    [Key(2)] public decimal Amount { get; init; }
    [Key(3)] public string Currency { get; init; } = "EUR";
    [Key(4)] public DateTime CapturedAtUtc { get; init; }

    [MemoryPackIgnore, IgnoreMember]
    Guid? IOutboxCorrelated.CorrelationId => OrderId;
}

/// <summary>The queues that must receive <see cref="PaymentCaptured"/>; billing declares them before it publishes.</summary>
public static class PaymentTopology
{
    public const string ShippingPaymentCapturedQueue = "sample.shipping.payment-captured";
}

/// <summary>Every event type of the samples with its stable id. Each process registers them once at startup.</summary>
public static class SampleEvents
{
    public static readonly IReadOnlyList<(int Id, Type Type)> All =
    [
        (OrderPlaced.TypeId, typeof(OrderPlaced)),
        (OrderCancelled.TypeId, typeof(OrderCancelled)),
        (PaymentCaptured.TypeId, typeof(PaymentCaptured)),
        (ShipmentReleased.TypeId, typeof(ShipmentReleased)),
    ];
}
