namespace Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId
{
    public sealed class CysharpUlidMessageIdGenerator : IOutboxMessageIdGenerator
    {
        public Guid GenerateNewMessageId()
        {
            return Ulid.NewUlid().ToGuid();
        }

        public Guid GenerateNewMessageId(DateTimeOffset idTimestamp)
        {
            return Ulid.NewUlid(idTimestamp).ToGuid();
        }
    }
}
