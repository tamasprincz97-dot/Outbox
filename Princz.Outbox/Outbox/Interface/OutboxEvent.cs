using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.Interface;

/// <summary>
/// An event with its id already set: a time-ordered ULID created with the event. Ordered ids keep the outbox's primary-key
/// inserts at the end of the index. Set <see cref="OutboxMessageId"/> to keep an id the event already has.
/// </summary>
public abstract record OutboxEvent : IOutboxEvent
{
    public Guid OutboxMessageId { get; init; } = OutboxMessageIds.New();
}
