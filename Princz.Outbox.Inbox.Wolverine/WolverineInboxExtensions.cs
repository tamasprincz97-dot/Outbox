using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace Princz.Outbox.Inbox.Wolverine;

/// <summary>Puts the inbox of this library around Wolverine message handlers.</summary>
public static class WolverineInboxExtensions
{
    /// <summary>
    /// Runs each message handler of the host inside the inbox: Wolverine opens a transaction on
    /// <typeparamref name="TDbContext"/>, the marker of (message id, consumer number) is claimed in it before any code of the
    /// handler, and the marker, the handler's changes and its staged outbox events commit together or not at all. A duplicate
    /// is acknowledged without running the handler.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This one call also calls <c>AutoApplyTransactions()</c>. The order of this call, of <c>AutoApplyTransactions()</c> and of
    /// the host's own <c>AddMiddleware</c> calls does not matter. The host still calls
    /// <c>UseEntityFrameworkCoreTransactions()</c> and stores Wolverine's messages in the database
    /// (<c>PersistMessagesWithPostgresql</c>), because Wolverine's transaction needs both.
    /// </para>
    /// <para>
    /// The message id is <see cref="IOutboxEvent.OutboxMessageId"/> for a message that implements <see cref="IOutboxEvent"/>, and
    /// otherwise the id that the transport delivered (<see cref="Envelope.Id"/>). A message without a usable id fails before the
    /// handler runs. That includes a RabbitMQ message whose message id is missing or not a GUID, for which Wolverine makes up a
    /// new id at each delivery.
    /// </para>
    /// <para>
    /// The start of the host fails for a handler that cannot be protected; the error names the handler and the way out. Among
    /// them are a handler that returns a message, which Wolverine would publish itself after the commit and outside the outbox
    /// (stage it as an outbox event instead), and two handlers with one consumer number.
    /// </para>
    /// </remarks>
    /// <typeparam name="TDbContext">The registered context of the handlers. Its database holds the inbox table. A handler that uses no context gets this one.</typeparam>
    /// <param name="options">The options inside <c>UseWolverine</c>.</param>
    /// <param name="consumerId">
    /// The consumer number of a handler class, or null for a handler that stays outside the inbox. By default every handler is
    /// inside, with <see cref="InboxConsumerId.Of(Type)"/>. The number is stored in each marker: return the old number for a
    /// handler class that was renamed or moved, or it runs old messages again.
    /// </param>
    /// <returns><paramref name="options"/>.</returns>
    public static WolverineOptions UseHandlerInbox<TDbContext>(this WolverineOptions options, Func<Type, int?>? consumerId = null)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Policies.AutoApplyTransactions();
        options.Policies.Add(new InboxHandlerPolicy<TDbContext>(consumerId ?? (static handler => InboxConsumerId.Of(handler))));
        options.Policies.Add(new GeneratedIdPolicy());
        return options;
    }
}
