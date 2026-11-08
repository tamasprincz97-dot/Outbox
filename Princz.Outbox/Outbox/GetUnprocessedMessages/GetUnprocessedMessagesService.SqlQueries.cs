namespace Princz.Outbox.Outbox.GetUnprocessedMessages
{
    [Obsolete("Legacy reader: dispatch reads through IOutboxStore, and this query releases its row locks when the statement ends. Removed in 2.0.")]
    public static partial class GetUnprocessedMessagesService
    {
        // Same eligibility, order and pending index as the dispatch read (NpgsqlOutboxStore.ReadSql), so only materialization differs.
        public static FormattableString SqlQueryBatched(int batchSize)
            => $"""
                SELECT id AS "Id", type_id AS "TypeId", retry_count AS "RetryCount", content AS "ByteArrayContent"
                FROM outbox.outbox_messages
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                  AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
                ORDER BY occurred_on_utc, id LIMIT {batchSize}
                """;

        public static FormattableString SqlQueryBatchedWithLocking(int batchSize)
            => $"""
                SELECT id AS "Id", type_id AS "TypeId", retry_count AS "RetryCount", content AS "ByteArrayContent"
                FROM outbox.outbox_messages
                WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
                  AND (next_retry_at IS NULL OR next_retry_at <= clock_timestamp())
                ORDER BY occurred_on_utc, id LIMIT {batchSize} FOR UPDATE SKIP LOCKED
                """;
    }
}
