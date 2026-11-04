using DotNext.Buffers;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql;

/// <summary>Writes a transaction's messages with one typed, positional UNNEST insert.</summary>
public sealed class NpgsqlArrayOutboxUnitOfWork : IOutboxUnitOfWork
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly IOutboxSerializer _serializer;
    private readonly IOutboxMessageIdGenerator _idGenerator;
    private readonly BufferWriter<byte> _writer;
    private readonly TimeProvider _timeProvider;
    private readonly IOutboxNotifier? _notifier;
    private readonly ObjectPool<NpgsqlArrayWriteBuffer>? _pool;
    private readonly NpgsqlArrayWriteBuffer _buffer;
    private readonly OutboxWriterLifetime _lifetime = new();

    public NpgsqlArrayOutboxUnitOfWork(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IOutboxSerializer serializer, IOutboxMessageIdGenerator messageIdGenerator, BufferWriter<byte> bufferWriter,
        TimeProvider timeProvider, IOutboxNotifier? notifier = null)
        : this(connection, transaction, serializer, messageIdGenerator, bufferWriter, timeProvider, notifier, null) { }

    internal NpgsqlArrayOutboxUnitOfWork(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IOutboxSerializer serializer, IOutboxMessageIdGenerator messageIdGenerator, BufferWriter<byte> bufferWriter,
        TimeProvider timeProvider, IOutboxNotifier? notifier, ObjectPool<NpgsqlArrayWriteBuffer>? pool)
    {
        _connection = connection;
        _transaction = transaction;
        _serializer = serializer;
        _idGenerator = messageIdGenerator;
        _writer = bufferWriter;
        _timeProvider = timeProvider;
        _notifier = notifier;
        _pool = pool;
        _buffer = pool?.Get() ?? new NpgsqlArrayWriteBuffer();
    }

    public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
    {
        _lifetime.EnsureActive();
        var now = _timeProvider.GetUtcNow();
        var offset = _writer.WrittenCount;
        _serializer.Serialize(message, _writer);
        _buffer.Add(_idGenerator.GenerateNewMessageId(now), now, MessageTypeHelper.GetIdFromType<T>(),
            offset, _writer.WrittenCount - offset);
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
                    _buffer.Bind(_connection, _transaction, _writer.WrittenMemory);
                    await _buffer.Command.ExecuteNonQueryAsync(ct);
                }
                await _transaction.CommitAsync(ct);
                _lifetime.Committed(_notifier, _buffer.Count > 0);
            }
            catch { _lifetime.CommitFailed(); throw; }
        }
        finally { _lifetime.Operation.Release(); }
    }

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
