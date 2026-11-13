using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Transport.MassTransit;
using Samples.Contracts;

namespace Samples.Shipping.Consumer;

/// <summary>
/// Creates a shipment for each placed order. <see cref="InboxConsumer{T}"/> first inserts the inbox marker
/// (message id + consumer id) in a transaction; a message already marked is skipped and acknowledged without calling
/// <see cref="ConsumeMessage"/>. The shipment and the marker commit together, so a crash before the commit rolls both back
/// and the redelivery runs the handler again.
/// </summary>
public sealed class OrderPlacedConsumer(IInboxRepository inbox, ILogger<InboxConsumer<OrderPlaced>> logger)
    : InboxConsumer<OrderPlaced>(inbox, logger)
{
    protected override async Task ConsumeMessage(OrderPlaced message, IInboxProcessingSession session, CancellationToken ct)
    {
        // Track the business write on the session's context; the base class saves and commits it with the marker.
        // Do not call SaveChanges or commit here.
        var db = (ShippingDbContext)session.DbContext!;
        // Events of one order can arrive in either order. A cancellation that came first left a newer version: keep it.
        if (await db.Shipments.AnyAsync(s => s.OrderId == message.OrderId, ct)) return;
        db.Shipments.Add(new Shipment
        {
            OrderId = message.OrderId,
            MessageId = message.OutboxMessageId,
            Customer = message.Customer,
            CreatedAt = DateTimeOffset.UtcNow,
            OrderVersion = message.Version,
        });
    }
}

/// <summary>
/// Cancels the shipment. The version check drops a stale event; a cancellation that overtakes its OrderPlaced records the
/// cancelled shipment first, and the late OrderPlaced then finds it and changes nothing.
/// </summary>
public sealed class OrderCancelledConsumer(IInboxRepository inbox, ILogger<InboxConsumer<OrderCancelled>> logger)
    : InboxConsumer<OrderCancelled>(inbox, logger)
{
    protected override async Task ConsumeMessage(OrderCancelled message, IInboxProcessingSession session, CancellationToken ct)
    {
        var db = (ShippingDbContext)session.DbContext!;
        var shipment = await db.Shipments.FirstOrDefaultAsync(s => s.OrderId == message.OrderId, ct);
        if (shipment is null)
        {
            db.Shipments.Add(new Shipment
            {
                OrderId = message.OrderId, MessageId = message.OutboxMessageId, CreatedAt = DateTimeOffset.UtcNow,
                Status = ShipmentStatus.Cancelled, OrderVersion = message.Version,
            });
            return;
        }
        if (message.Version <= shipment.OrderVersion) return; // stale
        shipment.Status = ShipmentStatus.Cancelled;
        shipment.OrderVersion = message.Version;
    }
}

/// <summary>
/// Marks the shipment paid. This event comes from the billing service through MassTransitOutboxPublisher, in MassTransit's
/// normal envelope, so its endpoint uses the default deserializer, not raw JSON. The inbox works the same: the key is
/// <see cref="IOutboxEvent.OutboxMessageId"/>, which MassTransit also sends as its MessageId.
/// </summary>
public sealed class PaymentCapturedConsumer(IInboxRepository inbox, ILogger<InboxConsumer<PaymentCaptured>> logger)
    : InboxConsumer<PaymentCaptured>(inbox, logger)
{
    protected override async Task ConsumeMessage(PaymentCaptured message, IInboxProcessingSession session, CancellationToken ct)
    {
        var db = (ShippingDbContext)session.DbContext!;
        // Throwing rolls back the marker too, so MassTransit's redelivery tries again once the shipment exists.
        var shipment = await db.Shipments.FirstOrDefaultAsync(s => s.OrderId == message.OrderId, ct)
            ?? throw new InvalidOperationException($"No shipment for order {message.OrderId} yet");
        shipment.PaidAt = new DateTimeOffset(message.CapturedAtUtc, TimeSpan.Zero);
    }
}
