using System.Collections.Frozen;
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
    /// Await the returned value exactly once: it comes from a pool and is reused after it is read.
    /// </summary>
    /// <param name="connection">The open connection of <paramref name="transaction"/>.</param>
    /// <param name="transaction">The caller's transaction; the caller commits or rolls it back.</param>
    /// <param name="messageId">The message's outbox id; never <see cref="Guid.Empty"/>.</param>
    /// <param name="consumerId">A stable id of the consumer, for example <c>InboxConsumerId.Of(typeof(MyHandler))</c>.</param>
    /// <param name="ct">Cancels the claim.</param>
    /// <exception cref="ArgumentException">The message id is empty or the active transaction does not belong to the supplied connection.</exception>
    public static ValueTask<bool> TryClaimAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid messageId, int consumerId,
        CancellationToken ct = default) =>
        TryClaimAsync(connection, transaction, messageId, consumerId, OutboxSchemaName.Default, ct);

    /// <summary>
    /// <see cref="TryClaimAsync(NpgsqlConnection, NpgsqlTransaction, Guid, int, CancellationToken)"/> on the inbox table of
    /// <paramref name="schema"/>, for a service that has set <c>AddOutboxSchema</c>. This static call cannot see that setting, so
    /// pass the same name. Two services must never share an inbox table.
    /// </summary>
    public static ValueTask<bool> TryClaimAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid messageId, int consumerId,
        string schema, CancellationToken ct = default) =>
        TryClaimAsync(connection, transaction, messageId, consumerId, schema, null, ct);

    internal static ValueTask<bool> TryClaimAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid messageId, int consumerId,
        string schema, int? lockWaitMilliseconds, CancellationToken ct)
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

        return NpgsqlInboxInsert.TryInsertAsync(NpgsqlInboxCommands.For(schema), connection, transaction, messageId, consumerId, lockWaitMilliseconds, ct);
    }

    /// <summary>
    /// Claims a group of deliveries in one statement on <paramref name="transaction"/>, so a consumer can process the group
    /// and commit once: one round trip for the markers and one durable commit for the group instead of one per message.
    /// Returns the ids that are new. Process only those, in the same transaction, then commit; every marker commits with the
    /// business writes. An id that is missing from the result already has a marker (a duplicate), or was repeated in
    /// <paramref name="messageIds"/> and is returned once. A rollback removes every new marker, so the whole group can be
    /// claimed again on redelivery: after a handler fails, roll back and process the group one message at a time to find it.
    /// </summary>
    /// <remarks>
    /// The markers are inserted in id order, so transactions that claim overlapping groups wait for each other and do not
    /// deadlock. Acknowledge the deliveries (ack, store the offset) only after the commit. The rest is as for
    /// <see cref="TryClaimAsync(NpgsqlConnection, NpgsqlTransaction, Guid, int, CancellationToken)"/>, including: await the
    /// returned value exactly once.
    /// </remarks>
    /// <param name="connection">The open connection of <paramref name="transaction"/>.</param>
    /// <param name="transaction">The caller's transaction; the caller commits or rolls it back.</param>
    /// <param name="messageIds">The outbox ids of the deliveries; none is <see cref="Guid.Empty"/>. Not kept after the call.</param>
    /// <param name="consumerId">A stable id of the consumer, for example <c>InboxConsumerId.Of(typeof(MyHandler))</c>.</param>
    /// <param name="ct">Cancels the claim.</param>
    /// <exception cref="ArgumentException">An id is empty or the active transaction does not belong to the supplied connection.</exception>
    public static ValueTask<IReadOnlySet<Guid>> TryClaimManyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] messageIds, int consumerId, CancellationToken ct = default) =>
        TryClaimManyAsync(connection, transaction, messageIds, consumerId, OutboxSchemaName.Default, ct);

    /// <summary>
    /// <see cref="TryClaimManyAsync(NpgsqlConnection, NpgsqlTransaction, Guid[], int, CancellationToken)"/> on the inbox table of
    /// <paramref name="schema"/>, for a service that has set <c>AddOutboxSchema</c>. This static call cannot see that setting, so
    /// pass the same name.
    /// </summary>
    public static ValueTask<IReadOnlySet<Guid>> TryClaimManyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] messageIds, int consumerId, string schema, CancellationToken ct = default)
    {
        var commands = NpgsqlInboxCommands.For(schema);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(messageIds);
        if (Array.IndexOf(messageIds, Guid.Empty) >= 0)
        {
            ThrowHelper.ThrowArgumentException(nameof(messageIds),
                "A message id is Guid.Empty. Give every message its own id, for example Guid.CreateVersion7().");
        }

        if (!ReferenceEquals(transaction.Connection, connection))
            ThrowHelper.ThrowArgumentException(nameof(transaction), "Pass an active transaction from the supplied connection.");

        return messageIds.Length == 0
            ? new ValueTask<IReadOnlySet<Guid>>(FrozenSet<Guid>.Empty)
            : NpgsqlInboxInsertMany.InsertAsync(commands, connection, transaction, messageIds, consumerId, null, ct);
    }
}
