using CommunityToolkit.Diagnostics;
using DotNext.Buffers;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;
using System.Buffers;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql
{
    public sealed class NpgsqlOutboxUnitOfWorkV2(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IOutboxSerializer serializer,
        IOutboxMessageIdGenerator messageIdGenerator,
        BufferWriter<byte> bufferWriter,
        TimeProvider timeProvider) : IOutboxUnitOfWork
    {
        private OutboxContentMetadata[] _outboxMessages = ArrayPool<OutboxContentMetadata>.Shared.Rent(_messageBufferSize);

        private static readonly DefaultObjectPoolProvider _objectPoolProvider = new();
        private static readonly ObjectPool<NpgsqlBatchCommand> _commandPool = _objectPoolProvider.Create(new NpgsqlBatchCommandPoolingPolicy());

        private bool _committed;
        private int _outboxMessagesCount;

        private const int _messageBufferSize = 16;
        private const string _insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

        public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
        {
            EnsureMetadataCapacity();

            var timestamp = timeProvider.GetUtcNow();
            var offset = bufferWriter.WrittenCount;

            serializer.Serialize(message, bufferWriter);

            var size = bufferWriter.WrittenCount - offset;

            _outboxMessages[_outboxMessagesCount++] = new OutboxContentMetadata(
                messageId: messageIdGenerator.GenerateNewMessageId(timestamp),
                timeStamp: timestamp,
                typeId: MessageTypeHelper.GetIdFromType<T>(),
                offset: offset,
                size: size
                );

        }

        /// <summary>
        /// Grows the pooled metadata buffer when full so more than <see cref="_messageBufferSize"/>
        /// messages can be added in one unit of work (the initial rent is only a starting size).
        /// </summary>
        private void EnsureMetadataCapacity()
        {
            if (_outboxMessagesCount < _outboxMessages.Length)
                return;

            var larger = ArrayPool<OutboxContentMetadata>.Shared.Rent(_outboxMessages.Length * 2);
            Array.Copy(_outboxMessages, larger, _outboxMessagesCount);
            ArrayPool<OutboxContentMetadata>.Shared.Return(_outboxMessages, clearArray: false);
            _outboxMessages = larger;
        }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            if (_committed)
                ThrowHelper.ThrowInvalidOperationException("Transaction already committed.");

            // Execute all buffered commands in one go
            if (_outboxMessagesCount > 0)
            {
                ReadOnlyMemory<byte> totalBuffer = bufferWriter.WrittenMemory;

                await using var batch = connection.CreateBatch();

                foreach (ref readonly var outboxMessage in _outboxMessages.AsSpan(0, _outboxMessagesCount))
                {
                    var cmd = _commandPool.Get();

                    // SLICING (Zero Allocation)
                    // Slice the memory struct. This does NOT copy the array.
                    // It just creates a new view: (Pointer + Offset, Size)
                    var slice = totalBuffer.Slice(outboxMessage.Offset, outboxMessage.Size);

                    cmd.SetValues(in outboxMessage, in slice);
                    batch.BatchCommands.Add(cmd);
                }

                await batch.PrepareAsync(ct);
                await batch.ExecuteNonQueryAsync(ct);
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

            // 2. Release the Metadata Array
            // Returns the array to ArrayPool<OutboxContentMetadata>.Shared
            ArrayPool<OutboxContentMetadata>.Shared.Return(_outboxMessages, clearArray: false);

            // 3. Dispose the Transaction (if you own it)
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
