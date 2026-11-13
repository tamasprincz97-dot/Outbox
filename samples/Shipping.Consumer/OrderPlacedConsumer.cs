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
    protected override Task ConsumeMessage(OrderPlaced message, IInboxProcessingSession session, CancellationToken ct)
    {
        // Track the business write on the session's context; the base class saves and commits it with the marker.
        // Do not call SaveChanges or commit here.
        var db = (ShippingDbContext)session.DbContext!;
        db.Shipments.Add(new Shipment
        {
            OrderId = message.OrderId,
            MessageId = message.OutboxMessageId,
            Customer = message.Customer,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        return Task.CompletedTask;
    }
}
