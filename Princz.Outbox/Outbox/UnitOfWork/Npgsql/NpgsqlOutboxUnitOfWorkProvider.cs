using DotNext.Buffers;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Npgsql;
using System.Buffers;
using Princz.Outbox.Outbox.BackgroundService;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql
{
    public sealed class NpgsqlOutboxUnitOfWorkProvider(
        NpgsqlDataSource dataSource,
        IOutboxSerializer outboxSerializer,
        IOutboxMessageIdGenerator messageIdGenerator,
        TimeProvider timeProvider,
        IOutboxNotifier? notifier = null,
        bool useArrayInsert = false,
        bool useBinaryCopy = false) : IOutboxUnitOfWorkProvider
    {
        private readonly ObjectPool<NpgsqlArrayWriteBuffer> _arrayBuffers = new DefaultObjectPool<NpgsqlArrayWriteBuffer>(new NpgsqlArrayWriteBufferPolicy());
        public async ValueTask<IOutboxUnitOfWork> CreateUnitOfWork()
        {
            if (useArrayInsert && useBinaryCopy)
                throw new InvalidOperationException("Select either array insertion or binary COPY, not both.");
            var bufferWriter = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
            NpgsqlConnection? connection = null;
            NpgsqlTransaction? transaction = null;
            try
            {
                connection = await dataSource.OpenConnectionAsync();
                transaction = await connection.BeginTransactionAsync();
                if (useArrayInsert)
                    return new NpgsqlArrayOutboxUnitOfWork(connection, transaction, outboxSerializer,
                        messageIdGenerator, bufferWriter, timeProvider, notifier, _arrayBuffers);
                if (useBinaryCopy)
                    return new NpgsqlOutboxUnitOfWorkV2(connection, transaction, outboxSerializer,
                        messageIdGenerator, bufferWriter, timeProvider, notifier, useBinaryCopy: true);
                return new NpgsqlOutboxUnitOfWork(connection, transaction, outboxSerializer,
                    messageIdGenerator, bufferWriter, timeProvider, notifier);
            }
            catch
            {
                try { if (transaction is not null) await transaction.DisposeAsync(); }
                finally
                {
                    try { if (connection is not null) await connection.DisposeAsync(); }
                    finally { bufferWriter.Dispose(); }
                }
                throw;
            }
        }
    }
}
