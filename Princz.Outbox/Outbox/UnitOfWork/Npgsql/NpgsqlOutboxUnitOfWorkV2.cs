using System.Runtime.CompilerServices;
using DotNext.Buffers;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;
using System.Buffers;
using Princz.Outbox.Outbox.BackgroundService;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql
{
    [Obsolete("Measured slower than NpgsqlOutboxUnitOfWork, which also prepares its statements and writes COPY. Removed in 2.0.")]
    public sealed class NpgsqlOutboxUnitOfWorkV2(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IOutboxSerializer serializer,
        BufferWriter<byte> bufferWriter,
        TimeProvider timeProvider,
        IOutboxNotifier? notifier = null,
        ObjectPool<NpgsqlBatchCommand>? commandPool = null,
        bool useBinaryCopy = false) : INpgsqlOutboxUnitOfWork
    {
        [Obsolete("Row ids are the event's OutboxMessageId. Use the constructor without a generator; this one is removed in 2.0.")]
        public NpgsqlOutboxUnitOfWorkV2(NpgsqlConnection connection, NpgsqlTransaction transaction, IOutboxSerializer serializer,
            IOutboxMessageIdGenerator messageIdGenerator, BufferWriter<byte> bufferWriter, TimeProvider timeProvider,
            IOutboxNotifier? notifier = null, ObjectPool<NpgsqlBatchCommand>? commandPool = null, bool useBinaryCopy = false)
            : this(connection, transaction, serializer, bufferWriter, timeProvider, notifier, commandPool, useBinaryCopy) { }

        private OutboxContentMetadata[] _outboxMessages = ArrayPool<OutboxContentMetadata>.Shared.Rent(_messageBufferSize);

        // Retain typed parameter sets for ordinary producer batches, with a fixed upper bound.
        // Payload values are cleared before return; these objects never own connections.
        private static readonly DefaultObjectPoolProvider _objectPoolProvider = new() { MaximumRetained = 256 };
        private static readonly ObjectPool<NpgsqlBatchCommand> _commandPool = _objectPoolProvider.Create(new NpgsqlBatchCommandPoolingPolicy());

        private readonly OutboxWriterLifetime _lifetime = new();

        public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return connection; } }
        public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return transaction; } }
        private readonly ObjectPool<NpgsqlBatchCommand> _commands = commandPool ?? _commandPool;
        private int _outboxMessagesCount;

        private const int _messageBufferSize = 16;

        public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
        {
            _lifetime.EnsureActive();
            var id = OutboxEventId.Of(message);
            EnsureMetadataCapacity();

            var timestamp = timeProvider.GetUtcNow();
            var offset = bufferWriter.WrittenCount;

            serializer.Serialize(message, bufferWriter);

            var size = bufferWriter.WrittenCount - offset;

            _outboxMessages[_outboxMessagesCount++] = new OutboxContentMetadata(
                messageId: id,
                timeStamp: timestamp,
                typeId: MessageTypeHelper.GetIdFromType<T>(),
                offset: offset,
                size: size
                );

        }

        /// <summary>
        /// Grows the pooled metadata buffer when full so more than <see cref="_messageBufferSize"/>
        /// messages can be added in one unit of work (the initial rent is only a starting size).
        /// </summary>
        private void EnsureMetadataCapacity()
        {
            if (_outboxMessagesCount < _outboxMessages.Length)
                return;

            var larger = ArrayPool<OutboxContentMetadata>.Shared.Rent(_outboxMessages.Length * 2);
            Array.Copy(_outboxMessages, larger, _outboxMessagesCount);
            ArrayPool<OutboxContentMetadata>.Shared.Return(_outboxMessages, clearArray: false);
            _outboxMessages = larger;
        }

        /// <summary>Sends COMMIT in the insert's round trip. See <see cref="Options.OutboxOptions.CommitWithInsert"/>.</summary>
        internal bool CommitWithInsert { get; init; }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            await _lifetime.Operation.WaitAsync(ct);
            try
            {
                _lifetime.BeginCommit();
                try
                {
                    if (_outboxMessagesCount > 0 && useBinaryCopy)
                    {
                        await WriteCopyAsync(ct);
                    }
                    else if (_outboxMessagesCount > 0)
                    {
                        ReadOnlyMemory<byte> totalBuffer = bufferWriter.WrittenMemory;
                        var batch = connection.CreateBatch();
                        var rentedCommands = new List<(NpgsqlBatchCommand Holder, NpgsqlBatchCommand Execution)>(_outboxMessagesCount);
                        try
                        {
                            foreach (ref readonly var message in _outboxMessages.AsSpan(0, _outboxMessagesCount))
                            {
                                var holder = _commands.Get();
                                var command = batch.CreateBatchCommand();
                                command.CommandText = holder.CommandText;
                                rentedCommands.Add((holder, command));
                                // Prepared-statement state belongs to the connector, so only the
                                // typed parameters cross execution boundaries, never a prepared command.
                                while (holder.Parameters.Count > 0)
                                {
                                    var parameter = holder.Parameters[0];
                                    holder.Parameters.RemoveAt(0);
                                    command.Parameters.Add(parameter);
                                }
                                var slice = totalBuffer.Slice(message.Offset, message.Size);
                                command.SetValues(in message, in slice);
                                batch.BatchCommands.Add(command);
                            }
                            // Not rented: only the insert commands return to the pool below.
                            if (CommitWithInsert) batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
                            await batch.PrepareAsync(ct);
                            await batch.ExecuteNonQueryAsync(ct);
                        }
                        finally
                        {
                            // End batch ownership before commands can be rented by another writer.
                            try
                            {
                                batch.BatchCommands.Clear();
                                await batch.DisposeAsync();
                            }
                            finally
                            {
                                foreach (var (holder, command) in rentedCommands)
                                {
                                    ((NpgsqlParameter<ReadOnlyMemory<byte>>)command.Parameters[3]).TypedValue = default;
                                    while (command.Parameters.Count > 0)
                                    {
                                        var parameter = command.Parameters[0];
                                        command.Parameters.RemoveAt(0);
                                        holder.Parameters.Add(parameter);
                                    }
                                    _commands.Return(holder);
                                }
                            }
                        }
                    }
                    if (!CommitWithInsert || _outboxMessagesCount == 0) await transaction.CommitAsync(ct);
                    _lifetime.Committed(notifier, _outboxMessagesCount > 0);
                }
                catch
                {
                    _lifetime.CommitFailed();
                    throw;
                }
            }
            finally { _lifetime.Operation.Release(); }
        }
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

        private async ValueTask WriteCopyAsync(CancellationToken ct)
        {
            await using var importer = await connection.BeginBinaryImportAsync(
                "COPY outbox.outbox_messages (id, occurred_on_utc, type_id, content) FROM STDIN (FORMAT BINARY)", ct);
            ReadOnlyMemory<byte> content = bufferWriter.WrittenMemory;
            for (var index = 0; index < _outboxMessagesCount; index++)
            {
                var message = _outboxMessages[index];
                await importer.StartRowAsync(ct);
                await importer.WriteAsync(message.MessageId, NpgsqlDbType.Uuid, ct);
                await importer.WriteAsync(message.TimeStamp, NpgsqlDbType.TimestampTz, ct);
                await importer.WriteAsync(message.TypeId, NpgsqlDbType.Integer, ct);
                await importer.WriteAsync(content.Slice(message.Offset, message.Size), NpgsqlDbType.Bytea, ct);
            }
            await importer.CompleteAsync(ct);
        }
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]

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
                        try { (bufferWriter as IDisposable)?.Dispose(); }
                        finally
                        {
                            ArrayPool<OutboxContentMetadata>.Shared.Return(_outboxMessages);
                            _outboxMessages = [];
                        }
                    }
                }
            }
            finally { _lifetime.Operation.Release(); }
        }
    }
}

