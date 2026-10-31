namespace Princz.Outbox.Outbox.OutboxMessage
{
    public interface IOutboxMessage : IDisposable
    {
        public Guid Id { get; }
        public int TypeId { get; }
        public Span<byte> Content { get; }
    }
}
