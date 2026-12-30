using DotNext.Buffers;
using CommunityToolkit.Diagnostics;
using System.Runtime.CompilerServices;
using Npgsql;
using System.Buffers;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Creates the Npgsql units of work. A row's id is its event's <see cref="IOutboxEvent.OutboxMessageId"/>. After a
/// commit that saved messages the unit of work signals the notifier; nothing is added to its transaction.
/// </summary>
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
    string schema = "outbox") : IOutboxUnitOfWorkProvider
{
    // Where the units save, for the startup check.
    internal NpgsqlDataSource DataSource => dataSource;
    internal OutboxLayoutSql Sql => _sql;

    // One instance per layout and schema; an undefined layout or a refused schema throws here, when the provider is built.
    private readonly OutboxLayoutSql _sql = OutboxLayoutSql.For(layout, schema);
    // Checked once here rather than on every unit of work.
    private readonly OutboxWriterMode _mode = SelectMode(writerMode, commitWithInsert);
    // Both built at once: a pool creates nothing until first rented, so the unused one costs only itself.
    private readonly ObjectPool<NpgsqlArrayWriteBuffer> _arrayBuffers = ArrayBufferPool(OutboxLayoutSql.For(layout, schema));
    private readonly ObjectPool<NpgsqlBatchWriteBuffer> _batchBuffers = BatchBufferPool(OutboxLayoutSql.For(layout, schema));

    // A write buffer keeps up to about 1 MB of commands and rows, so after a burst of large units only the core count's
    // worth stays; the small per-batch objects keep the larger default.
    private static readonly int WriteBuffersRetained = Environment.ProcessorCount * 2;

    internal static ObjectPool<NpgsqlArrayWriteBuffer> ArrayBufferPool(OutboxLayoutSql sql) =>
        NpgsqlCommandPool.Create(() => new NpgsqlArrayWriteBuffer(sql), WriteBuffersRetained);
    private static ObjectPool<NpgsqlBatchWriteBuffer> BatchBufferPool(OutboxLayoutSql sql) =>
        NpgsqlCommandPool.Create(() => new NpgsqlBatchWriteBuffer(sql), WriteBuffersRetained);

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
        NpgsqlConnection? connection = null;
        NpgsqlTransaction? transaction = null;
        try
        {
            connection = await dataSource.OpenConnectionAsync(ct);
            transaction = await connection.BeginTransactionAsync(ct);
            // The Array unit's payloads go to its pooled buffer.
            if (_mode == OutboxWriterMode.Array)
            {
                return new NpgsqlArrayOutboxUnitOfWork(connection, transaction, outboxSerializer, timeProvider, notifier,
                    _arrayBuffers, _sql, maxIdClockSkew, maxIdAge)
                { CommitWithInsert = commitWithInsert };
            }
            // ponytail: Batch and Copy units still allocate a writer each (about 184 B); the Batch buffer is rented only for
            // the commit, and holding it for the unit's life would overflow its pool under many open units. Pool the
            // writers on their own if a Batch or Copy producer needs it.
            return new NpgsqlOutboxUnitOfWork(connection, transaction, outboxSerializer,
                new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared), timeProvider, notifier, maxIdClockSkew, maxIdAge)
            {
                CommitWithInsert = commitWithInsert, UseBinaryCopy = _mode == OutboxWriterMode.Copy, Sql = _sql,
                Buffers = _mode == OutboxWriterMode.Batch ? _batchBuffers : null,
            };
        }
        catch
        {
            try { if (transaction is not null) await transaction.DisposeAsync(); }
            finally { if (connection is not null) await connection.DisposeAsync(); }
            throw;
        }
    }
}
