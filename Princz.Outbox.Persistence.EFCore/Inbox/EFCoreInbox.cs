using CommunityToolkit.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Persistence.EFCore;

/// <summary>The inbox claim on the caller's own EF transaction.</summary>
public static class EFCoreInbox
{
    /// <summary>
    /// Inserts the dedup marker in the context's current transaction; see <see cref="NpgsqlInbox.TryClaimAsync(NpgsqlConnection, NpgsqlTransaction, Guid, int, CancellationToken)"/>.
    /// True: new, so write the business changes through this context and commit. False: a marker already exists, so skip it.
    /// </summary>
    /// <remarks>The marker goes to the inbox table that the model maps. A context that does not map it uses the schema <c>outbox</c>: in a
    /// service with another schema, map the table or call <see cref="NpgsqlInbox.TryClaimAsync(NpgsqlConnection, NpgsqlTransaction, Guid, int, string, CancellationToken)"/>.</remarks>
    /// <exception cref="InvalidOperationException">The context has no current transaction: the marker would commit at once
    /// and a failed handler could not release it.</exception>
    /// <exception cref="NotSupportedException">The context does not use a PostgreSQL connection and transaction from Npgsql.</exception>
    public static ValueTask<bool> TryClaimInboxAsync(this DbContext context, Guid messageId, int consumerId, CancellationToken ct = default) =>
        TryClaimInboxAsync(context, messageId, consumerId, null, ct);

    /// <summary>
    /// Claims the inbox marker in the active EF transaction and runs the handler only for a new message.
    /// True means the handler ran; false means the marker already exists. Either result requires a successful
    /// caller-owned transaction commit before acknowledging the delivery.
    /// </summary>
    /// <remarks>
    /// The caller owns SaveChanges, commit, rollback, disposal and execution-strategy retries for the whole transaction.
    /// Roll back the transaction after any exception and allow redelivery. Use a fresh context for every retried unit.
    /// The optional lock-wait timeout applies only to the marker claim.
    /// </remarks>
    public static async ValueTask<bool> ProcessInboxInTransactionAsync<TState>(this DbContext context, Guid messageId, int consumerId,
        Func<DbContext, TState, CancellationToken, ValueTask> handler, TState state, TimeSpan? lockWaitTimeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var milliseconds = NpgsqlInboxInsert.ValidateLockWaitTimeout(lockWaitTimeout);
        if (!await TryClaimInboxAsync(context, messageId, consumerId, milliseconds, ct)) return false;
        await handler(context, state, ct);
        return true;
    }

    private static ValueTask<bool> TryClaimInboxAsync(DbContext context, Guid messageId, int consumerId,
        int? lockWaitMilliseconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Database.CurrentTransaction is not { } transaction)
        {
            return ThrowHelper.ThrowInvalidOperationException<ValueTask<bool>>(
                "Begin a transaction on the context before claiming an inbox message, so the marker commits with the business writes.");
        }

        if (context.Database.GetDbConnection() is not NpgsqlConnection connection || transaction.GetDbTransaction() is not NpgsqlTransaction npgsqlTransaction)
            throw new NotSupportedException("Inbox claims require a PostgreSQL connection and transaction from Npgsql.");

        return NpgsqlInbox.TryClaimAsync(connection, npgsqlTransaction, messageId, consumerId, OutboxModelLayout.InboxSchemaOf(context.Model),
            lockWaitMilliseconds, ct);
    }
}
