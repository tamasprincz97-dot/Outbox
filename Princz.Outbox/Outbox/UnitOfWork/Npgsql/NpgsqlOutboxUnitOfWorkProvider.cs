using DotNext.Buffers;
using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Princz.Outbox.Serialization;
using Npgsql;
using System.Buffers;
using Princz.Outbox.Outbox.BackgroundService;
using Microsoft.Extensions.ObjectPool;
using Princz.Outbox.Utils;
using Princz.Outbox.Outbox.Storage;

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
        bool commitWithInsert = false,
        OutboxStorageLayout layout = OutboxStorageLayout.SingleTable,
        TimeSpan? maxIdClockSkew = null,
        TimeSpan? maxIdAge = null) : IOutboxUnitOfWorkProvider
    {
        // A static instance per layout; an undefined layout throws here, when the provider is built.
        private readonly OutboxLayoutSql _sql = OutboxLayoutSql.For(layout);
        private readonly ObjectPool<NpgsqlArrayWriteBuffer> _arrayBuffers = CreateBuffers(OutboxLayoutSql.For(layout));

        private static ObjectPool<NpgsqlArrayWriteBuffer> CreateBuffers(OutboxLayoutSql sql) =>
            NpgsqlCommandPool.Create(() => new NpgsqlArrayWriteBuffer(sql));
        // Checked once here rather than on every unit of work.
        private readonly OutboxWriterMode _mode = SelectMode(writerMode, useArrayInsert, useBinaryCopy, commitWithInsert);

        private static OutboxWriterMode SelectMode(OutboxWriterMode writerMode, bool useArrayInsert, bool useBinaryCopy, bool commitWithInsert)
        {
            if (useArrayInsert && useBinaryCopy)
                ThrowHelper.ThrowInvalidOperationException("Select either array insertion or binary COPY, not both.");
            if (!Enum.IsDefined(writerMode) || (writerMode != OutboxWriterMode.Compatibility && (useArrayInsert || useBinaryCopy)))
                ThrowHelper.ThrowInvalidOperationException("Select one writer using writerMode or the compatibility flags.");
            var mode = useArrayInsert ? OutboxWriterMode.Array
                : useBinaryCopy ? OutboxWriterMode.Copy
                : writerMode;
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
                        bufferWriter, timeProvider, notifier, _arrayBuffers, _sql, maxIdClockSkew, maxIdAge) { CommitWithInsert = commitWithInsert };
                return new NpgsqlOutboxUnitOfWork(connection, transaction, outboxSerializer,
                    bufferWriter, timeProvider, notifier, maxIdClockSkew, maxIdAge) { CommitWithInsert = commitWithInsert, UseBinaryCopy = _mode == OutboxWriterMode.Copy, Sql = _sql };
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

