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
    /// <remarks>A row's id is its event's <see cref="Interface.IOutboxEvent.OutboxMessageId"/>.</remarks>
    public sealed class NpgsqlOutboxUnitOfWorkProvider(
        NpgsqlDataSource dataSource,
        IOutboxSerializer outboxSerializer,
        TimeProvider timeProvider,
        IOutboxNotifier? notifier = null,
        bool useArrayInsert = false,
        bool useBinaryCopy = false,
        OutboxWriterMode writerMode = OutboxWriterMode.Compatibility,
        bool commitWithInsert = false) : IOutboxUnitOfWorkProvider
    {
        private const string GeneratorObsolete = "Row ids are the event's OutboxMessageId. Use the constructor without a generator; this one is removed in 2.0.";

        [Obsolete(GeneratorObsolete)]
        public NpgsqlOutboxUnitOfWorkProvider(NpgsqlDataSource dataSource, IOutboxSerializer outboxSerializer,
            IOutboxMessageIdGenerator messageIdGenerator, TimeProvider timeProvider, IOutboxNotifier? notifier = null,
            bool useArrayInsert = false, bool useBinaryCopy = false, OutboxWriterMode writerMode = OutboxWriterMode.Compatibility,
            bool commitWithInsert = false)
            : this(dataSource, outboxSerializer, timeProvider, notifier, useArrayInsert, useBinaryCopy, writerMode, commitWithInsert) { }

        /// <summary>Retains the original constructor signature for existing compiled callers.</summary>
        [Obsolete(GeneratorObsolete)]
        public NpgsqlOutboxUnitOfWorkProvider(NpgsqlDataSource dataSource, IOutboxSerializer outboxSerializer,
            IOutboxMessageIdGenerator messageIdGenerator, TimeProvider timeProvider, IOutboxNotifier? notifier,
            bool useArrayInsert, bool useBinaryCopy)
            : this(dataSource, outboxSerializer, timeProvider, notifier, useArrayInsert, useBinaryCopy) { }

        private readonly ObjectPool<NpgsqlArrayWriteBuffer> _arrayBuffers = new DefaultObjectPool<NpgsqlArrayWriteBuffer>(new NpgsqlArrayWriteBufferPolicy());
        // Checked once here rather than on every unit of work.
        private readonly OutboxWriterMode _mode = SelectMode(writerMode, useArrayInsert, useBinaryCopy, commitWithInsert);

        private static OutboxWriterMode SelectMode(OutboxWriterMode writerMode, bool useArrayInsert, bool useBinaryCopy, bool commitWithInsert)
        {
            if (useArrayInsert && useBinaryCopy)
                ThrowHelper.ThrowInvalidOperationException("Select either array insertion or binary COPY, not both.");
            if (!Enum.IsDefined(writerMode) || (writerMode != OutboxWriterMode.Compatibility && (useArrayInsert || useBinaryCopy)))
                ThrowHelper.ThrowInvalidOperationException("Select one writer using writerMode or the compatibility flags.");
#pragma warning disable CS0618 // Rejecting and mapping the retired modes has to name them.
            if (writerMode == OutboxWriterMode.PublishAfterCommit)
                ThrowHelper.ThrowInvalidOperationException("Publish-after-commit has been removed. Select OutboxWriterMode.Array.");
            var mode = useArrayInsert ? OutboxWriterMode.Array
                : useBinaryCopy ? OutboxWriterMode.Copy
                : writerMode == OutboxWriterMode.Prepared ? OutboxWriterMode.Compatibility
                : writerMode;
#pragma warning restore CS0618
            if (commitWithInsert && mode == OutboxWriterMode.Copy)
                ThrowHelper.ThrowInvalidOperationException("Binary COPY has no batch to carry COMMIT, so it cannot commit with the insert.");
            return mode;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<IOutboxUnitOfWork> CreateUnitOfWork()
        {
            var bufferWriter = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
            NpgsqlConnection? connection = null;
            NpgsqlTransaction? transaction = null;
            try
            {
                connection = await dataSource.OpenConnectionAsync();
                transaction = await connection.BeginTransactionAsync();
                if (_mode == OutboxWriterMode.Array)
                    return new NpgsqlArrayOutboxUnitOfWork(connection, transaction, outboxSerializer,
                        bufferWriter, timeProvider, notifier, _arrayBuffers) { CommitWithInsert = commitWithInsert };
                return new NpgsqlOutboxUnitOfWork(connection, transaction, outboxSerializer,
                    bufferWriter, timeProvider, notifier) { CommitWithInsert = commitWithInsert, UseBinaryCopy = _mode == OutboxWriterMode.Copy };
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

