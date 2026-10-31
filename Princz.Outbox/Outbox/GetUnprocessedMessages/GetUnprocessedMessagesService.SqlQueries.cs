namespace Princz.Outbox.Outbox.GetUnprocessedMessages
{
    public static partial class GetUnprocessedMessagesService
    {
        public static FormattableString SqlQueryBatched(int batchSize)
            => $"SELECT id AS \"Id\", type_id AS \"TypeId\", content AS \"ByteArrayContent\" FROM outbox.outbox_messages WHERE processed_on_utc IS NULL ORDER BY occurred_on_utc LIMIT {batchSize}";

        public static FormattableString SqlQueryBatchedWithLocking(int batchSize)
            => $"SELECT id AS \"Id\", type_id AS \"TypeId\", content AS \"ByteArrayContent\" FROM outbox.outbox_messages WHERE processed_on_utc IS NULL ORDER BY occurred_on_utc LIMIT {batchSize} FOR NO KEY UPDATE SKIP LOCKED";
    }
}
