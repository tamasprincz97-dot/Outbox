using CommunityToolkit.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace Princz.Outbox.Persistence.Npgsql;

public sealed partial class NpgsqlOutboxWriter
{
    /// <summary>
    /// Serializes one message and stores it in the table of the scheduled messages, for <see cref="TransactionOutbox"/>. The row
    /// holds the text of its metadata as it goes out, with the message id, because the move gives the message a new row id. Every
    /// mistake is thrown before there is a task.
    /// </summary>
    internal ValueTask<Guid> ScheduleAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, T message, DateTimeOffset dueAt,
        OutboxPublishOptions? options, CancellationToken ct) where T : notnull =>
        ScheduleAsync(connection, transaction, message, dueAt, options, OutboxEventId.CurrentTraceParent(), null, ct);

    /// <summary>As above, with a trace that need not be the current one.</summary>
    /// <param name="correlationId">For a message that has none and a call that gives none.</param>
    internal ValueTask<Guid> ScheduleAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, T message, DateTimeOffset dueAt,
        OutboxPublishOptions? options, string? traceParent, Guid? correlationId, CancellationToken ct) where T : notnull
    {
        // Not ThrowIfNull, which takes an object and could box a struct message.
        if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(message));
        EnsureActive(connection, transaction);
        var buffer = _buffers.Get();
        NpgsqlCommand command;
        Guid id;
        try
        {
            command = new NpgsqlCommand(_sql.Schedule.Insert, connection, transaction);
            id = BindScheduled(command.Parameters, buffer, message, dueAt, options, traceParent, correlationId);
        }
        catch
        {
            _buffers.Return(buffer);
            throw;
        }
        return SendAsync();

        async ValueTask<Guid> SendAsync()
        {
            try
            {
                await using (command) await command.ExecuteNonQueryAsync(ct);
            }
            finally
            {
                _buffers.Return(buffer);
            }
            return id;
        }
    }

    /// <summary>The same insert for a <see cref="NpgsqlRecordedBatch"/>, which sends it later. The command owns its content.</summary>
    internal (Guid Id, NpgsqlBatchCommand Insert) RecordScheduled<T>(T message, DateTimeOffset dueAt, OutboxPublishOptions? options,
        string? traceParent, Guid? correlationId) where T : notnull
    {
        if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(message));
        var buffer = _buffers.Get();
        try
        {
            var command = new NpgsqlBatchCommand(_sql.Schedule.Insert);
            var id = BindScheduled(command.Parameters, buffer, message, dueAt, options, traceParent, correlationId);
            ((NpgsqlParameter<ReadOnlyMemory<byte>>)command.Parameters[ContentIndex]).TypedValue = buffer.Payload.WrittenMemory.ToArray();
            return (id, command);
        }
        finally
        {
            _buffers.Return(buffer);
        }
    }

    internal NpgsqlBatchCommand RecordCancelScheduled(Guid id) => new(_sql.Schedule.Cancel)
    {
        Parameters = { new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id } },
    };

    internal bool IsScheduleInsert(NpgsqlBatchCommand command) => command.CommandText == _sql.Schedule.Insert;

    internal bool IsScheduleCancel(NpgsqlBatchCommand command) => command.CommandText == _sql.Schedule.Cancel;

    private const int ContentIndex = 7;

    private Guid BindScheduled<T>(NpgsqlParameterCollection parameters, NpgsqlArrayWriteBuffer buffer, T message, DateTimeOffset dueAt,
        OutboxPublishOptions? options, string? traceParent, Guid? correlationId) where T : notnull
    {
        var type = message.GetType();
        EnsureRegistered(type, message, null);
        var id = EventId(message, options?.EventId);
        OutboxMessageIds.EnsureTimeOrdered(id, timeProvider.GetUtcNow(), _maxIdClockSkew, maxIdAge);
        var typeSerializer = serializer.For(type);
        var metadata = OutboxMetadata.WithMessageId(OutboxEventId.MetadataOf(message, typeSerializer, options, RegistersNamedMessages), id);
        correlationId = OutboxEventId.CorrelationOf(message, typeSerializer, options) ?? correlationId;
        var encoding = typeof(T) == type ? typeSerializer.Serialize(message, buffer.Payload) : typeSerializer.Serialize(message, type, buffer.Payload);
        parameters.Add(new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id });
        parameters.Add(new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = dueAt.UtcDateTime });
        parameters.Add(new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = MessageTypeHelper.GetIdFromType(type) });
        parameters.Add(new NpgsqlParameter<short> { NpgsqlDbType = NpgsqlDbType.Smallint, TypedValue = (short)typeSerializer.Format });
        parameters.Add(new NpgsqlParameter<short> { NpgsqlDbType = NpgsqlDbType.Smallint, TypedValue = (short)encoding });
        parameters.Add(new NpgsqlParameter<Guid?> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = correlationId });
        parameters.Add(new NpgsqlParameter<string?> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = traceParent });
        parameters.Add(new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = buffer.Payload.WrittenMemory });
        parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = metadata });
        return id;
    }

    /// <summary>What <see cref="RecordScheduled{T}"/> recorded, for a test of a handler.</summary>
    internal static (DateTime DueAt, NpgsqlArrayWriteBuffer.Row Row) ReadScheduled(NpgsqlBatchCommand insert)
    {
        var parameters = insert.Parameters;
        return (Value<DateTime>(1), new(Value<Guid>(0), Value<int>(2), (OutboxContentFormat)Value<short>(3), (OutboxContentEncoding)Value<short>(4),
            Value<Guid?>(5), Value<string>(8), Value<ReadOnlyMemory<byte>>(ContentIndex).ToArray()));

        T? Value<T>(int index) => ((NpgsqlParameter<T>)parameters[index]).TypedValue;
    }

    /// <summary>Deletes the scheduled message; whether it was still there. It waits for a move that holds the row, and never skips it.</summary>
    internal ValueTask<bool> CancelScheduledAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken ct)
    {
        EnsureActive(connection, transaction);
        return DeleteAsync();

        async ValueTask<bool> DeleteAsync()
        {
            await using var command = new NpgsqlCommand(_sql.Schedule.Cancel, connection, transaction)
            {
                Parameters = { new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id } },
            };
            return await command.ExecuteNonQueryAsync(ct) == 1;
        }
    }
}
