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
    /// <remarks>
    /// A row's id is its event's <see cref="Interface.IOutboxEvent.OutboxMessageId"/>. With a notify channel, every commit that
    /// saved messages also sends <c>NOTIFY</c> on it in its transaction, for an <see cref="NpgsqlOutboxNotifier"/> in the
    /// dispatcher process.
    /// </remarks>
    public sealed class NpgsqlOutboxUnitOfWorkProvider(
        NpgsqlDataSource dataSource,
        IOutboxSerializer outboxSerializer,
        TimeProvider timeProvider,
        IOutboxNotifier? notifier = null,
        OutboxWriterMode writerMode = OutboxWriterMode.Array,
        bool commitWithInsert = false,
        OutboxStorageLayout layout = OutboxStorageLayout.SingleTable,
        TimeSpan? maxIdClockSkew = null,
        TimeSpan? maxIdAge = null,
        string? notifyChannel = null) : IOutboxUnitOfWorkProvider
    {
        // A static instance per layout; an undefined layout throws here, when the provider is built.
        private readonly OutboxLayoutSql _sql = OutboxLayoutSql.For(layout);
        private readonly string? _notifySql = NotifySqlOf(notifyChannel);
        // Checked once here rather than on every unit of work.
        private readonly OutboxWriterMode _mode = SelectMode(writerMode, commitWithInsert);
        // Both built at once: a pool creates nothing until first rented, so the unused one costs only itself.
        private readonly ObjectPool<NpgsqlArrayWriteBuffer> _arrayBuffers = ArrayBufferPool(OutboxLayoutSql.For(layout), NotifySqlOf(notifyChannel));
        private readonly ObjectPool<NpgsqlBatchWriteBuffer> _batchBuffers = BatchBufferPool(OutboxLayoutSql.For(layout), NotifySqlOf(notifyChannel),
            new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).MaxAutoPrepare > 0);

        private static string? NotifySqlOf(string? channel) => channel is null ? null : NpgsqlOutboxNotifier.NotifySql(channel);
        private static ObjectPool<NpgsqlArrayWriteBuffer> ArrayBufferPool(OutboxLayoutSql sql, string? notifySql) =>
            NpgsqlCommandPool.Create(() => new NpgsqlArrayWriteBuffer(sql, notifySql));
        private static ObjectPool<NpgsqlBatchWriteBuffer> BatchBufferPool(OutboxLayoutSql sql, string? notifySql, bool autoPrepare) =>
            NpgsqlCommandPool.Create(() => new NpgsqlBatchWriteBuffer(sql, notifySql, autoPrepare));

        private static OutboxWriterMode SelectMode(OutboxWriterMode writerMode, bool commitWithInsert)
        {
            if (!Enum.IsDefined(writerMode)) ThrowHelper.ThrowArgumentOutOfRangeException(nameof(writerMode));
            if (commitWithInsert && writerMode == OutboxWriterMode.Copy)
                ThrowHelper.ThrowInvalidOperationException("Binary COPY has no batch to carry COMMIT, so it cannot commit with the insert.");
            return writerMode;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<IOutboxUnitOfWork> CreateUnitOfWorkAsync(CancellationToken ct = default)
        {
            var bufferWriter = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
            NpgsqlConnection? connection = null;
            NpgsqlTransaction? transaction = null;
            try
            {
                connection = await dataSource.OpenConnectionAsync(ct);
                transaction = await connection.BeginTransactionAsync(ct);
                if (_mode == OutboxWriterMode.Array)
                    return new NpgsqlArrayOutboxUnitOfWork(connection, transaction, outboxSerializer, bufferWriter, timeProvider, notifier,
                        _arrayBuffers, _sql, maxIdClockSkew, maxIdAge)
                    { CommitWithInsert = commitWithInsert };
                return new NpgsqlOutboxUnitOfWork(connection, transaction, outboxSerializer,
                    bufferWriter, timeProvider, notifier, maxIdClockSkew, maxIdAge)
                {
                    CommitWithInsert = commitWithInsert, UseBinaryCopy = _mode == OutboxWriterMode.Copy, Sql = _sql, NotifySql = _notifySql,
                    Buffers = _mode == OutboxWriterMode.Batch ? _batchBuffers : null,
                };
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
