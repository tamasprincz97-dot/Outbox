namespace Princz.Messaging;

/// <summary>
/// Says for a handler class which of its messages belong together. In one process, messages with one key are handled one at a time. With
/// <see cref="IHandleInTransaction{T}"/> this holds for the transactions of all instances.
/// </summary>
/// <remarks>
/// <code>
/// public sealed class ShipOrder : IHandle&lt;OrderPlaced&gt;, IHandleByKey&lt;OrderPlaced, Guid&gt;
/// {
///     public static Guid KeyOf(OrderPlaced message) => message.OrderId;
/// }
/// </code>
/// <para>A class with a key has one for each of its messages, all of one type: <see cref="Guid"/>, <see cref="int"/>, <see cref="long"/> or
/// <see cref="string"/>, or the nullable form. Return null for a message that need not wait, never <see cref="Guid.Empty"/> or an empty
/// string: all messages with those wait for each other.</para>
/// <para>A deployment runs two processes for a while, also for a service with one instance. So keep <see cref="MessageContext.ExecuteOne"/> with
/// a version check in an <see cref="IHandle{T}"/> class, or stop the old process first.</para>
/// <para>A handler that ignores its cancellation is left behind after its time limit, and the next message of its key begins. The old one can
/// commit nothing, but its calls to other systems can overlap with the next one: give them an idempotency key. In an
/// <see cref="IHandleInTransaction{T}"/> class the next one begins when PostgreSQL has ended the old transaction.</para>
/// <para>A key belongs to one handler class: two classes that change the same order do not wait for each other.</para>
/// <para>All instances need the same database and the same <see cref="KeyOf"/>. While a deployment adds or changes a key, old and new instances
/// do not wait for each other.</para>
/// <para>A message that failed comes back behind later ones of its key.</para>
/// </remarks>
/// <typeparam name="T">A message that the class handles.</typeparam>
/// <typeparam name="TKey">The type of the key. For an id type of your own, return its value.</typeparam>
public interface IHandleByKey<T, TKey>
{
    /// <summary>The key of <paramref name="message"/>, or null when it waits for no other.</summary>
    /// <remarks>Only read the message, and never wait: this runs outside the time limit, and until it returns no other message of the class
    /// begins. An exception fails the message as one of the handler does.</remarks>
    /// <param name="message">The message. The handler gets the same object.</param>
    static abstract TKey KeyOf(T message);
}
