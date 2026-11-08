namespace Princz.Outbox.Outbox.OutboxMessage
{
    public sealed record OutboxMessageDto : IOutboxMessage
    {
        public required Guid Id { get; init; }
        public required int TypeId { get; init; }
        public int RetryCount { get; init; }
        public required byte[] ByteArrayContent { get; init; } = [];
        Span<byte> IOutboxMessage.Content => ByteArrayContent.AsSpan();

        public void Dispose()
        {

        }
    }
}
