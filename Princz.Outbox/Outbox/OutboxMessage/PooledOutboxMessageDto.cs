using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.OutboxMessage
{
    [Obsolete("Legacy reader: dispatch reads through IOutboxStore, and this query releases its row locks when the statement ends. Removed in 2.0.")]
    public sealed record PooledOutboxMessageDto : IOutboxMessage
    {
        public Guid Id { get; init; }
        public required int TypeId { get; init; }
        public int RetryCount { get; init; }
        public PooledArray<byte> PooledArrayContent { get; init; }
        Span<byte> IOutboxMessage.Content => PooledArrayContent.Span;

        public void Dispose()
        {
            PooledArrayContent.Dispose();
        }
    }
}
