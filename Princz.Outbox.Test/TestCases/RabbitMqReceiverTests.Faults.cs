using System.Text.Json;
using Npgsql;
using Princz.Messaging;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// The last attempt, the spare delivery after it, and the counts that the broker really sends.
public sealed partial class RabbitMqReceiverTests
{
    private const int FaultedTypeId = 9878;

    private RabbitMqReceiver Faulting(NpgsqlDataSource source, Func<Job, MessageContext, CancellationToken, ValueTask> handle, int limit = 1, int? port = null, bool faults = true) =>
        Create(source, new HandlerRoute<Job>(new Handler<Job>((job, context, ct) =>
        {
            _calls.Enqueue(job.Number);
            return handle(job, context, ct);
        }), Json) { Fault = faults ? new(FaultedTypeId, _name) : null }, workers: 2, group: 8, port: port, queue: Queue with { DeliveryLimit = limit });

    private async Task<List<(string Id, string MessageId, string Reason, int Attempts)>> FaultsAsync(params Guid[] ids)
    {
        var rows = await RowsAsync($"""
            SELECT concat_ws(' ', body ->> 'faultedMessageId', metadata::jsonb ->> 'messageId', body ->> 'reason', body ->> 'attempts')
            FROM (SELECT id, metadata, convert_from(content, 'UTF8')::jsonb AS body FROM {TestLayout.Tables.FirstInsert} WHERE type_id = {FaultedTypeId}) AS faults
            WHERE (body ->> 'faultedMessageId')::uuid = ANY($1) ORDER BY id
            """, ids);
        return [.. rows.Select(row => row.Split(' ')).Select(row => (row[0], row[1], row[2], int.Parse(row[3])))];
    }

    [Fact]
    public async Task MessageThatAlwaysFails_IsOneFault_WithTheDefaultLimit()
    {
        await using var source = Source();
        await using var receiver = Faulting(source, (job, context, _) => job.Number == 1 ? throw new FormatException() : Record(job, context), limit: 5);
        await receiver.StartAsync(default);
        var ids = await PublishAsync([0, 1, 2]);
        Assert.Equal("rejected", ReasonOf(await GetAsync(Queue.DeadLetterName)));
        await CommittedAsync([ids[0], ids[2]]);
        await receiver.StopAsync(default);

        Assert.Equal(6, _calls.Count(number => number == 1));
        Assert.Equal((ids[1].ToString(), GroupProcessor.FaultId(ids[1], _name, default).ToString(), "Failed", 6), Assert.Single(await FaultsAsync(ids)));
        await AssertStoredOnceAsync([ids[0], ids[2]]);
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // The first handler never returns, as in a process that is gone; its worker is not waited for.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectionLostInTheLastAttempt_TheHandlerDoesNotRunAgain_AndTheMessageIsADeadLetter(bool faults)
    {
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = Faulting(source, async (_, _, _) =>
        {
            if (_calls.Count == 2)
            {
                proxy.Cut();
                await gone.Task;
            }
            throw new FormatException();
        }, port: proxy.Port, faults: faults);
        await receiver.StartAsync(default);
        var ids = await PublishAsync([7]);

        Assert.Equal("rejected", ReasonOf(await GetAsync(Queue.DeadLetterName)));
        Assert.Equal(2, _calls.Count);
        var expected = (ids[0].ToString(), GroupProcessor.FaultId(ids[0], _name, default).ToString(), "ConnectionLost", 2);
        if (faults) Assert.Equal(expected, Assert.Single(await FaultsAsync(ids)));
        // It was only slow, and reports the same message: one id, so a subscriber sees one of the two.
        gone.SetResult();
        await receiver.StopAsync(default);
        var stored = await FaultsAsync(ids);
        Assert.Equal(faults ? [expected.Item2, expected.Item2] : [], stored.Select(fault => fault.MessageId));
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    [Fact]
    public async Task AcknowledgementLostAfterTheLastAttempt_TheSpareDeliveryFindsTheMarker()
    {
        var uri = new Uri(broker.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(uri.Host, uri.Port);
        await using var source = Source();
        await using var receiver = Faulting(source, (job, context, _) =>
        {
            if (_calls.Count == 1) throw new FormatException();
            proxy.Cut();
            return Record(job, context);
        }, port: proxy.Port);
        await receiver.StartAsync(default);
        var ids = await PublishAsync([7]);
        await CommittedAsync(ids);
        // The counters of the queues lag behind, and the message comes back after at most 300 ms.
        for (var i = 0; i < 100; i++)
        {
            Assert.Null(await _channel.BasicGetAsync(Queue.DeadLetterName, autoAck: false));
            await Task.Delay(20);
        }
        await AssertQueuesAsync(waiting: 0, dead: 0);
        await receiver.StopAsync(default);

        Assert.Equal(2, _calls.Count);
        await AssertStoredOnceAsync(ids);
        Assert.Empty(await FaultsAsync(ids));
    }

    // The broker leaves a foreign count in place until something counted, and sets its own number of deliveries at once.
    [Fact]
    public async Task ForeignDeliveryCount_TakesNoAttemptAway()
    {
        await using var source = Source();
        // A group that goes back uncounted comes with the foreign number and with redelivered set.
        await using (var away = Create(source, new HandlerRoute<Job>(new Handler<Job>((job, context, _) =>
            {
                _calls.Enqueue(job.Number);
                return Record(job, context);
            }), Json), workers: 1, group: 1, schema: "nowhere"))
        {
            await away.StartAsync(default);
            await using var confirming = await _connection.CreateChannelAsync(new CreateChannelOptions(true, true));
            await confirming.BasicPublishAsync(_name, "", mandatory: true, new BasicProperties
            {
                MessageId = Foreign.ToString(), Type = _name, DeliveryMode = DeliveryModes.Persistent,
                Headers = new Dictionary<string, object?> { ["x-delivery-count"] = 99L, ["x-acquired-count"] = 99L },
            }, JsonSerializer.SerializeToUtf8Bytes(new Job(1)));
            await Polling.WaitUntil(() => _calls.Count >= 2);
            await away.StopAsync(default);
        }
        var peek = await GetAsync(Queue.Name, autoAck: false);
        Assert.Equal(99, DeliveryCount(peek));
        await _channel.BasicNackAsync(peek.DeliveryTag, multiple: false, requeue: true);

        _calls.Clear();
        await using var receiver = Faulting(source, (_, _, _) => throw new FormatException(), limit: 5);
        await receiver.StartAsync(default);
        Assert.Equal("rejected", ReasonOf(await GetAsync(Queue.DeadLetterName)));
        await receiver.StopAsync(default);
        Assert.Equal(6, _calls.Count);
        Assert.Equal(6, Assert.Single(await FaultsAsync(Foreign)).Attempts);
    }

    private static readonly Guid Foreign = OutboxMessageIds.New();

    // A message that was a dead letter before has no spare delivery, whichever queue it comes from.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplayWhileNoFaultCanBeStored_EndsAfterItsLastAttempt(bool ownQueue)
    {
        await using var source = Source();
        await using var receiver = Faulting(source, (_, _, _) => throw new FormatException());
        await receiver.StartAsync(default);
        await ExecuteAsync($"""
            CREATE OR REPLACE FUNCTION refuse_replay() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused' USING ERRCODE = '53100'; END $$;
            CREATE TRIGGER refuse_replay BEFORE INSERT ON {TestLayout.Tables.FirstInsert} FOR EACH ROW WHEN (NEW.type_id = {FaultedTypeId}) EXECUTE FUNCTION refuse_replay();
            """);
        var id = OutboxMessageIds.New();
        try
        {
            await using var confirming = await _connection.CreateChannelAsync(new CreateChannelOptions(true, true));
            await confirming.BasicPublishAsync(_name, "", mandatory: true, new BasicProperties
            {
                MessageId = id.ToString(), Type = _name, DeliveryMode = DeliveryModes.Persistent,
                Headers = new Dictionary<string, object?>
                {
                    ["x-death"] = new List<object?>
                    {
                        new Dictionary<string, object?>
                        {
                            ["queue"] = ownQueue ? Queue.Name : "another.queue", ["reason"] = "rejected", ["count"] = 1L,
                            ["time"] = new AmqpTimestamp(1798814248), ["exchange"] = "", ["routing-keys"] = new List<object?> { "key" },
                        },
                    },
                },
            }, JsonSerializer.SerializeToUtf8Bytes(new Job(1)));
            Assert.Equal("rejected", ReasonOf(await GetAsync(Queue.DeadLetterName)));
        }
        finally { await ExecuteAsync($"DROP TRIGGER refuse_replay ON {TestLayout.Tables.FirstInsert}"); }
        await receiver.StopAsync(default);
        Assert.Equal(2, _calls.Count);
        Assert.Empty(await FaultsAsync(id));
        await AssertQueuesAsync(waiting: 0, dead: 0);
    }

    // "Move messages" of the management interface is a shovel with amqp091. One with "local" keeps the count of the broker, so its message
    // has one attempt; as a spare delivery it would have none.
    [Theory]
    [InlineData("amqp091", 2)]
    [InlineData("local", 1)]
    public async Task MessageMovedBackFromTheDeadLetters_RunsItsHandler_AndIsANewFaultEachTime(string protocol, int attempts)
    {
        Assert.Equal(0, (await broker.ExecAsync("rabbitmq-plugins", "enable", "rabbitmq_shovel")).ExitCode);
        // As the broker sees itself.
        var uri = $"amqp://{new Uri(broker.ConnectionString).UserInfo}@localhost:5672";
        await using var source = Source();
        var healthy = false;
        await using var receiver = Faulting(source, (job, context, _) => healthy ? Record(job, context) : throw new FormatException());
        await receiver.StartAsync(default);
        var ids = await PublishAsync([7]);
        for (var round = 1; round <= 3; round++)
        {
            var faults = round;
            await WaitForFaultsAsync(faults);
            Assert.Equal(2 + ((round - 1) * attempts), _calls.Count);
            await AssertQueuesAsync(waiting: 0, dead: 1);
            // The broker tells the time of a death in whole seconds, and that is all that differs after a shovel with amqp091.
            await Task.Delay(1_100);
            if (round == 3) healthy = true;
            var moved = await broker.ExecAsync("rabbitmqctl", "set_parameter", "shovel", $"{_name}.{round}", $$"""
                {"src-protocol":"{{protocol}}","src-uri":"{{uri}}","src-queue":"{{Queue.DeadLetterName}}","src-delete-after":1,
                 "dest-protocol":"{{protocol}}","dest-uri":"{{uri}}","dest-queue":"{{Queue.Name}}","ack-mode":"on-confirm"}
                """);
            Assert.True(moved.ExitCode == 0, moved.Stderr);
        }
        await CommittedAsync(ids);
        await receiver.StopAsync(default);

        var stored = await FaultsAsync(ids);
        Assert.Equal(3, stored.Count);
        Assert.Equal(3, stored.DistinctBy(fault => fault.MessageId).Count());
        await AssertStoredOnceAsync(ids);
        await AssertQueuesAsync(waiting: 0, dead: 0);

        async Task WaitForFaultsAsync(int count)
        {
            var deadline = DateTime.UtcNow + Patience;
            while ((await FaultsAsync(ids)).Count < count)
            {
                Assert.True(DateTime.UtcNow < deadline, $"Not {count} faults in time.");
                await Task.Delay(20);
            }
        }
    }
}
