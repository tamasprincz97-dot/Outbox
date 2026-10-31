using DotNext.Buffers;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Npgsql;
using System.Buffers;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql
{
    public sealed class NpgsqlOutboxUnitOfWorkProvider(
        NpgsqlDataSource dataSource,
        IOutboxSerializer outboxSerializer,
        IOutboxMessageIdGenerator messageIdGenerator,
        TimeProvider timeProvider) : IOutboxUnitOfWorkProvider
    {
        public async ValueTask<IOutboxUnitOfWork> CreateUnitOfWork()
        {
            var bufferWriter = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
            var connection = await dataSource.OpenConnectionAsync();
            var transaction = await connection.BeginTransactionAsync();

            return new NpgsqlOutboxUnitOfWork(
                connection,
                transaction,
                outboxSerializer,
                messageIdGenerator,
                bufferWriter,
                timeProvider);
        }
    }
}
