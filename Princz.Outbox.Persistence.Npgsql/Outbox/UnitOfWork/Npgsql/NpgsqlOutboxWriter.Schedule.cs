using System.Runtime.CompilerServices;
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
            command = buffer.BindSchedule(connection, transaction);
            id = BindScheduled(command.Parameters, buffer, message, dueAt, options, traceParent, correlationId);
        }
        catch
        {
            _buffers.Return(buffer);
            throw;
        }
        return SendScheduledAsync(command, buffer, id, ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<Guid> SendScheduledAsync(NpgsqlCommand command, NpgsqlArrayWriteBuffer buffer, Guid id, CancellationToken ct)
    {
        await ExecuteScheduleAsync(command, buffer, ct);
        return id;
    }

    /// <summary>Runs a command of <paramref name="buffer"/>, takes the buffer back whatever the outcome, and returns the number of rows.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ExecuteScheduleAsync(NpgsqlCommand command, NpgsqlArrayWriteBuffer buffer, CancellationToken ct)
    {
        try { return await command.ExecuteNonQueryAsync(ct); }
        catch
        {
            buffer.DropSchedule();
            throw;
        }
        finally
        {
            _buffers.Return(buffer);
        }
    }

    /// <summary>The same insert for a <see cref="NpgsqlRecordedBatch"/>, which sends <paramref name="insert"/> later. The command owns its
    /// content. It may have been used before.</summary>
    internal Guid RecordScheduled<T>(NpgsqlBatchCommand insert, T message, DateTimeOffset dueAt, OutboxPublishOptions? options,
        string? traceParent, Guid? correlationId) where T : notnull
    {
        if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(message));
        var buffer = _buffers.Get();
        try
        {
            var id = BindScheduled(insert.Parameters, buffer, message, dueAt, options, traceParent, correlationId);
            Set<ReadOnlyMemory<byte>>(insert.Parameters, ContentIndex, NpgsqlDbType.Bytea, buffer.Payload.WrittenMemory.ToArray());
            return id;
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

    private const int TraceParentIndex = 6, ContentIndex = 7, MetadataIndex = 8;

    private Guid BindScheduled<T>(NpgsqlParameterCollection parameters, NpgsqlArrayWriteBuffer buffer, T message, DateTimeOffset dueAt,
        OutboxPublishOptions? options, string? traceParent, Guid? correlationId) where T : notnull
    {
        var type = message.GetType();
        EnsureRegistered(type, message, null);
        var id = EventId(message, options?.EventId);
        OutboxMessageIds.EnsureTimeOrdered(id, timeProvider.GetUtcNow(), _maxIdClockSkew, maxIdAge);
        var typeSerializer = serializer.For(type);
        var metadata = OutboxEventId.MetadataOf(message, typeSerializer, options, RegistersNamedMessages, id);
        correlationId = OutboxEventId.CorrelationOf(message, typeSerializer, options) ?? correlationId;
        var encoding = typeof(T) == type ? typeSerializer.Serialize(message, buffer.Payload) : typeSerializer.Serialize(message, type, buffer.Payload);
        Set(parameters, 0, NpgsqlDbType.Uuid, id);
        Set(parameters, 1, NpgsqlDbType.TimestampTz, dueAt.UtcDateTime);
        Set(parameters, 2, NpgsqlDbType.Integer, MessageTypeHelper.GetIdFromType(type));
        Set(parameters, 3, NpgsqlDbType.Smallint, (short)typeSerializer.Format);
        Set(parameters, 4, NpgsqlDbType.Smallint, (short)encoding);
        Set(parameters, 5, NpgsqlDbType.Uuid, correlationId);
        Set(parameters, TraceParentIndex, NpgsqlDbType.Text, traceParent);
        Set(parameters, ContentIndex, NpgsqlDbType.Bytea, buffer.Payload.WrittenMemory);
        Set(parameters, MetadataIndex, NpgsqlDbType.Text, metadata);
        return id;
    }

    // A parameter for each position at the first use of the command, and its next value after that.
    internal static void Set<T>(NpgsqlParameterCollection parameters, int index, NpgsqlDbType type, T value)
    {
        if (index < parameters.Count) ((NpgsqlParameter<T>)parameters[index]).TypedValue = value;
        else parameters.Add(new NpgsqlParameter<T> { NpgsqlDbType = type, TypedValue = value });
    }

    /// <summary>Lets go of the message in an insert that is kept for another one.</summary>
    internal static void ReleaseScheduled(NpgsqlParameterCollection parameters)
    {
        // Empty when the first use failed before it was bound.
        if (parameters.Count == 0) return;
        Set<string?>(parameters, TraceParentIndex, NpgsqlDbType.Text, null);
        Set<ReadOnlyMemory<byte>>(parameters, ContentIndex, NpgsqlDbType.Bytea, default);
        Set<string?>(parameters, MetadataIndex, NpgsqlDbType.Text, null);
    }

    /// <summary>What <see cref="RecordScheduled{T}"/> recorded, for a test of a handler.</summary>
    internal static (DateTime DueAt, NpgsqlArrayWriteBuffer.Row Row) ReadScheduled(NpgsqlBatchCommand insert)
    {
        var parameters = insert.Parameters;
        return (Value<DateTime>(1), new(Value<Guid>(0), Value<int>(2), (OutboxContentFormat)Value<short>(3), (OutboxContentEncoding)Value<short>(4),
            Value<Guid?>(5), Value<string>(MetadataIndex), Value<ReadOnlyMemory<byte>>(ContentIndex).ToArray()));

        T? Value<T>(int index) => ((NpgsqlParameter<T>)parameters[index]).TypedValue;
    }

    /// <summary>Deletes the scheduled message; whether it was still there. It waits for a move that holds the row, and never skips it.</summary>
    internal ValueTask<bool> CancelScheduledAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken ct)
    {
        EnsureActive(connection, transaction);
        var buffer = _buffers.Get();
        return DeleteAsync(buffer.BindCancel(connection, transaction, id), buffer, ct);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> DeleteAsync(NpgsqlCommand command, NpgsqlArrayWriteBuffer buffer, CancellationToken ct) =>
        await ExecuteScheduleAsync(command, buffer, ct) == 1;
}
