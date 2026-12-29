using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Princz.Outbox.Persistence.EFCore;
using Wolverine;

namespace Princz.Outbox.Inbox.Wolverine;

/// <summary>
/// The claim that <see cref="WolverineInboxExtensions.UseHandlerInbox{TDbContext}"/> puts in front of a handler. Public only
/// because the code that Wolverine generates calls it.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class InboxClaim<TDbContext> where TDbContext : DbContext
{
    /// <summary>
    /// Claims the marker in the open transaction of <paramref name="context"/>; stops the handler for a duplicate. Returns the
    /// transaction too, for the checks around the save.
    /// </summary>
    /// <exception cref="ArgumentException">The message has no usable id.</exception>
    public static async Task<(HandlerContinuation, IDbContextTransaction)> BeforeAsync(Envelope envelope, TDbContext context,
        int consumerId, ILogger logger, CancellationToken ct)
    {
        // For an event of this library the id in the body is the key, as in InboxConsumer<T>. Wolverine keeps it when it relays the
        // message to a local queue, where the envelope gets a new id.
        Guid messageId;
        if (envelope.Message is IOutboxEvent message) messageId = message.OutboxMessageId;
        else if (GeneratedIdPolicy.IsGenerated(envelope))
            throw new ArgumentException("The transport delivered no message id that is a GUID, so Wolverine made up a new one for this " +
                "delivery, and a second delivery would not be recognised. The producer must send a GUID as the message id.", nameof(envelope));
        else messageId = envelope.Id;

        var claimed = await context.TryClaimInboxAsync(messageId, consumerId, ct);
        var transaction = context.Database.CurrentTransaction!; // ! The claim fails without one.
        if (claimed)
        {
            OutboxInstrumentation.InboxMessagesProcessed.Add(1);
            return (HandlerContinuation.Continue, transaction);
        }

        OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
        OutboxLogger.LogInboxDuplicateMessage(logger, messageId);
        return (HandlerContinuation.Stop, transaction);
    }

    /// <summary>
    /// Runs directly before Wolverine's save. When the handler has ended the transaction, the marker is gone or already committed, and
    /// the save would store the effect alone, in another transaction or in none.
    /// </summary>
    /// <exception cref="InvalidOperationException">The transaction of the marker is not the current one any more.</exception>
    public static void BeforeSave(TDbContext context, IDbContextTransaction transaction)
    {
        // The second condition finds a connection that was closed below EF, which keeps its transaction object then.
        if (context.Database.CurrentTransaction != transaction || !IsOpen(context, transaction))
            throw new InvalidOperationException("The handler ended the transaction that holds its inbox marker, so nothing more is saved. " +
                "Leave the commit and the rollback to Wolverine.");
    }

    /// <summary>
    /// Runs after the save and before the commit. PostgreSQL answers the commit of a transaction it has aborted with a rollback,
    /// which Npgsql reports as success: the message would be acknowledged with nothing stored. This makes such a delivery fail.
    /// </summary>
    /// <exception cref="InvalidOperationException">The save left changes or events unsaved, or something ended the transaction during it.</exception>
    public static Task AfterAsync(TDbContext context, IDbContextTransaction transaction, CancellationToken ct)
    {
        BeforeSave(context, transaction);
        EFCoreCheckedSave.ThrowIfUnsaved(context);
        return EFCoreCheckedSave.CheckWithNextCommandAsync(transaction, ct);
    }

    private static bool IsOpen(TDbContext context, IDbContextTransaction transaction)
    {
        try
        {
            var inner = transaction.GetDbTransaction();
            // Npgsql throws here when the transaction has ended, also by its own Rollback or by SQL text, and keeps Connection.
            _ = inner.IsolationLevel;
            return inner.Connection == context.Database.GetDbConnection();
        }
        catch (InvalidOperationException) { return false; }
    }
}
