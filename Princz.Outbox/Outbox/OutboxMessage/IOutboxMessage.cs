namespace Princz.Outbox.Outbox.OutboxMessage
{
    [Obsolete("Legacy reader: dispatch reads through IOutboxStore, and this query releases its row locks when the statement ends. Removed in 2.0.")]
    public interface IOutboxMessage : IDisposable
    {
        public Guid Id { get; }
        public int TypeId { get; }
        public Span<byte> Content { get; }
    }
}
