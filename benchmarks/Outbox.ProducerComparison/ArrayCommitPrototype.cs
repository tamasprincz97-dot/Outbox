using System.Buffers;
using DotNext.Buffers;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;

namespace Outbox.Tuning;

// Benchmark-only: the two-trip control and one-trip experiment use the same factory,
// exact core metadata pool/lifetime, serialization and batch-command construction.
internal sealed class ArrayCommitPrototype(NpgsqlDataSource source, IOutboxSerializer serializer,
    IOutboxMessageIdGenerator ids, bool oneTrip)
{
    private readonly ObjectPool<NpgsqlArrayWriteBuffer> _buffers =
        new DefaultObjectPool<NpgsqlArrayWriteBuffer>(new NpgsqlArrayWriteBufferPolicy());

    internal async ValueTask<IOutboxUnitOfWork> Create()
    {
        var writer = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
        NpgsqlConnection? connection = null;
        NpgsqlTransaction? transaction = null;
        try
        {
            connection = await source.OpenConnectionAsync();
            transaction = await connection.BeginTransactionAsync();
            return new Unit(connection, transaction, serializer, ids, writer, _buffers, oneTrip);
        }
        catch
        {
            try { if (transaction is not null) await transaction.DisposeAsync(); }
            finally
            {
                try { if (connection is not null) await connection.DisposeAsync(); }
                finally { writer.Dispose(); }
            }
            throw;
        }
    }

    private sealed class Unit(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IOutboxSerializer serializer, IOutboxMessageIdGenerator ids, PoolingArrayBufferWriter<byte> writer,
        ObjectPool<NpgsqlArrayWriteBuffer> pool, bool oneTrip) : INpgsqlOutboxUnitOfWork
    {
        private readonly NpgsqlArrayWriteBuffer _buffer = pool.Get();
        private readonly OutboxWriterLifetime _lifetime = new();
        public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return connection; } }
        public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return transaction; } }

        public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
        {
            _lifetime.EnsureActive();
            var now = TimeProvider.System.GetUtcNow();
            var offset = writer.WrittenCount;
            serializer.Serialize(message, writer);
            _buffer.Add(ids.GenerateNewMessageId(now), now, MessageTypeHelper.GetIdFromType<T>(), offset, writer.WrittenCount - offset);
        }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            await _lifetime.Operation.WaitAsync(ct);
            try
            {
                _lifetime.BeginCommit();
                try
                {
                    if (_buffer.Count == 0)
                    {
                        await transaction.CommitAsync(ct);
                    }
                    else
                    {
                        _buffer.Bind(connection, transaction, writer.WrittenMemory);
                        await using var batch = new NpgsqlBatch(connection, transaction) { EnableErrorBarriers = false };
                        var insert = new NpgsqlBatchCommand(_buffer.Command.CommandText);
                        MoveParameters(_buffer.Command.Parameters, insert.Parameters);
                        try
                        {
                            batch.BatchCommands.Add(insert);
                            if (oneTrip) batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
                            await batch.ExecuteNonQueryAsync(ct);
                            if (insert.RecordsAffected != _buffer.Count) throw new InvalidOperationException("Insert count mismatch.");
                            if (!oneTrip) await transaction.CommitAsync(ct);
                        }
                        finally
                        {
                            // No command or parameter is still executing when ownership returns.
                            batch.BatchCommands.Clear();
                            MoveParameters(insert.Parameters, _buffer.Command.Parameters);
                        }
                    }
                    _lifetime.Committed(null, _buffer.Count > 0);
                }
                catch { _lifetime.CommitFailed(); throw; }
            }
            finally { _lifetime.Operation.Release(); }
        }

        private static void MoveParameters(NpgsqlParameterCollection from, NpgsqlParameterCollection to)
        {
            while (from.Count > 0)
            {
                var parameter = from[0];
                from.RemoveAt(0);
                to.Add(parameter);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _lifetime.Operation.WaitAsync();
            try
            {
                if (!_lifetime.BeginDispose()) return;
                try { await transaction.DisposeAsync(); }
                finally
                {
                    try { await connection.DisposeAsync(); }
                    finally
                    {
                        try { pool.Return(_buffer); }
                        finally { writer.Dispose(); }
                    }
                }
            }
            finally { _lifetime.Operation.Release(); }
        }
    }
}
