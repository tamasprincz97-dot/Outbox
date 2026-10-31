namespace Princz.Outbox.Outbox.Interface
{
    public interface IOutboxEvent
    {
        public Guid OutboxMessageId { get; }
    }
}
