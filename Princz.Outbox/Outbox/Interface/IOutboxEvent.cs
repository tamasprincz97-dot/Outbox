namespace Princz.Outbox.Outbox.Interface
{
    public interface IOutboxEvent
    {
        /// <summary>
        /// The message's one id: the outbox row id, the transport message id and the inbox deduplication key. It must be
        /// time-ordered and new for every event: a ULID (<see cref="Utils.OutboxMessageIds.New()"/>, what
        /// <see cref="OutboxEvent"/> sets) or a UUIDv7 (<see cref="Guid.CreateVersion7()"/>). The outbox stores no other time:
        /// the first 48 bits of the id are the enqueue time, ordering, the oldest-pending gauge and monitoring read it.
        /// Every writer rejects, with an <see cref="ArgumentException"/> naming the id, an empty id and any id whose time is
        /// before 2020-01-01 or after now + <see cref="Options.OutboxOptions.MaxIdClockSkew"/> (a random v4 id fails this).
        /// Business or deterministic deduplication keys belong in the consumer's inbox key, not in this id.
        /// </summary>
        public Guid OutboxMessageId { get; }
    }
}
