using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Npgsql;
using Princz.Outbox;
using RabbitMQ.Client;

namespace Outbox.EndToEnd;

internal static partial class Program
{
    /// <summary>
    /// The path without an outbox (--path direct), the other side of "what the outbox adds": commit the business row, then
    /// send with the plain client and wait for the broker's confirm. A crash between the two loses the event, so it is not
    /// crash-safe, and the report says so. It sends as the outbox publisher does: persistent, mandatory, confirmed, with the
    /// same id, content type and body, from reused buffers. It uses the client's own confirm tracking, as an application
    /// without this library would, and that allocates more than the outbox publisher's: the difference in allocation is what
    /// the outbox adds to such an application, not all that the outbox allocates. One channel per concurrent producer.
    /// </summary>
    private sealed class DirectSender(IConnection connection, string queue, Workload workload) : IAsyncDisposable
    {
        private static readonly CreateChannelOptions Confirmed = new(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
        private readonly ConcurrentBag<(IChannel Channel, ArrayBufferWriter<byte>[] Bodies)> _idle = [];

        public async Task SendAsync(Observation[] group, CancellationToken ct)
        {
            if (!_idle.TryTake(out var lane) || lane.Bodies.Length < group.Length)
                lane = (lane.Channel ?? await connection.CreateChannelAsync(Confirmed, ct),
                    [.. group.Select(static _ => new ArrayBufferWriter<byte>())]);
            var sends = new Task[group.Length];
            for (var index = 0; index < group.Length; index++)
            {
                var message = group[index].Message;
                var properties = new BasicProperties { MessageId = message.OutboxMessageId.ToString(), ContentType = workload.ContentType, Persistent = true };
                var body = lane.Bodies[index];
                body.ResetWrittenCount();
                workload.Serializer.Serialize(message, typeof(BenchmarkEvent), body);
                sends[index] = lane.Channel.BasicPublishAsync("", queue, mandatory: true, properties, body.WrittenMemory, ct).AsTask();
            }

            await Task.WhenAll(sends);
            _idle.Add(lane);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var lane in _idle) await lane.Channel.DisposeAsync();
        }
    }

    private static async Task CommitDirectAsync(NpgsqlDataSource source, DirectSender sender, Observation[] group, Settings settings,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var operationId = settings.OneBusinessWritePerTransaction ? group[0].Message.OutboxMessageId : Guid.Empty;
        foreach (var row in group)
        {
            row.InsertStartedAt = started;
            row.ProducerOperationId = operationId;
            if (row.ProducerAdmittedAt == 0) row.ProducerAdmittedAt = started;
        }

        await using (var connection = await source.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            await WriteProducerBusinessAsync(connection, transaction, [.. group.Select(static row => row.Message)],
                settings.OneBusinessWritePerTransaction, ct);
            await transaction.CommitAsync(ct);
            var committed = Stopwatch.GetTimestamp();
            foreach (var row in group) row.ProducerCommitAt = committed;
        }

        await sender.SendAsync(group, ct);
    }

    /// <summary>The direct arm's consumer: the business rows of the group in one transaction, without an inbox marker.</summary>
    private static async Task HandleDirectAsync(NpgsqlDataSource source, IReadOnlyList<Observation> group, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var row in group)
        {
            row.EnterHandler();
            await InsertInboxBusinessAsync(transaction, row.Message, ct);
        }

        await transaction.CommitAsync(ct);
        var committed = Stopwatch.GetTimestamp();
        foreach (var row in group) Interlocked.CompareExchange(ref row.BusinessCommitAt, committed, 0);
    }
}
