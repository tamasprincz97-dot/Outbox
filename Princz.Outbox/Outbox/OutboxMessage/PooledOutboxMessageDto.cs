using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.OutboxMessage
{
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
