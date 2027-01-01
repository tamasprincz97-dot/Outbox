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
        OutboxPublishOptions? options, CancellationToken ct) where T : notnull
    {
        // Not ThrowIfNull, which takes an object and could box a struct message.
        if (message is null) ThrowHelper.ThrowArgumentNullException(nameof(message));
        EnsureActive(connection, transaction);
        var buffer = _buffers.Get();
        NpgsqlCommand command;
        Guid id;
        try
        {
            var type = message.GetType();
            EnsureRegistered(type, message, null);
            id = EventId(message, options?.EventId);
            OutboxMessageIds.EnsureTimeOrdered(id, timeProvider.GetUtcNow(), _maxIdClockSkew, maxIdAge);
            var typeSerializer = serializer.For(type);
            var metadata = OutboxMetadata.WithMessageId(OutboxEventId.MetadataOf(message, typeSerializer, options), id);
            var correlation = OutboxEventId.CorrelationOf(message, typeSerializer, options);
            var encoding = typeof(T) == type ? typeSerializer.Serialize(message, buffer.Payload) : typeSerializer.Serialize(message, type, buffer.Payload);
            command = new NpgsqlCommand(_sql.Schedule.Insert, connection, transaction)
            {
                Parameters =
                {
                    new NpgsqlParameter<Guid> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = id },
                    new NpgsqlParameter<DateTime> { NpgsqlDbType = NpgsqlDbType.TimestampTz, TypedValue = dueAt.UtcDateTime },
                    new NpgsqlParameter<int> { NpgsqlDbType = NpgsqlDbType.Integer, TypedValue = MessageTypeHelper.GetIdFromType(type) },
                    new NpgsqlParameter<short> { NpgsqlDbType = NpgsqlDbType.Smallint, TypedValue = (short)typeSerializer.Format },
                    new NpgsqlParameter<short> { NpgsqlDbType = NpgsqlDbType.Smallint, TypedValue = (short)encoding },
                    new NpgsqlParameter<Guid?> { NpgsqlDbType = NpgsqlDbType.Uuid, TypedValue = correlation },
                    new NpgsqlParameter<string?> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = OutboxEventId.CurrentTraceParent() },
                    new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea, TypedValue = buffer.Payload.WrittenMemory },
                    new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Text, TypedValue = metadata },
                },
            };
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
