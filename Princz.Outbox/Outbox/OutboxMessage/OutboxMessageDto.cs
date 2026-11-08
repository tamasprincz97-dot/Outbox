namespace Princz.Outbox.Outbox.OutboxMessage
{
    [Obsolete("Legacy reader: dispatch reads through IOutboxStore, and this query releases its row locks when the statement ends. Removed in 2.0.")]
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
