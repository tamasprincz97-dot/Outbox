using CommunityToolkit.HighPerformance.Buffers;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.GetUnprocessedMessages;
using Princz.Outbox.Outbox.OutboxMessage;
using Princz.Outbox.Telemetry;
using Princz.Outbox.Utils;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Diagnostics;

namespace Princz.Outbox.Outbox.Database
{
    [Obsolete("Legacy reader: dispatch reads through IOutboxStore, and this query releases its row locks when the statement ends. Removed in 2.0.")]
    public static class OutboxDbMethods
    {
        // The dispatch read itself: id, type_id, retry_count, octet_length(content), content, row-locked, on the pending index.
        private const string NpgsqlQuerySql = Storage.NpgsqlOutboxStore.ReadSql;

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
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            return await QueryUnprocessedOutboxMessages(connection, null, batchSize, cancellationToken);
        }

        /// <summary>Reads on the caller's connection and transaction, so the row locks last as long as the transaction.</summary>
        public static async Task<SlicedMemoryOwner<PooledOutboxMessageDto>> QueryUnprocessedOutboxMessages(
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            int batchSize,
            CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
            await using var command = new NpgsqlCommand(NpgsqlQuerySql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = batchSize });
            await command.PrepareAsync(cancellationToken);

            var sw = Stopwatch.GetTimestamp();
            {
                var buffer = MemoryOwner<PooledOutboxMessageDto>.Allocate(batchSize);

                int actualCount = 0;
                try
                {
                    await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            var guid = reader.GetGuid(0);
                            var typeId = reader.GetInt32(1);
                            var retryCount = reader.GetInt32(2);
                            var contentLength = reader.GetInt32(3);

                            var contentBuffer = new PooledArray<byte>(contentLength);

                            try { reader.GetBytes(4, 0, contentBuffer.Array, 0, contentLength); }
                            catch { contentBuffer.Dispose(); throw; }

                            buffer.Span[actualCount] = new PooledOutboxMessageDto
                            {
                                Id = guid,
                                TypeId = typeId,
                                RetryCount = retryCount,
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
        }

        /// <summary>Compatibility hook. Connections are now returned to their owning data source after each operation.</summary>
        public static void DrainPool() { }
    }
}
