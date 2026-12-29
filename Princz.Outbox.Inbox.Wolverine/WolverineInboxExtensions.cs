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
    /// This one call also calls <c>AutoApplyTransactions()</c>. The claim comes before all middleware of the handler, whether the
    /// host adds it before or after this call, by an attribute or in <c>Configure(HandlerChain)</c>. The host still calls
    /// <c>UseEntityFrameworkCoreTransactions()</c> and stores Wolverine's messages in the database
    /// (<c>PersistMessagesWithPostgresql</c>), because Wolverine's transaction needs both.
    /// </para>
    /// <para>
    /// The message id is <see cref="IOutboxEvent.OutboxMessageId"/> for a message that implements <see cref="IOutboxEvent"/>, and
    /// otherwise the id that the transport delivered (<see cref="Envelope.Id"/>). A message without a usable id fails before the
    /// handler runs. That includes a message for which Wolverine makes up a new id at each delivery: on RabbitMQ one whose message
    /// id is missing or not a GUID, on Kafka one without Wolverine's id header unless the listener is durable, and a CloudEvents
    /// message whose id is not a GUID. An id that a mapper of the application for Amazon SQS makes up is not found.
    /// </para>
    /// <para>
    /// The start of the host fails for a handler that cannot be protected; the error names the handler and the way out. Among
    /// them are a handler that returns a message, which Wolverine would publish itself after the commit and outside the outbox
    /// (stage it as an outbox event instead), two handlers with one consumer number, and a handler object of
    /// <c>AddMessageHandler</c>. Code that was generated in advance must be generated again with the inbox: with
    /// <c>TypeLoadMode.Static</c> the start fails until then. Not found: a message sent through an injected <see cref="IMessageBus"/>
    /// or a returned side effect, and another DbContext that only a factory registration resolves.
    /// </para>
    /// <para>
    /// The handler must leave the transaction to Wolverine. When it rolls back, closes or replaces it, the delivery fails and
    /// nothing more is saved. What it commits itself, or writes itself after it ended the transaction, stays stored. Transaction
    /// commands that it sends as SQL text are not found.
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
