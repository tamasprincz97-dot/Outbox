using System.Runtime.CompilerServices;
using DotNext.Buffers;
using Princz.Outbox.Outbox.Interface;
using Princz.Outbox.Serialization;
using Princz.Outbox.Utils;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.Storage;

namespace Princz.Outbox.Outbox.UnitOfWork.Npgsql
{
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
        private readonly TimeSpan _maxIdClockSkew = maxIdClockSkew ?? Options.OutboxOptions.DefaultMaxIdClockSkew;

        private readonly List<OutboxContentMetadata> _outboxMessages = new();

        private readonly OutboxWriterLifetime _lifetime = new();

        /// <summary>Sends COMMIT in the insert's round trip. See <see cref="Options.OutboxOptions.CommitWithInsert"/>.</summary>
        internal bool CommitWithInsert { get; init; }

        /// <summary>Writes the rows with binary COPY instead of a batch of inserts.</summary>
        internal bool UseBinaryCopy { get; init; }

        public NpgsqlConnection Connection { get { _lifetime.EnsureActive(); return connection; } }
        public NpgsqlTransaction Transaction { get { _lifetime.EnsureActive(); return transaction; } }

        /// <summary>The table layout the rows are written to.</summary>
        internal OutboxLayoutSql Sql { get; init; } = OutboxLayoutSql.Single;

        public void AddOutboxMessage<T>(T message) where T : IOutboxEvent
        {
            _lifetime.EnsureActive();
            var id = OutboxEventId.ForEnqueue(message, timeProvider.GetUtcNow(), _maxIdClockSkew, maxIdAge);
            var offset = bufferWriter.WrittenCount;

            var encoding = serializer.Serialize(message, bufferWriter);

            var size = bufferWriter.WrittenCount - offset;

            _outboxMessages.Add(new OutboxContentMetadata(
                messageId: id,
                typeId: MessageTypeHelper.GetIdFromType<T>(),
                offset: offset,
                size: size,
                encoding: encoding,
                traceParent: OutboxEventId.CurrentTraceParent(),
                correlationId: OutboxEventId.CorrelationOf(message)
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
                        await WriteCopyAsync(connection, Sql, serializer.Format, _outboxMessages, bufferWriter.WrittenMemory, ct);
                    else if (_outboxMessages.Count > 0)
                    {
                        ReadOnlyMemory<byte> totalBuffer = bufferWriter.WrittenMemory;
                        var format = serializer.Format;
                        await using var batch = connection.CreateBatch();
                        foreach (var message in _outboxMessages)
                        {
                            var command = batch.CreateBatchCommand();
                            command.CommandText = Sql.InsertFor(format, message.Encoding, message.TraceParent is not null, message.CorrelationId.HasValue);
                            command.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = message.MessageId });
                            command.Parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = message.TypeId });
                            command.Parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>>
                            {
                                NpgsqlDbType = NpgsqlDbType.Bytea,
                                TypedValue = totalBuffer.Slice(message.Offset, message.Size)
                            });
                            // $4 and $5 exist only when InsertFor rendered them; otherwise the statement has NULL literals.
                            if (message.TraceParent is { } traceParent)
                                command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = traceParent });
                            if (message.CorrelationId is { } correlationId)
                                command.Parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = correlationId });
                            batch.BatchCommands.Add(command);
                        }
                        if (CommitWithInsert) batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));
                        await batch.PrepareAsync(ct);
                        await batch.ExecuteNonQueryAsync(ct);
                    }
                    if (!CommitWithInsert || _outboxMessages.Count == 0) await transaction.CommitAsync(ct);
                    _lifetime.Committed(notifier, _outboxMessages.Count);
                }
                catch
                {
                    _lifetime.CommitFailed();
                    throw;
                }
            }
            finally { _lifetime.Operation.Release(); }
        }

        /// <summary>
        /// Writes the rows with binary COPY, one COPY per target of the layout, in order; each row's payload is its slice of
        /// <paramref name="content"/>, stored with <paramref name="format"/> and the row's own encoding.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal static async ValueTask WriteCopyAsync<TRows>(NpgsqlConnection connection, OutboxLayoutSql sql, OutboxContentFormat format,
            TRows rows, ReadOnlyMemory<byte> content, CancellationToken ct) where TRows : IReadOnlyList<OutboxContentMetadata>
        {
            foreach (var target in sql.Copy)
            {
                var columns = target.Columns;
                await using var importer = await connection.BeginBinaryImportAsync(target.Sql, ct);
                for (var index = 0; index < rows.Count; index++)
                {
                    var message = rows[index];
                    await importer.StartRowAsync(ct);
                    if ((columns & CopyColumns.Id) != 0) await importer.WriteAsync(message.MessageId, NpgsqlDbType.Uuid, ct);
                    if ((columns & CopyColumns.TypeId) != 0) await importer.WriteAsync(message.TypeId, NpgsqlDbType.Integer, ct);
                    if ((columns & CopyColumns.Format) != 0) await importer.WriteAsync((short)format, NpgsqlDbType.Smallint, ct);
                    if ((columns & CopyColumns.Encoding) != 0) await importer.WriteAsync((short)message.Encoding, NpgsqlDbType.Smallint, ct);
                    if ((columns & CopyColumns.CorrelationId) != 0)
                    {
                        if (message.CorrelationId is { } correlationId) await importer.WriteAsync(correlationId, NpgsqlDbType.Uuid, ct);
                        else await importer.WriteNullAsync(ct);
                    }
                    if ((columns & CopyColumns.TraceParent) != 0)
                    {
                        if (message.TraceParent is { } traceParent) await importer.WriteAsync(traceParent, NpgsqlDbType.Text, ct);
                        else await importer.WriteNullAsync(ct);
                    }
                    if ((columns & CopyColumns.Content) != 0)
                        await importer.WriteAsync(content.Slice(message.Offset, message.Size), NpgsqlDbType.Bytea, ct);
                }
                await importer.CompleteAsync(ct);
            }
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

