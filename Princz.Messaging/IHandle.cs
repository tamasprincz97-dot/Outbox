namespace Princz.Messaging;

/// <summary>
/// Handles one kind of message by recording what it causes: statements and events. The runtime commits them with the message's
/// inbox marker, together with those of the other messages of the group, in one round trip.
/// </summary>
/// <remarks>
/// <para>Nothing is written while the handler runs. It may read, for example through an injected <c>NpgsqlDataSource</c>, but it
/// holds no locks; a write that depends on what was read belongs in <see cref="MessageContext.ExecuteOne"/>.</para>
/// <para>A handler whose constructor asks only for singletons is one instance for the process, called for several messages at the
/// same time. Any other handler comes from a scope of its own for each group, with its scoped services, such as a <c>DbContext</c>. It gets a
/// new scope when it runs again.</para>
/// <para>What is recorded takes effect once for each message. A call to another system can repeat.</para>
/// </remarks>
/// <typeparam name="T">The message, with a <see cref="Princz.Outbox.MessageAttribute"/>.</typeparam>
public interface IHandle<in T>
{
    /// <summary>Handles <paramref name="message"/>. An exception drops what it recorded, and the broker delivers the message again.</summary>
    /// <param name="message">The message.</param>
    /// <param name="context">Records statements and events. Valid until the returned task ends, and not for two calls at a time.</param>
    /// <param name="ct">Canceled when the service stops and no longer waits for its handlers.</param>
    ValueTask HandleAsync(T message, MessageContext context, CancellationToken ct);
}
