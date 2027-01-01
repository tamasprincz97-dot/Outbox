namespace Princz.Messaging;

/// <summary>
/// Handles one kind of message in an open database transaction, for a handler that locks rows, needs a stricter isolation level, or saves
/// what it read. The runtime has claimed the inbox marker of the message in this transaction, and commits it with everything that the
/// handler wrote and published.
/// </summary>
/// <remarks>
/// <para>Prefer <see cref="IHandle{T}"/> where it is enough: it holds no connection while the handler runs, and commits many messages in
/// one round trip. This one takes a connection for each message until it is committed, and three round trips besides those of the handler.</para>
/// <para>The runtime begins and ends the transaction. A handler that ends it makes its message a dead letter.</para>
/// <para>After a deadlock or a serialization failure the handler runs again, up to three times, in a new transaction and a new scope. What
/// it does in the database takes effect once for each message. A call to another system can repeat, and holds the locks while it waits.</para>
/// <para>The scope is as for <see cref="IHandle{T}"/>, for each message instead of each group.</para>
/// <para>The package Princz.Messaging.EntityFrameworkCore brings a context of EF Core into the transaction, and saves it: <c>context.Db&lt;TContext&gt;()</c>.</para>
/// </remarks>
/// <typeparam name="T">The message, with a <see cref="Princz.Outbox.MessageAttribute"/>.</typeparam>
public interface IHandleInTransaction<in T>
{
    /// <summary>Handles <paramref name="message"/>. An exception rolls everything back, and the broker delivers the message again.</summary>
    /// <param name="message">The message.</param>
    /// <param name="context">The transaction. Valid until the returned task ends, and not for two calls at a time.</param>
    /// <param name="ct">Canceled when the handler is over its time, and when the service stops and no longer waits for its handlers.</param>
    ValueTask HandleAsync(T message, TransactionContext context, CancellationToken ct);
}
