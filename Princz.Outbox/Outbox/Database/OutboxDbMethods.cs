using CommunityToolkit.HighPerformance.Buffers;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.GetUnprocessedMessages;
using Princz.Outbox.Outbox.OutboxMessage;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Telemetry;
using Princz.Outbox.Utils;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Diagnostics;

namespace Princz.Outbox.Outbox.Database
{
    public static class OutboxDbMethods
    {
        private const string NpgsqlQuerySql = """
            SELECT id AS "Id", type_id AS "TypeId", length(content) AS "ContentLength", content AS "Content"
            FROM outbox.outbox_messages
            WHERE processed_on_utc IS NULL
            ORDER BY occurred_on_utc
            LIMIT $1
            FOR UPDATE SKIP LOCKED
            """;
        private static readonly NpgsqlCommandPool Reads = new(static () =>
            NpgsqlOutboxStore.Command(NpgsqlQuerySql, new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer }));

        public static async Task<SlicedMemoryOwner<OutboxMessageDto>> QueryUnprocessedOutboxMessages(
            OutboxDbContext dbContext,
            int batchSize,
            CancellationToken cancellationToken)
        {
            {
                var sw = Stopwatch.GetTimestamp();
                var buffer = MemoryOwner<OutboxMessageDto>.Allocate(batchSize);

                // EF Core does not support the PostgreSQL specific 'SELECT FOR UPDATE SKIP LOCKED' method
                // Therefore we have to use RAW SQL for this query
                var outboxMessagesAsyncEnumerable = GetUnprocessedMessagesService.QueryAsAsyncEnumerableWithLocking(dbContext, batchSize);

                int actualCount = 0;
                await foreach (var outboxMessage in outboxMessagesAsyncEnumerable.WithCancellation(cancellationToken))
                {
                    buffer.Span[actualCount] = outboxMessage;
                    actualCount++;
                }

                OutboxInstrumentation.OutboxQueryUnprocessedDuration.Record(Stopwatch.GetElapsedTime(sw).TotalMilliseconds);
                return new SlicedMemoryOwner<OutboxMessageDto>() { MemoryOwner = buffer, ActualCount = actualCount };
            }
        }



        public static async Task<SlicedMemoryOwner<OutboxMessageDto>> QueryUnprocessedOutboxMessagesLinq(
            OutboxDbContext dbContext,
            int batchSize,
            CancellationToken cancellationToken)
        {
            {
                var sw = Stopwatch.GetTimestamp();
                var buffer = MemoryOwner<OutboxMessageDto>.Allocate(batchSize);

                var outboxMessagesAsyncEnumerable = GetUnprocessedMessagesService.QueryAsAsyncEnumerableForUpdateLinq(dbContext, batchSize);

                int actualCount = 0;
                await foreach (var outboxMessage in outboxMessagesAsyncEnumerable.WithCancellation(cancellationToken))
                {
                    buffer.Span[actualCount] = outboxMessage;
                    actualCount++;
                }

                OutboxInstrumentation.OutboxQueryUnprocessedDuration.Record(Stopwatch.GetElapsedTime(sw).TotalMilliseconds);
                return new SlicedMemoryOwner<OutboxMessageDto>() { MemoryOwner = buffer, ActualCount = actualCount };
            }
        }

        public static async Task<SlicedMemoryOwner<PooledOutboxMessageDto>> QueryUnprocessedOutboxMessages(
            NpgsqlDataSource dataSource,
            int batchSize,
            CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var command = Reads.Rent(connection);
            try
            {
                ((NpgsqlParameter<int>)command.Parameters[0]).TypedValue = batchSize;
                await command.PrepareAsync(cancellationToken).ConfigureAwait(false);
                var sw = Stopwatch.GetTimestamp();
                var buffer = MemoryOwner<PooledOutboxMessageDto>.Allocate(batchSize);

                int actualCount = 0;
                try
                {
                    await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            var guid = reader.GetGuid(0);
                            var typeId = reader.GetInt32(1);
                            var contentLength = reader.GetInt32(2);

                            var contentBuffer = new PooledArray<byte>(contentLength);

                            try { reader.GetBytes(3, 0, contentBuffer.Array, 0, contentLength); }
                            catch { contentBuffer.Dispose(); throw; }

                            buffer.Span[actualCount] = new PooledOutboxMessageDto
                            {
                                Id = guid,
                                TypeId = typeId,
                                PooledArrayContent = contentBuffer
                            };
                            actualCount++;
                        }
                    }

                    OutboxInstrumentation.OutboxQueryUnprocessedDuration.Record(Stopwatch.GetElapsedTime(sw).TotalMilliseconds);
                    return new SlicedMemoryOwner<PooledOutboxMessageDto>() { MemoryOwner = buffer, ActualCount = actualCount };
                }
                catch
                {
                    for (int i = 0; i < actualCount; i++)
                    {
                        buffer.Span[i].PooledArrayContent.Dispose();
                    }
                    buffer.Dispose();
                    throw;
                }
            }
            finally { Reads.Return(command); }
        }

        /// <summary>Compatibility hook. Connections are now returned to their owning data source after each operation.</summary>
        public static void DrainPool() { }
    }
}
