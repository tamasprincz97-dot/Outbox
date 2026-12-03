using CommunityToolkit.Diagnostics;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>The inbox claim on a transaction the caller owns, for handlers that already run in their own unit of work.</summary>
public static class NpgsqlInbox
{
    /// <summary>
    /// Inserts the dedup marker of (<paramref name="messageId"/>, <paramref name="consumerId"/>) in <paramref name="transaction"/>.
    /// True: the message is new, so process it in the same transaction and commit; the marker commits with the business writes.
    /// False: the marker already exists, possibly from an earlier claim in this transaction. A rollback removes a new marker,
    /// so redelivery can claim it again. A concurrent claim of the same key waits for the transaction that holds it. At higher
    /// isolation levels, PostgreSQL can report a serialization failure instead of returning false.
    /// Under a retrying execution strategy, run the claim and the handler as one retried unit, on a new transaction each attempt.
    /// </summary>
    /// <param name="connection">The open connection of <paramref name="transaction"/>.</param>
    /// <param name="transaction">The caller's transaction; the caller commits or rolls it back.</param>
    /// <param name="messageId">The message's outbox id; never <see cref="Guid.Empty"/>.</param>
    /// <param name="consumerId">A stable id of the consumer, for example <c>InboxConsumerId.Of(typeof(MyHandler))</c>.</param>
    /// <param name="ct">Cancels the claim.</param>
    /// <exception cref="ArgumentException">The message id is empty or the active transaction does not belong to the supplied connection.</exception>
    public static ValueTask<bool> TryClaimAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid messageId, int consumerId,
        CancellationToken ct = default) =>
        TryClaimAsync(connection, transaction, messageId, consumerId, null, ct);

    internal static ValueTask<bool> TryClaimAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid messageId, int consumerId,
        int? lockWaitMilliseconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        // A producer outside this library may leave the id unset; deduplicating on it would drop every later message.
        if (messageId == Guid.Empty)
        {
            ThrowHelper.ThrowArgumentException(nameof(messageId),
                "The message id is Guid.Empty. Give every message its own id, for example Guid.CreateVersion7().");
        }

        // Npgsql executes commands on the connection's active transaction. Assigning Command.Transaction does not enforce the pairing.
        if (!ReferenceEquals(transaction.Connection, connection))
            ThrowHelper.ThrowArgumentException(nameof(transaction), "Pass an active transaction from the supplied connection.");

        return NpgsqlInboxInsert.TryInsertAsync(connection, transaction, messageId, consumerId, lockWaitMilliseconds, ct);
    }
}
