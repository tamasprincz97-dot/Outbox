using System.Buffers;
using System.Runtime.CompilerServices;
using DotNext.Buffers;
using Npgsql;
using NpgsqlTypes;
using Microsoft.Extensions.ObjectPool;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>
/// Writes outbox messages on the caller's transaction. It owns what it is given: disposing it disposes
/// <paramref name="connection"/> and <paramref name="bufferWriter"/>.
/// </summary>
public sealed class NpgsqlOutboxUnitOfWork(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    IOutboxSerializer serializer,
    BufferWriter<byte> bufferWriter,
    TimeProvider timeProvider,
    IOutboxNotifier? notifier = null,
    TimeSpan? maxIdClockSkew = null,
    TimeSpan? maxIdAge = null) : INpgsqlOutboxUnitOfWork
{
    private readonly TimeSpan _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;

    // Rented, as the row metadata of a 100-message unit grew a List through about 18 KB of arrays per commit.
    private OutboxContentMetadata[] _rows = [];
    private int _count;
    private long _idUpperMs;

    private readonly OutboxWriterLifetime _lifetime = new();

    /// <summary>Sends COMMIT in the insert's round trip. See <see cref="OutboxOptions.CommitWithInsert"/>.</summary>
    internal bool CommitWithInsert { get; init; }

    /// <summary>Writes the rows with binary COPY instead of a batch of inserts.</summary>
    internal bool UseBinaryCopy { get; init; }

    public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return connection; } }
    public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return transaction; } }

    /// <summary>The table layout the rows are written to.</summary>
    internal OutboxLayoutSql Sql { get; init; } = OutboxLayoutSql.Single;

    /// <summary>The provider's pooled batches (Batch mode); without one, each commit builds and disposes its own.</summary>
    internal ObjectPool<NpgsqlBatchWriteBuffer>? Buffers { get; init; }

    public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
    {
        _lifetime.EnsureActive();
        MessageTypeHelper.EnsureExactType(message);
        var id = OutboxEventId.ForEnqueue(message, timeProvider, _maxIdClockSkew, maxIdAge, ref _idUpperMs);
        var offset = bufferWriter.WrittenCount;

        var writer = serializer.For(typeof(T));
        var encoding = writer.Serialize(message, bufferWriter);

        var size = bufferWriter.WrittenCount - offset;

        // Complete before it is counted: reading the correlation id or the metadata can fail.
        var row = new OutboxContentMetadata(
            messageId: id,
            typeId: MessageTypeHelper.GetIdFromType<T>(),
            offset: offset,
            size: size,
            encoding: encoding,
            format: writer.Format,
            traceParent: OutboxEventId.CurrentTraceParent(),
            correlationId: OutboxEventId.CorrelationOf(message, writer)
            )
        {
            Metadata = OutboxEventId.MetadataOf(message, writer),
        };
        if (_count == _rows.Length) GrowRows();
        _rows[_count++] = row;
    }

    private void GrowRows()
    {
        var next = ArrayPool<OutboxContentMetadata>.Shared.Rent(Math.Max(16, _rows.Length * 2));
        _rows.AsSpan(0, _count).CopyTo(next);
        ReturnRows();
        _rows = next;
    }

    /// <summary>Cleared first: a row holds its traceparent string.</summary>
    private void ReturnRows()
    {
        if (_rows.Length == 0) return;
        Array.Clear(_rows, 0, _count);
        ArrayPool<OutboxContentMetadata>.Shared.Return(_rows);
        _rows = [];
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask CommitAsync(CancellationToken ct = default)
    {
        // A canceled token leaves the unit active, as it did when commits waited on a semaphore.
        ct.ThrowIfCancellationRequested();
        var started = _lifetime.BeginCommit();
        try
        {
            if (_count > 0 && UseBinaryCopy)
            {
                await WriteCopyAsync(connection, Sql, _rows.AsMemory(0, _count), bufferWriter.WrittenMemory, ct);
            }
            else if (_count > 0)
            {
                var buffer = Buffers?.Get() ?? new NpgsqlBatchWriteBuffer(Sql);
                try
                {
                    var batch = buffer.Bind(connection, transaction, _rows.AsSpan(0, _count), bufferWriter.WrittenMemory, CommitWithInsert);
                    await batch.PrepareAsync(ct);
                    try
                    {
                        // The inserts and any combined COMMIT return no rows, so Npgsql reads all results before returning.
                        await using (await batch.ExecuteReaderAsync(ct)) { }
                    }
                    catch (Exception ex) when (CommitWithInsert && NpgsqlOutboxCommit.IsUnknown(ex, transaction))
                    {
                        throw new OutboxCommitUnknownException([], ex);
                    }
                }
                finally
                {
                    if (Buffers is null) buffer.Dispose();
                    else Buffers.Return(buffer);
                }
            }
            // An insert fails by itself in a transaction that PostgreSQL has aborted; without one the commit needs the check.
            if (_count == 0 || !CommitWithInsert) await NpgsqlOutboxCommit.CommitAsync(transaction, ct);
            _lifetime.Committed(notifier, _count, started);
        }
        catch
        {
            _lifetime.CommitFailed();
            throw;
        }
    }

    /// <summary>
    /// Writes the rows with binary COPY, one COPY per target of the layout, in order; each row's payload is its slice of
    /// <paramref name="content"/>, stored with the row's own format and encoding.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask WriteCopyAsync(NpgsqlConnection connection, OutboxLayoutSql sql,
        ReadOnlyMemory<OutboxContentMetadata> rows, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        foreach (var target in sql.Copy)
        {
            await using var importer = await connection.BeginBinaryImportAsync(target.Sql, ct);
            for (var index = 0; index < rows.Length; index++)
            {
                var message = rows.Span[index];
                await importer.StartRowAsync(ct);
                await importer.WriteAsync(message.MessageId, NpgsqlDbType.Uuid, ct);
                if (target.Columns == CopyColumns.Id) continue;
                await importer.WriteAsync(message.TypeId, NpgsqlDbType.Integer, ct);
                await importer.WriteAsync((short)message.Format, NpgsqlDbType.Smallint, ct);
                await importer.WriteAsync((short)message.Encoding, NpgsqlDbType.Smallint, ct);
                if (message.CorrelationId is { } correlationId) await importer.WriteAsync(correlationId, NpgsqlDbType.Uuid, ct);
                else await importer.WriteNullAsync(ct);
                if (message.TraceParent is { } traceParent) await importer.WriteAsync(traceParent, NpgsqlDbType.Text, ct);
                else await importer.WriteNullAsync(ct);
                if (message.Metadata is { } metadata) await importer.WriteAsync(metadata, NpgsqlDbType.Text, ct);
                else await importer.WriteNullAsync(ct);
                await importer.WriteAsync(content.Slice(message.Offset, message.Size), NpgsqlDbType.Bytea, ct);
            }
            await importer.CompleteAsync(ct);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DisposeAsync()
    {
        // Waits for a commit in progress, which still writes the payloads.
        if (!await _lifetime.BeginDisposeAsync()) return;
        try { await transaction.DisposeAsync(); }
        finally
        {
            try { await connection.DisposeAsync(); }
            finally
            {
                try { (bufferWriter as IDisposable)?.Dispose(); }
                finally { ReturnRows(); _count = 0; }
            }
        }
    }
}

