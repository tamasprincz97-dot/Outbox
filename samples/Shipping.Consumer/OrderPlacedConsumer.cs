using CommunityToolkit.Diagnostics;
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
        // Write through the session's context: the statement runs in the inbox transaction, and the base class commits it
        // with the marker. Do not commit here.
        var db = (ShippingDbContext)session.DbContext!;
        // One statement, not a check and an insert: the cancellation runs on its own endpoint, maybe at the same moment.
        // A shipment that already exists (a cancellation came first, with a newer version) is kept. A concurrent insert of
        // the same order makes this one wait for it and then take the conflict branch, so neither delivery faults.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO shipments (order_id, message_id, customer, created_at, status, order_version)
            VALUES ({message.OrderId}, {message.OutboxMessageId}, {message.Customer}, {DateTimeOffset.UtcNow},
                    {ShipmentStatus.Pending}, {message.Version})
            ON CONFLICT (order_id) DO NOTHING
            """, ct);
    }
}

public sealed class OrderPlacedBatchConsumer(IInboxRepository inbox) : InboxBatchConsumer<OrderPlaced>(inbox)
{
    // Both handlers serve the same queue and business operation. Keep deduplication across a configuration change.
    private static readonly int OrderPlacedConsumerId = InboxConsumerId.Of(typeof(OrderPlacedConsumer));

    protected override int ConsumerId => OrderPlacedConsumerId;

    protected override Task ConsumeMessages(IReadOnlyList<OrderPlaced> messages, IInboxBatchProcessingSession session,
        CancellationToken ct)
    {
        var orderIds = new Guid[messages.Count];
        var messageIds = new Guid[messages.Count];
        var customers = new string[messages.Count];
        var versions = new int[messages.Count];
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            orderIds[index] = message.OrderId;
            messageIds[index] = message.OutboxMessageId;
            customers[index] = message.Customer;
            versions[index] = message.Version;
        }

        // Keep the first delivery per order and insert in order ID order so overlapping batches take locks consistently.
        var db = (ShippingDbContext)session.DbContext!;
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO shipments (order_id, message_id, customer, created_at, status, order_version)
            SELECT DISTINCT ON (delivery.order_id)
                   delivery.order_id, delivery.message_id, delivery.customer, {DateTimeOffset.UtcNow},
                   {ShipmentStatus.Pending}, delivery.order_version
            FROM unnest({orderIds}::uuid[], {messageIds}::uuid[], {customers}::text[], {versions}::integer[])
                 WITH ORDINALITY AS delivery(order_id, message_id, customer, order_version, position)
            ORDER BY delivery.order_id, delivery.position
            ON CONFLICT (order_id) DO NOTHING
            """, ct);
    }
}

/// <summary>
/// Cancels the shipment. A cancellation that overtakes its OrderPlaced records the cancelled shipment first, and the late
/// OrderPlaced then finds it and changes nothing. A stale event (version at or below the stored one) changes nothing.
/// </summary>
public sealed class OrderCancelledConsumer(IInboxRepository inbox, ILogger<InboxConsumer<OrderCancelled>> logger)
    : InboxConsumer<OrderCancelled>(inbox, logger)
{
    protected override async Task ConsumeMessage(OrderCancelled message, IInboxProcessingSession session, CancellationToken ct)
    {
        var db = (ShippingDbContext)session.DbContext!;
        // An upsert, for the same race as OrderPlacedConsumer's insert. The version check sits in the conflict branch, so it
        // reads the row under its lock; only status and version change, so paid_at and the customer stay.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO shipments (order_id, message_id, customer, created_at, status, order_version)
            VALUES ({message.OrderId}, {message.OutboxMessageId}, '', {DateTimeOffset.UtcNow},
                    {ShipmentStatus.Cancelled}, {message.Version})
            ON CONFLICT (order_id) DO UPDATE
            SET status = EXCLUDED.status, order_version = EXCLUDED.order_version
            WHERE shipments.order_version < EXCLUDED.order_version
            """, ct);
    }
}

/// <summary>
/// Marks the shipment paid and publishes <see cref="ShipmentReleased"/>. The shipment, the new event and the inbox marker commit
/// together, so a crash before the commit loses none of them, and a redelivery after it does not publish a second event.
/// <see cref="PaymentCaptured"/> comes from the billing service through MassTransitOutboxPublisher, in MassTransit's
/// normal envelope, so its endpoint uses the default deserializer, not raw JSON. The inbox works the same: the key is
/// <see cref="IOutboxEvent.OutboxMessageId"/>, which MassTransit also sends as its MessageId.
/// </summary>
public sealed class PaymentCapturedConsumer(IInboxRepository inbox, ILogger<InboxConsumer<PaymentCaptured>> logger)
    : InboxConsumer<PaymentCaptured>(inbox, logger)
{
    protected override async Task ConsumeMessage(PaymentCaptured message, IInboxProcessingSession session, CancellationToken ct)
    {
        var db = (ShippingDbContext)session.DbContext!;
        // One statement, not a read and a save: a cancellation runs on its own endpoint, maybe at the same moment. The update
        // waits for it and returns the status that then holds, and a later cancellation waits for this transaction.
        var paidAt = new DateTimeOffset(message.CapturedAtUtc, TimeSpan.Zero);
        var statuses = await db.Database.SqlQuery<string>($"""
            UPDATE shipments SET paid_at = {paidAt} WHERE order_id = {message.OrderId} RETURNING status
            """).ToListAsync(ct);
        // Throwing rolls back the marker too, so MassTransit's redelivery tries again once the shipment exists.
        if (statuses.Count == 0) ThrowHelper.ThrowInvalidOperationException($"No shipment for order {message.OrderId} yet");
        // A cancelled shipment is a normal result, not an error: nothing leaves, and the message counts as handled. A cancellation
        // that comes after the release does not take the event back.
        if (statuses[0] == ShipmentStatus.Cancelled) return;
        // Bound to the session's context, which the base class saves and commits. Do not save or commit here.
        OutboxSaveChangesInterceptor.AddPendingMessage(db, new ShipmentReleased { OrderId = message.OrderId });
    }
}
