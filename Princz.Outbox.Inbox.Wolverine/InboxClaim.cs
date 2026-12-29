using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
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
    /// <summary>Claims the marker in the open transaction of <paramref name="context"/>; stops the handler for a duplicate.</summary>
    /// <exception cref="ArgumentException">The message has no usable id.</exception>
    public static async Task<HandlerContinuation> BeforeAsync(Envelope envelope, TDbContext context, int consumerId, ILogger logger,
        CancellationToken ct)
    {
        // For an event of this library the id in the body is the key, as in InboxConsumer<T>. Wolverine keeps it when it relays the
        // message to a local queue, where the envelope gets a new id.
        Guid messageId;
        if (envelope.Message is IOutboxEvent message) messageId = message.OutboxMessageId;
        else if (envelope.Headers.ContainsKey(GeneratedIdPolicy.Header))
            throw new ArgumentException("The transport delivered no message id that is a GUID, so Wolverine made up a new one for this " +
                "delivery, and a second delivery would not be recognised. The producer must send a GUID as the message id.", nameof(envelope));
        else messageId = envelope.Id;

        if (await context.TryClaimInboxAsync(messageId, consumerId, ct))
        {
            OutboxInstrumentation.InboxMessagesProcessed.Add(1);
            return HandlerContinuation.Continue;
        }

        OutboxInstrumentation.InboxDuplicatesDetected.Add(1);
        OutboxLogger.LogInboxDuplicateMessage(logger, messageId);
        return HandlerContinuation.Stop;
    }

    /// <summary>
    /// Runs after the save and before the commit. PostgreSQL answers the commit of a transaction it has aborted with a rollback,
    /// which Npgsql reports as success: the message would be acknowledged with nothing stored. This makes such a delivery fail.
    /// </summary>
    /// <exception cref="InvalidOperationException">The save left changes or events unsaved, or the handler ended the transaction.</exception>
    public static Task AfterAsync(TDbContext context, CancellationToken ct)
    {
        EFCoreCheckedSave.ThrowIfUnsaved(context);
        return EFCoreCheckedSave.CheckWithNextCommandAsync(context.Database.CurrentTransaction ?? throw new InvalidOperationException(
            "The handler ended the transaction that holds its inbox marker. Leave the commit and the rollback to Wolverine."), ct);
    }
}
