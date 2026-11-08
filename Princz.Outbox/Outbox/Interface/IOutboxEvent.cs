namespace Princz.Outbox.Outbox.Interface
{
    public interface IOutboxEvent
    {
        /// <summary>
        /// The message's one id: the outbox row id, the transport message id and the inbox deduplication key. Set a new
        /// id for every event, for example with <see cref="Guid.CreateVersion7()"/>. An empty id is rejected.
        /// </summary>
        public Guid OutboxMessageId { get; }
    }
}
