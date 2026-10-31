using CommunityToolkit.HighPerformance.Buffers;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.GetUnprocessedMessages;
using Princz.Outbox.Outbox.OutboxMessage;
using Princz.Outbox.Telemetry;
using Princz.Outbox.Utils;
using Npgsql;
using NpgsqlTypes;
using System.Collections.Concurrent;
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

        private static readonly int MaxRetained = Math.Max(2, Environment.ProcessorCount);
        private static readonly ConcurrentQueue<PooledSlot> _pool = new();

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
            var rented = false;
            var slot = RentOrCreateSlot(dataSource);
            try
            {
                rented = true;
                ((NpgsqlParameter<int>)slot.Command.Parameters[0]).TypedValue = batchSize;

                var sw = Stopwatch.GetTimestamp();
                {
                    var buffer = MemoryOwner<PooledOutboxMessageDto>.Allocate(batchSize);

                    int actualCount = 0;
                    try
                    {
                        await using (var reader = await slot.Command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
                        {
                            while (await reader.ReadAsync(cancellationToken))
                            {
                                var guid = reader.GetGuid(0);
                                var typeId = reader.GetInt32(1);
                                var contentLength = reader.GetInt32(2);

                                var contentBuffer = new PooledArray<byte>(contentLength);

                                reader.GetBytes(3, 0, contentBuffer.Array, 0, contentLength);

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
                    catch (Exception ex)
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
            catch
            {
                slot?.Dispose();
                rented = false;
                throw;
            }
            finally
            {
                if (rented)
                    ReturnSlot(slot!);
            }
        }

        private static PooledSlot RentOrCreateSlot(NpgsqlDataSource dataSource)
        {
            if (_pool.TryDequeue(out var slot))
                return slot;

            var connection = dataSource.CreateConnection();
            connection.Open();

            var command = new NpgsqlCommand(NpgsqlQuerySql, connection)
            {
                CommandTimeout = 300
            };
            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer });
            command.Prepare();

            return new PooledSlot(connection, command);
        }

        private static void ReturnSlot(PooledSlot slot)
        {
            if (_pool.Count < MaxRetained)
                _pool.Enqueue(slot);
            else
                slot.Dispose();
        }

        public static void DrainPool()
        {
            while (_pool.TryDequeue(out var slot))
                slot.Dispose();
        }

        private sealed class PooledSlot(NpgsqlConnection connection, NpgsqlCommand command) : IDisposable
        {
            public readonly NpgsqlConnection Connection = connection;
            public readonly NpgsqlCommand Command = command;

            public void Dispose()
            {
                Command.Dispose();
                Connection.Dispose();
            }
        }
    }
}
