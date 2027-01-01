using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Princz.Outbox;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Messaging;

// The Faulted<T> of a message that becomes a dead letter. It is committed before the broker gets its answer, so a crash in between sends it
// twice, with one message id, and never loses it.
internal sealed partial class GroupProcessor
{
    private Exception? _faultStorageOutage;

    /// <summary>Stores the fault of a message that ends here, when the service publishes faults.</summary>
    /// <returns>What to tell the broker.</returns>
    private async ValueTask<Settlement> EndMessageAsync(Delivery delivery, Exception failure, CancellationToken ct)
    {
        if (delivery.Route.Fault is not { } target) return Settlement.DeadLetter;
        // The others of the group would meet the same, each after its time limit.
        if (_faultStorageOutage is { } storageError)
        {
            var same = WithoutFault(delivery, failure);
            if (same == Settlement.DeadLetter) CountNotStored(delivery, target, storageError);
            return same;
        }
        NpgsqlArrayWriteBuffer? row = null;
        try
        {
            row = _writer.RentBuffer();
            var id = OutboxMessageIds.New();
            WriteFault(row.Payload, delivery, target, failure);
            if (delivery.Trace == default) delivery.ReadTrace();
            row.Add(id, target.TypeId, 0, row.Payload.WrittenCount, OutboxContentEncoding.None, OutboxContentFormat.Json, delivery.EventTraceParent(),
                delivery.CorrelationId, OutboxMetadata.Format(FaultId(delivery.MessageId, target.Queue, delivery.Round)));
            // shortcut: one commit for each fault. One insert for all of a group, if dead letters ever come in numbers that matter.
            await using var connection = await _source.OpenConnectionAsync(ct);
            await _writer.StoreStandaloneAsync(connection, row, id, ct);
            _writer.NotifyCommitted();
            return Settlement.DeadLetter;
        }
        // The service stops and nothing was sent. The same attempt comes again.
        catch (OperationCanceledException) when (ct.IsCancellationRequested && failure is not TransactionEndedException)
        {
            return Settlement.Return;
        }
        catch (Exception e) when (IsRefused(e))
        {
            // It would be refused every time.
            CountNotStored(delivery, target, e);
            return Settlement.DeadLetter;
        }
        catch (Exception e)
        {
            _outage = true;
            _faultStorageOutage = e;
            var settlement = WithoutFault(delivery, failure);
            if (settlement == Settlement.DeadLetter) CountNotStored(delivery, target, e);
            else Log(delivery, target, e);
            return settlement;
        }
        finally
        {
            if (row is not null) _writer.ReturnBuffer(row);
        }
    }

    // The database is away, or refuses every event.
    private static Settlement WithoutFault(Delivery delivery, Exception failure) => failure switch
    {
        // Its marker can be committed. A further delivery would be acknowledged because of that, and hide the loss.
        TransactionEndedException => Settlement.DeadLetter,
        // No handler runs for these, so they can come again until the fault is stored.
        ConnectionLostException or UnreadableMessageException => Settlement.Return,
        // A replayed message has no spare delivery, so each return or reject would run its handler once more.
        _ when delivery.IsReplayed => Settlement.DeadLetter,
        // Counted, which leads to the spare delivery: the handler, which has failed for the last time, does not run again.
        _ => Settlement.Reject,
    };

    private bool IsRefused(Exception error) => error switch
    {
        PostgresException answer => !IsAway(answer) && !IsConflict(answer) && !IsDeploymentFault(answer),
        OutboxCommitUnknownException or NpgsqlException or TimeoutException or OperationCanceledException or IOException => false,
        _ => !NpgsqlOutage.IsDatabaseAway(error),
    };

    private void WriteFault(IBufferWriter<byte> output, Delivery delivery, FaultTarget target, Exception failure)
    {
        using var json = new Utf8JsonWriter(output);
        json.WriteStartObject();
        json.WriteString("faultedMessageId"u8, delivery.MessageId);
        // As it came: written again, it would lose what this service does not know, and get what the handler changed.
        if (failure is not UnreadableMessageException) delivery.Route.WriteBody(delivery, json, "message"u8);
        json.WriteString("queue"u8, target.Queue);
        json.WriteString("reason"u8, ReasonOf(failure).ToString());
        // The errors of this library say no more than the reason.
        var cause = failure is HandlerTimeoutException or UnreadableMessageException or TransactionEndedException or ConnectionLostException ? failure.InnerException : failure;
        if (cause is not null) json.WriteString("exceptionType"u8, cause.GetType().FullName);
        json.WriteNumber("attempts"u8, delivery.IsSpare ? delivery.Counted : delivery.Counted + 1);
        json.WriteString("faultedAt"u8, _time.GetUtcNow());
        json.WriteEndObject();
    }

    private static FaultReason ReasonOf(Exception failure) => failure switch
    {
        HandlerTimeoutException => FaultReason.TimedOut,
        UnreadableMessageException => FaultReason.Unreadable,
        TransactionEndedException => FaultReason.TransactionEnded,
        ConnectionLostException => FaultReason.ConnectionLost,
        _ => FaultReason.Failed,
    };

    /// <summary>The message id of a fault: the same for each delivery of one round, and another one for each queue and after each replay. Its
    /// 48 bits of time are those of <paramref name="messageId"/>, for a good place in the inbox index, and 74 bits are a hash.</summary>
    /// <remarks>It must never change: a fault that is stored twice during a deployment would have two ids.</remarks>
    internal static Guid FaultId(Guid messageId, string queue, (long Count, long Time) round)
    {
        var queueBytes = Encoding.UTF8.GetByteCount(queue);
        // Each part behind its length. A queue name has at most 255 bytes.
        Span<byte> input = stackalloc byte[4 + 17 + 4 + 16 + 4 + queueBytes + 4 + 16];
        var at = 0;
        Length(input, 17);
        "princz.faulted.v1"u8.CopyTo(input[at..]);
        at += 17;
        Length(input, 16);
        messageId.TryWriteBytes(input[at..], bigEndian: true, out _);
        var time = input.Slice(at, 6);
        at += 16;
        Length(input, queueBytes);
        at += Encoding.UTF8.GetBytes(queue, input[at..]);
        Length(input, 16);
        BinaryPrimitives.WriteInt64BigEndian(input[at..], round.Count);
        BinaryPrimitives.WriteInt64BigEndian(input[(at + 8)..], round.Time);

        Span<byte> id = stackalloc byte[32];
        SHA256.HashData(input, id);
        time.CopyTo(id);
        id[6] = (byte)(0x70 | (id[6] & 0x0F));
        id[8] = (byte)(0x80 | (id[8] & 0x3F));
        return new(id[..16], bigEndian: true);

        void Length(Span<byte> target, int length)
        {
            BinaryPrimitives.WriteInt32BigEndian(target[at..], length);
            at += 4;
        }
    }

    private void CountNotStored(Delivery delivery, FaultTarget target, Exception reason)
    {
        try
        {
            OutboxInstrumentation.InboxFaultsNotStored.Add(1, new KeyValuePair<string, object?>("messaging.destination.name", target.Queue));
            LogFaultNotStored(_logger, reason, delivery.MessageId, target.Queue);
        }
        catch (Exception) { /* As for the other lines. */ }
    }

    private void Log(Delivery delivery, FaultTarget target, Exception reason)
    {
        try { LogFaultWaits(_logger, reason, delivery.MessageId, target.Queue); }
        catch (Exception) { /* As for the other lines. */ }
    }

    [LoggerMessage(4, LogLevel.Warning, "The fault of message {MessageId} of queue {Queue} cannot be stored now. The message comes again until it is, and its handler does not run for that.")]
    private static partial void LogFaultWaits(ILogger logger, Exception reason, Guid messageId, string queue);

    [LoggerMessage(5, LogLevel.Error, "The fault of message {MessageId} of queue {Queue} cannot be stored. The message becomes a dead letter, and no subscriber of its faults is told.")]
    private static partial void LogFaultNotStored(ILogger logger, Exception reason, Guid messageId, string queue);
}

/// <summary>Where the faults of a route go.</summary>
/// <param name="TypeId">The id of its <see cref="Faulted{T}"/>.</param>
/// <param name="Queue">The queue of the handler.</param>
internal sealed record FaultTarget(int TypeId, string Queue);

/// <summary>The handler was over its time. Its own type, because a handler can throw a <see cref="TimeoutException"/> as well.</summary>
internal sealed class HandlerTimeoutException(string message, Exception? inner) : TimeoutException(message, inner);

/// <summary>A spare delivery: the last attempt ended with its process or its connection.</summary>
internal sealed class ConnectionLostException() : Exception("The process or its connection to the broker ended during the last attempt.");
