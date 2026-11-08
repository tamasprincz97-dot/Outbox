namespace Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId
{
    [Obsolete("Row ids are the event's OutboxMessageId, so the library no longer generates ids. Create them with Guid.CreateVersion7(). Removed in 2.0.")]
    public interface IOutboxMessageIdGenerator
    {
        public Guid GenerateNewMessageId();
        Guid GenerateNewMessageId(DateTimeOffset idTimestamp);
    }
}
