
namespace Princz.Outbox;

/// <summary>
/// An event with its id already set: a time-ordered ULID created with the event. Ordered ids keep the outbox's primary-key
/// inserts at the end of the index. Set <see cref="OutboxMessageId"/> to keep an id the event already has.
/// </summary>
/// <remarks>
/// A copy made with a <c>with</c> expression is a new event and gets a new id, so the inbox does not drop it as a duplicate
/// of the original. To keep the original's id, set it in the same expression: <c>e with { OutboxMessageId = e.OutboxMessageId }</c>.
/// </remarks>
public abstract record OutboxEvent : IOutboxEvent
{
    protected OutboxEvent() { }

    /// <summary>Copies <paramref name="original"/> except its id, which is new.</summary>
    // A record copy constructor runs no member initializers, so the id is set here.
    protected OutboxEvent(OutboxEvent original) => OutboxMessageId = OutboxMessageIds.New();

    public Guid OutboxMessageId { get; init; } = OutboxMessageIds.New();
}
