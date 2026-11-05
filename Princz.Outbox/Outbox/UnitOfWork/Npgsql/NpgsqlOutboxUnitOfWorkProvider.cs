using DotNext.Buffers;
using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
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
        bool useBinaryCopy = false,
        OutboxWriterMode writerMode = OutboxWriterMode.Compatibility,
        OutboxCommittedBatchQueue? committedBatches = null,
        TimeSpan leaseDuration = default,
        bool commitWithInsert = false) : IOutboxUnitOfWorkProvider
    {
        /// <summary>Retains the original constructor signature for existing compiled callers.</summary>
        public NpgsqlOutboxUnitOfWorkProvider(NpgsqlDataSource dataSource, IOutboxSerializer outboxSerializer,
            IOutboxMessageIdGenerator messageIdGenerator, TimeProvider timeProvider, IOutboxNotifier? notifier,
            bool useArrayInsert, bool useBinaryCopy)
            : this(dataSource, outboxSerializer, messageIdGenerator, timeProvider, notifier, useArrayInsert,
                useBinaryCopy, OutboxWriterMode.Compatibility, null, default, false) { }

        private readonly ObjectPool<NpgsqlArrayWriteBuffer> _arrayBuffers = new DefaultObjectPool<NpgsqlArrayWriteBuffer>(new NpgsqlArrayWriteBufferPolicy());
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<IOutboxUnitOfWork> CreateUnitOfWork()
        {
            if (useArrayInsert && useBinaryCopy)
                ThrowHelper.ThrowInvalidOperationException("Select either array insertion or binary COPY, not both.");
            if (!Enum.IsDefined(writerMode) || (writerMode != OutboxWriterMode.Compatibility && (useArrayInsert || useBinaryCopy)))
                ThrowHelper.ThrowInvalidOperationException("Select one writer using writerMode or the compatibility flags.");
            if (writerMode == OutboxWriterMode.PublishAfterCommit && (committedBatches is null || leaseDuration <= TimeSpan.Zero))
                ThrowHelper.ThrowInvalidOperationException("Publish-after-commit requires a committed batch queue and a positive lease duration.");
            if (commitWithInsert && (useBinaryCopy || writerMode == OutboxWriterMode.Copy))
                ThrowHelper.ThrowInvalidOperationException("Binary COPY has no batch to carry COMMIT, so it cannot commit with the insert.");
            var bufferWriter = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
            NpgsqlConnection? connection = null;
            NpgsqlTransaction? transaction = null;
            try
            {
                connection = await dataSource.OpenConnectionAsync();
                transaction = await connection.BeginTransactionAsync();
                if (useArrayInsert || writerMode is OutboxWriterMode.Array or OutboxWriterMode.PublishAfterCommit)
                    return new NpgsqlArrayOutboxUnitOfWork(connection, transaction, outboxSerializer,
                        messageIdGenerator, bufferWriter, timeProvider, notifier, _arrayBuffers,
                        writerMode == OutboxWriterMode.PublishAfterCommit ? committedBatches : null, leaseDuration) { CommitWithInsert = commitWithInsert };
                if (useBinaryCopy || writerMode == OutboxWriterMode.Copy)
                    return new NpgsqlOutboxUnitOfWorkV2(connection, transaction, outboxSerializer,
                        messageIdGenerator, bufferWriter, timeProvider, notifier, useBinaryCopy: true);
                if (writerMode == OutboxWriterMode.Prepared)
                    return new NpgsqlOutboxUnitOfWorkV2(connection, transaction, outboxSerializer,
                        messageIdGenerator, bufferWriter, timeProvider, notifier) { CommitWithInsert = commitWithInsert };
                return new NpgsqlOutboxUnitOfWork(connection, transaction, outboxSerializer,
                    messageIdGenerator, bufferWriter, timeProvider, notifier) { CommitWithInsert = commitWithInsert };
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

