using System.Runtime.CompilerServices;
using DotNext.Buffers;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.BackgroundService;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql
{
    public sealed class NpgsqlOutboxUnitOfWork(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IOutboxSerializer serializer,
        BufferWriter<byte> bufferWriter,
        TimeProvider timeProvider,
        IOutboxNotifier? notifier = null) : INpgsqlOutboxUnitOfWork
    {
        [Obsolete("Row ids are the event's OutboxMessageId. Use the constructor without a generator; this one is removed in 2.0.")]
        public NpgsqlOutboxUnitOfWork(NpgsqlConnection connection, NpgsqlTransaction transaction, IOutboxSerializer serializer,
            IOutboxMessageIdGenerator messageIdGenerator, BufferWriter<byte> bufferWriter, TimeProvider timeProvider, IOutboxNotifier? notifier = null)
            : this(connection, transaction, serializer, bufferWriter, timeProvider, notifier) { }

        private readonly List<OutboxContentMetadata> _outboxMessages = new();

        private readonly OutboxWriterLifetime _lifetime = new();

        /// <summary>Sends COMMIT in the insert's round trip. See <see cref="Options.OutboxOptions.CommitWithInsert"/>.</summary>
        internal bool CommitWithInsert { get; init; }

        /// <summary>Writes the rows with binary COPY instead of a batch of inserts.</summary>
        internal bool UseBinaryCopy { get; init; }

        public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return connection; } }
        public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return transaction; } }

        private const string _insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

        public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
        {
            _lifetime.EnsureActive();
            var id = OutboxEventId.Of(message);
            var timestamp = timeProvider.GetUtcNow();
            var offset = bufferWriter.WrittenCount;

            serializer.Serialize(message, bufferWriter);

            var size = bufferWriter.WrittenCount - offset;

            _outboxMessages.Add(new OutboxContentMetadata(
                messageId: id,
                timeStamp: timestamp,
                typeId: MessageTypeHelper.GetIdFromType<T>(),
                offset: offset,
                size: size
                ));
        }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            await _lifetime.Operation.WaitAsync(ct);
            try
            {
                _lifetime.BeginCommit();
                try
                {
                    if (_outboxMessages.Count > 0 && UseBinaryCopy)
                    {
                        await WriteCopyAsync(ct);
                    }
                    else if (_outboxMessages.Count > 0)
                    {
                        ReadOnlyMemory<byte> totalBuffer = bufferWriter.WrittenMemory;
                        await using var batch = connection.CreateBatch();
                        foreach (var message in _outboxMessages)
                        {
                            var command = batch.CreateBatchCommand();
                            command.CommandText = _insertSql;
                            command.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = message.MessageId });
                            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = message.TimeStamp });
                            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = message.TypeId });
                            command.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>>
                            {
                                NpgsqlDbType = NpgsqlDbType.Bytea,
                                TypedValue = totalBuffer.Slice(message.Offset, message.Size)
                            });
                            batch.BatchCommands.Add(command);
                        }
                        if (CommitWithInsert) batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
                        await batch.PrepareAsync(ct);
                        await batch.ExecuteNonQueryAsync(ct);
                    }
                    if (!CommitWithInsert || _outboxMessages.Count == 0) await transaction.CommitAsync(ct);
                    _lifetime.Committed(notifier, _outboxMessages.Count > 0);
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
            foreach (var message in _outboxMessages)
            {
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
                    finally { (bufferWriter as IDisposable)?.Dispose(); }
                }
            }
            finally { _lifetime.Operation.Release(); }
        }
    }
}

