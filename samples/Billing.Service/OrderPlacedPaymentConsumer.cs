using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Transport.MassTransit;
using Samples.Contracts;

namespace Samples.Billing.Service;

/// <summary>
/// Opens a pending payment for each placed order, through the direct Npgsql inbox (<c>AddNpgsqlInboxServices</c>): the
/// handler enlists its command in <see cref="IInboxProcessingSession.Transaction"/>, and the base class commits it with the
/// inbox marker. The handler must not commit, roll back or dispose that transaction.
/// </summary>
public sealed class OrderPlacedPaymentConsumer(IInboxRepository inbox, ILogger<InboxConsumer<OrderPlaced>> logger)
    : InboxConsumer<OrderPlaced>(inbox, logger)
{
    /// <summary>
    /// The inbox key is (message id, consumer id). The default id hashes the full type name, so renaming or moving this
    /// class would make messages still inside the inbox retention look new. A fixed value survives refactoring.
    /// </summary>
    protected override int ConsumerId => 0x42_494C4C; // "BILL"

    protected override async Task ConsumeMessage(OrderPlaced message, IInboxProcessingSession session, CancellationToken ct)
    {
        var transaction = (NpgsqlTransaction)session.Transaction;
        await using var insert = new NpgsqlCommand(
            "INSERT INTO payments (order_id, message_id, amount, status) VALUES ($1, $2, $3, 'pending')",
            transaction.Connection, transaction)
        {
            Parameters = { new() { Value = message.OrderId }, new() { Value = message.OutboxMessageId }, new() { Value = message.Total } },
        };
        await insert.ExecuteNonQueryAsync(ct);
    }
}
