using System.Runtime.CompilerServices;
using DotNext.Buffers;
using Microsoft.Extensions.ObjectPool;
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
        IOutboxMessageIdGenerator messageIdGenerator,
        BufferWriter<byte> bufferWriter,
        TimeProvider timeProvider,
        IOutboxNotifier? notifier = null) : INpgsqlOutboxUnitOfWork
    {
        private static readonly ObjectPool<List<OutboxContentMetadata>> Metadata =
            new DefaultObjectPool<List<OutboxContentMetadata>>(new MetadataPolicy());
        private List<OutboxContentMetadata>? _outboxMessages;

        private readonly OutboxWriterLifetime _lifetime = new();

        /// <summary>Sends COMMIT in the insert's round trip. See <see cref="Options.OutboxOptions.CommitWithInsert"/>.</summary>
        internal bool CommitWithInsert { get; init; }

        public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return connection; } }
        public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return transaction; } }

        private const string _insertSql = "INSERT INTO outbox.outbox_messages " +
                "(id, occurred_on_utc, type_id, content) " +
                "VALUES($1, $2, $3, $4);";

        public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
        {
            _lifetime.EnsureActive();
            var timestamp = timeProvider.GetUtcNow();
            var offset = bufferWriter.WrittenCount;

            serializer.Serialize(message, bufferWriter);

            var size = bufferWriter.WrittenCount - offset;

            (_outboxMessages ??= Metadata.Get()).Add(new OutboxContentMetadata(
                messageId: messageIdGenerator.GenerateNewMessageId(timestamp),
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
                    var messages = _outboxMessages;
                    var hasMessages = messages is { Count: > 0 };
                    if (hasMessages)
                    {
                        ReadOnlyMemory<byte> totalBuffer = bufferWriter.WrittenMemory;
                        await using var batch = connection.CreateBatch();
                        foreach (var message in messages!)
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
                    if (!CommitWithInsert || !hasMessages) await transaction.CommitAsync(ct);
                    _lifetime.Committed(notifier, hasMessages);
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
                            if (_outboxMessages is { } messages)
                            {
                                _outboxMessages = null;
                                Metadata.Return(messages);
                            }
                        }
                    }
                }
            }
            finally { _lifetime.Operation.Release(); }
        }

        private sealed class MetadataPolicy : PooledObjectPolicy<List<OutboxContentMetadata>>
        {
            public override List<OutboxContentMetadata> Create() => new(16);

            public override bool Return(List<OutboxContentMetadata> messages)
            {
                messages.Clear();
                return messages.Capacity <= 4096;
            }
        }
    }
}

