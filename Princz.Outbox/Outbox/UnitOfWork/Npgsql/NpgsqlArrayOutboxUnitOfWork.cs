using System.Runtime.CompilerServices;
using DotNext.Buffers;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.Storage;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>Writes a transaction's messages with one typed, positional UNNEST insert.</summary>
public sealed class NpgsqlArrayOutboxUnitOfWork : INpgsqlOutboxUnitOfWork
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly IOutboxSerializer _serializer;
    private readonly BufferWriter<byte> _writer;
    private readonly TimeProvider _timeProvider;
    private readonly IOutboxNotifier? _notifier;
    private readonly TimeSpan _maxIdClockSkew;
    private readonly TimeSpan? _maxIdAge;
    // Null when the caller passes no pool; the buffer is then disposed with the writer.
    private readonly ObjectPool<NpgsqlArrayWriteBuffer>? _pool;
    private readonly NpgsqlArrayWriteBuffer _buffer;
    private readonly OutboxWriterLifetime _lifetime = new();

    /// <summary>Sends COMMIT in the insert's round trip. See <see cref="Options.OutboxOptions.CommitWithInsert"/>.</summary>
    internal bool CommitWithInsert { get; init; }

    public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return _connection; } }
    public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return _transaction; } }

    internal NpgsqlArrayOutboxUnitOfWork(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IOutboxSerializer serializer, BufferWriter<byte> bufferWriter,
        TimeProvider timeProvider, IOutboxNotifier? notifier, ObjectPool<NpgsqlArrayWriteBuffer>? pool, OutboxLayoutSql sql,
        TimeSpan? maxIdClockSkew = null, TimeSpan? maxIdAge = null, string? notifySql = null)
    {
        _connection = connection;
        _transaction = transaction;
        _serializer = serializer;
        _writer = bufferWriter;
        _timeProvider = timeProvider;
        _notifier = notifier;
        _pool = pool;
        _maxIdClockSkew = maxIdClockSkew ?? Options.OutboxOptions.DefaultMaxIdClockSkew;
        _maxIdAge = maxIdAge;
        // The pool, when given, builds buffers for the same layout and NOTIFY.
        _buffer = pool?.Get() ?? new NpgsqlArrayWriteBuffer(sql, notifySql);
    }

    public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
    {
        _lifetime.EnsureActive();
        var id = OutboxEventId.ForEnqueue(message, _timeProvider.GetUtcNow(), _maxIdClockSkew, _maxIdAge);
        var offset = _writer.WrittenCount;
        var encoding = _serializer.Serialize(message, _writer);
        _buffer.Add(id, MessageTypeHelper.GetIdFromType<T>(),
            offset, _writer.WrittenCount - offset, encoding, OutboxEventId.CurrentTraceParent(), OutboxEventId.CorrelationOf(message));
    }

    public async Task CommitAsync(CancellationToken ct = default)
    {
        await _lifetime.Operation.WaitAsync(ct);
        try
        {
            _lifetime.BeginCommit();
            try
            {
                if (_buffer.Count > 0)
                {
                    var command = _buffer.Bind(_connection, _transaction, _writer.WrittenMemory, _serializer.Format, CommitWithInsert);
                    await command.EnsurePreparedAsync(ct);
                    await command.ExecuteNonQueryAsync(ct);
                }
                if (!CommitWithInsert || _buffer.Count == 0) await _transaction.CommitAsync(ct);
                _lifetime.Committed(_notifier, _buffer.Count);
            }
            catch { _lifetime.CommitFailed(); throw; }
        }
        finally { _lifetime.Operation.Release(); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DisposeAsync()
    {
        await _lifetime.Operation.WaitAsync();
        try
        {
            if (!_lifetime.BeginDispose()) return;
            try { await _transaction.DisposeAsync(); }
            finally
            {
                try { await _connection.DisposeAsync(); }
                finally
                {
                    try
                    {
                        // Remove command/payload ownership before returning serialization memory.
                        if (_pool is null) _buffer.Dispose();
                        else _pool.Return(_buffer);
                    }
                    finally { (_writer as IDisposable)?.Dispose(); }
                }
            }
        }
        finally { _lifetime.Operation.Release(); }
    }
}

