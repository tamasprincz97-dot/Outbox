using CommunityToolkit.Diagnostics;
using DotNext.Buffers;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql
{
    public sealed class NpgsqlOutboxUnitOfWork(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IOutboxSerializer serializer,
        IOutboxMessageIdGenerator messageIdGenerator,
        BufferWriter<byte> bufferWriter,
        TimeProvider timeProvider) : IOutboxUnitOfWork
    {
        private readonly List<OutboxContentMetadata> _outboxMessages = new();

        private bool _committed;

        private const string _insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

        public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
        {
            var timestamp = timeProvider.GetUtcNow();
            var offset = bufferWriter.WrittenCount;

            serializer.Serialize(message, bufferWriter);

            var size = bufferWriter.WrittenCount - offset;

            _outboxMessages.Add(new OutboxContentMetadata(
                messageId: messageIdGenerator.GenerateNewMessageId(timestamp),
                timeStamp: timestamp,
                typeId: MessageTypeHelper.GetIdFromType<T>(),
                offset: offset,
                size: size
                ));
        }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            if (_committed)
                ThrowHelper.ThrowInvalidOperationException("Transaction already committed.");

            // Execute all buffered commands in one go
            if (_outboxMessages.Count > 0)
            {
                ReadOnlyMemory<byte> totalBuffer = bufferWriter.WrittenMemory;

                await using var batch = connection.CreateBatch();

                foreach (var outboxMessage in _outboxMessages)
                {
                    var cmd = batch.CreateBatchCommand();

                    cmd.CommandText = _insertSql;

                    cmd.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = outboxMessage.MessageId });
                    cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = outboxMessage.TimeStamp });
                    cmd.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = outboxMessage.TypeId });

                    // 3. SLICING (Zero Allocation)
                    // Slice the memory struct. This does NOT copy the array.
                    // It just creates a new view: (Pointer + Offset, Size)
                    var slice = totalBuffer.Slice(outboxMessage.Offset, outboxMessage.Size);

                    cmd.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>>
                    {
                        NpgsqlDbType = NpgsqlDbType.Bytea,
                        TypedValue = slice
                    });

                    cmd.CommandType = System.Data.CommandType.Text;

                    batch.BatchCommands.Add(cmd);
                }

                await batch.PrepareAsync(ct);

                var task = batch.ExecuteNonQueryAsync(ct);

                var rows = await task;

            }

            await transaction.CommitAsync(ct);
            _committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            // 1. Release the Payload Array
            // This returns the rented array to ArrayPool<byte>.Shared
            // If you try to use the writer after this, it will crash.
            if (bufferWriter is IDisposable d)
            {
                d.Dispose();
            }

            // 2. Dispose the Transaction (if you own it)
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }

            // Since the Provider opened it (OpenConnectionAsync) and gave it to us,
            // we are the owners of this scope. We must close it.
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }
    }
}
