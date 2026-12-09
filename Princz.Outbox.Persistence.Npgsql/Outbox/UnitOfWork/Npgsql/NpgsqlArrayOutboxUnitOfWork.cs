using System.Runtime.CompilerServices;
using DotNext.Buffers;
using Microsoft.Extensions.ObjectPool;
using Npgsql;

namespace Princz.Outbox.Persistence.Npgsql;

/// <summary>Writes a transaction's messages with one typed, positional UNNEST insert.</summary>
public sealed class NpgsqlArrayOutboxUnitOfWork : INpgsqlOutboxUnitOfWork
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly IOutboxSerializer _serializer;
    // The pooled buffer's: it holds the payloads, so a unit allocates no writer of its own.
    private readonly BufferWriter<byte> _writer;
    private readonly TimeProvider _timeProvider;
    private readonly IOutboxNotifier? _notifier;
    private readonly TimeSpan _maxIdClockSkew;
    private readonly TimeSpan? _maxIdAge;
    // Null when the caller passes no pool; the buffer is then disposed with the unit.
    private readonly ObjectPool<NpgsqlArrayWriteBuffer>? _pool;
    private readonly NpgsqlArrayWriteBuffer _buffer;
    private readonly OutboxWriterLifetime _lifetime = new();
    private long _idUpperMs;

    /// <summary>Sends COMMIT in the insert's round trip. See <see cref="OutboxOptions.CommitWithInsert"/>.</summary>
    internal bool CommitWithInsert { get; init; }

    public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return _connection; } }
    public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return _transaction; } }

    internal NpgsqlArrayOutboxUnitOfWork(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IOutboxSerializer serializer,
        TimeProvider timeProvider, IOutboxNotifier? notifier, ObjectPool<NpgsqlArrayWriteBuffer>? pool, OutboxLayoutSql sql,
        TimeSpan? maxIdClockSkew = null, TimeSpan? maxIdAge = null)
    {
        _connection = connection;
        _transaction = transaction;
        _serializer = serializer;
        _timeProvider = timeProvider;
        _notifier = notifier;
        _pool = pool;
        _maxIdClockSkew = maxIdClockSkew ?? OutboxOptions.DefaultMaxIdClockSkew;
        _maxIdAge = maxIdAge;
        // The pool, when given, builds buffers for the same layout.
        _buffer = pool?.Get() ?? new NpgsqlArrayWriteBuffer(sql);
        _writer = _buffer.Payload;
    }

    public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
    {
        _lifetime.EnsureActive();
        MessageTypeHelper.EnsureExactType(message);
        var id = OutboxEventId.ForEnqueue(message, _timeProvider, _maxIdClockSkew, _maxIdAge, ref _idUpperMs);
        var offset = _writer.WrittenCount;
        var serializer = _serializer.For(typeof(T));
        var encoding = serializer.Serialize(message, _writer);
        _buffer.Add(id, MessageTypeHelper.GetIdFromType<T>(),
            offset, _writer.WrittenCount - offset, encoding, serializer.Format, OutboxEventId.CurrentTraceParent(), OutboxEventId.CorrelationOf(message));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask CommitAsync(CancellationToken ct = default)
    {
        // A canceled token leaves the unit active, as it did when commits waited on a semaphore.
        ct.ThrowIfCancellationRequested();
        _lifetime.BeginCommit();
        try
        {
            if (_buffer.Count > 0)
            {
                var command = _buffer.Bind(_connection, _transaction, _writer.WrittenMemory, CommitWithInsert);
                await command.EnsurePreparedAsync(ct);
                // The insert and any combined COMMIT return no rows, so Npgsql reads both before returning the reader.
                await using (await command.ExecuteReaderAsync(ct)) { }
            }
            if (!CommitWithInsert || _buffer.Count == 0) await _transaction.CommitAsync(ct);
            _lifetime.Committed(_notifier, _buffer.Count);
        }
        catch { _lifetime.CommitFailed(); throw; }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]
    public async ValueTask DisposeAsync()
    {
        // Waits for a commit in progress, which still writes the payloads.
        if (!await _lifetime.BeginDisposeAsync()) return;
        try { await _transaction.DisposeAsync(); }
        finally
        {
            try { await _connection.DisposeAsync(); }
            finally
            {
                // The reset drops the command's hold on the payloads before it returns their memory.
                if (_pool is null) _buffer.Dispose();
                else _pool.Return(_buffer);
            }
        }
    }
}

