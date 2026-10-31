namespace Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId
{
    public interface IOutboxMessageIdGenerator
    {
        public Guid GenerateNewMessageId();
        Guid GenerateNewMessageId(DateTimeOffset idTimestamp);
    }
}
