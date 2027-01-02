using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using RabbitMQ.Client;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// A handler that fails, in a whole host with faults: what the broker counts when the process, its connection or its database ends,
// and what is left of it.
public sealed partial class MessagingRecoveryTests
{
    private static readonly int FaultTypeId = MessageTypeHelper.GetIdFromType<Faulted<RecoveryHost.FragileWork>>();

    private string FailQueue => $"{_service}.{RecoveryHost.FailQueue}";

    // The process ends after the last attempt failed and before the fault was stored. The delivery that follows stores the fault, and no handler runs for it.
    [Fact]
    public async Task ProcessKilledAtTheLastAttempt_BeforeTheFaultIsStored_TheSpareDeliveryStoresIt_AndRunsNoHandler()
    {
        await using var database = ToDatabase();
        var id = OutboxMessageIds.New();
        var stored = database.HoldAt(Encoding.UTF8.GetBytes("\"reason\":\"Failed\""));
        // Built now, so that this process knows the type of the fault and can find its rows; started once the child is gone.
        var behaviour = new RecoveryHost.Behaviour();
        using var host = NewHost(behaviour);
        using (var child = await FailingChildAsync(broker.ConnectionString, Through(database)))
        {
            await DeliverAsync(id);
            await child.ExpectAsync(RecoveryHost.Failing);
            await child.ExpectAsync(RecoveryHost.Failing);
            await stored.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Empty(await FaultsAsync(id));
            await child.KillAsync();
        }
        database.Cut();

        await host.StartAsync();
        await EndedAsync(host, id, FaultReason.ConnectionLost);

        Assert.Equal(0, behaviour.Calls);
        var fault = Assert.Single(await FaultsAsync(id));
        Assert.Equal(GroupProcessor.FaultId(id, FailQueue, default), fault.MessageId);
        Assert.Equal((2, 1), (fault.Attempts, await HeardAsync(id)));
    }

    // The process ends after the fault was committed and before the broker was told. The next delivery stores the fault again with the
    // same message id, so a subscriber with an inbox has one row for it.
    [Fact]
    public async Task ProcessKilledAtTheLastAttempt_AfterTheFaultIsStored_TheNextDeliveryStoresItAgain_UnderOneId()
    {
        await using var database = ToDatabase();
        var id = OutboxMessageIds.New();
        await using var toBroker = ToBroker();
        // The second delivery of the queue ends here: Basic.Reject of tag 2 without a requeue. The first one, a reject with a requeue, goes through.
        var rejected = toBroker.HoldAt(RejectOf(2, requeue: false));
        var behaviour = new RecoveryHost.Behaviour();
        using var host = NewHost(behaviour);
        using (var child = await FailingChildAsync(BrokerThrough(toBroker), Through(database)))
        {
            await DeliverAsync(id);
            await child.ExpectAsync(RecoveryHost.Failing);
            await child.ExpectAsync(RecoveryHost.Failing);
            await rejected.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal([("Failed", 2)], (await FaultsAsync(id)).Select(fault => (fault.Reason, fault.Attempts)));
            await child.KillAsync();
        }
        toBroker.Cut();

        await host.StartAsync();
        await EndedAsync(host, id, FaultReason.ConnectionLost);

        Assert.Equal(0, behaviour.Calls);
        var faults = await FaultsAsync(id);
        Assert.Equal([("ConnectionLost", 2), ("Failed", 2)], faults.Select(fault => (fault.Reason, fault.Attempts)).Order());
        Assert.Equal(1, faults.Select(fault => fault.MessageId).Distinct().Count());
        Assert.Equal(1, await HeardAsync(id));
    }

    // The fault is committed, but its answer never comes. The attempt counts, which brings the spare delivery: it stores the fault again
    // and runs no handler.
    [Fact]
    public async Task AnswerOfTheFaultInsertLost_TheHandlerDoesNotRunAgain_AndTheSubscriberHearsTheFaultOnce()
    {
        await using var database = ToDatabase();
        var id = OutboxMessageIds.New();
        var insert = database.HoldAt(Encoding.UTF8.GetBytes("\"reason\":\"Failed\""));
        var behaviour = new RecoveryHost.Behaviour();
        using var host = NewHost(behaviour);
        using var child = await FailingChildAsync(broker.ConnectionString, Through(database));
        await DeliverAsync(id);
        await child.ExpectAsync(RecoveryHost.Failing);
        await child.ExpectAsync(RecoveryHost.Failing);
        await insert.WaitAsync(TimeSpan.FromSeconds(30));
        // The insert stays before the server. Then it goes on, and nothing of what the server answers comes back.
        database.HoldAnswers();
        database.Resume();
        await WaitAsync(async () => (await FaultsAsync(id)).Count == 1, "the fault is committed");
        database.Cut();
        database.ReleaseAnswers();

        await EndedAsync(null, id, FaultReason.ConnectionLost);
        var faults = await FaultsAsync(id);
        Assert.Equal([("ConnectionLost", 2), ("Failed", 2)], faults.Select(fault => (fault.Reason, fault.Attempts)).Order());
        Assert.Equal(1, faults.Select(fault => fault.MessageId).Distinct().Count());
        Assert.Equal(1, await HeardAsync(id));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM recovery_effects WHERE what <> 'fault'"));
    }

    // The connection ends while the handler holds its last attempt. The delivery that follows runs no handler: it stores its fault and
    // is about to end the message when its connection ends too, or when its process ends. One dead letter, one fault, and nothing repeats.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLostAtTheLastAttempt_AndAtTheSpareDelivery_OneDeadLetterWithItsFault_AndNoRepeat(bool againAtTheSpare)
    {
        await using var toBroker = ToBroker();
        var id = OutboxMessageIds.New();
        // The reject without a requeue of the delivery that follows: its connection is cut, or its process ends, before it reaches the broker.
        var ended = toBroker.HoldAt(RejectOf(1, requeue: false));
        var behaviour = new RecoveryHost.Behaviour();
        using var host = NewHost(behaviour);
        using var child = await FailingChildAsync(BrokerThrough(toBroker), TestDbContextFactory.ConnectionString, RecoveryHost.Fragile);
        await DeliverAsync(id);
        await child.ExpectAsync(RecoveryHost.Failing);
        await child.ExpectAsync(RecoveryHost.Failing);
        await child.ExpectAsync(RecoveryHost.Holding);
        toBroker.Cut();

        await ended.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitAsync(async () => (await FaultsAsync(id)).Count == 1, "the fault of the spare delivery is committed");
        if (againAtTheSpare) toBroker.Cut();
        await child.ExpectSilenceAsync(TimeSpan.FromSeconds(3));
        await child.KillAsync();

        await host.StartAsync();
        await EndedAsync(host, id, FaultReason.ConnectionLost);
        Assert.Equal(("delivery_limit", 0), (await ReasonOfDeadLetterAsync(), behaviour.Calls));
    }

    // The database is away for a long time while a message waits at its last attempt, or at the delivery after it. The host stops cleanly
    // more often than the limit meanwhile. Nothing counts, nothing is a dead letter, and afterwards the fault is stored once.
    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 20)]
    public async Task CleanStopsDuringADatabaseOutage_AtTheLastAttempt_OrAtTheDeliveryAfterIt_CostNoAttempt_AndTheFaultComesAfterwards(bool atTheSpare, int seconds)
    {
        await using var database = ToDatabase();
        await using var toBroker = ToBroker();
        var id = OutboxMessageIds.New();
        await PublishFragileAsync([id]);
        _held = 0;
        var firstBehaviour = Holding();
        using var first = await HostAsync(firstBehaviour, Through(database), BrokerThrough(toBroker), faults: true);
        await Polling.WaitUntil(() => Volatile.Read(ref _held) == 1, "the handler holds the last attempt");
        Assert.Equal(2, firstBehaviour.Calls);
        if (atTheSpare)
        {
            // The broker counts the delivery whose connection ended. The one that follows runs no handler.
            toBroker.Cut();
        }
        database.Cut(refuseFor: TimeSpan.FromSeconds(seconds));
        await first.StopAsync(new CancellationTokenSource(TimeSpan.FromMilliseconds(200)).Token);
        await StillUndecidedAsync(id);

        var outage = Stopwatch.StartNew();
        var stops = 0;
        while (outage.Elapsed < TimeSpan.FromSeconds(seconds - 5))
        {
            _held = 0;
            var behaviour = Holding(fromCall: 1);
            using var host = await HostAsync(behaviour, Through(database), BrokerThrough(toBroker), faults: true);
            await Task.Delay(TimeSpan.FromSeconds(2));
            await host.StopAsync(new CancellationTokenSource(TimeSpan.FromMilliseconds(200)).Token);
            // Without the database the marker of the inbox cannot be read, so no handler runs and the last attempt stays unspent.
            Assert.Equal(0, behaviour.Calls);
            await WaitAsync(async () => await CountAsync(FailQueue) == 1, "the message is back in its queue", 30);
            stops++;
            await StillUndecidedAsync(id);
        }
        Assert.True(stops >= seconds / 8, $"Only {stops} stops during the outage.");
        await Task.Delay(TimeSpan.FromSeconds(seconds) - outage.Elapsed);

        _held = 0;
        // The message is still at its last attempt, and now the handler fails there for good.
        var lastBehaviour = Holding();
        using var last = await HostAsync(lastBehaviour, Through(database), BrokerThrough(toBroker), faults: true);
        await EndedAsync(last, id, atTheSpare ? FaultReason.ConnectionLost : FaultReason.Failed);
        Assert.Equal(atTheSpare ? 0 : 1, lastBehaviour.Calls);
    }

    /// <summary>How often the handler that fails holds a message. Counted again for each host.</summary>
    private int _held;

    /// <summary>The handler that fails holds the message from its <paramref name="fromCall"/>th call on: at the last attempt.</summary>
    private RecoveryHost.Behaviour Holding(int fromCall = 2) => new()
    {
        Held = RecoveryHost.Fragile, FailsOnce = fromCall - 1, OnHold = () => Interlocked.Increment(ref _held),
    };

    /// <summary>Waits until the message is ended: one dead letter, one fault id, one row at the subscriber and empty queues. Stops <paramref name="host"/>.</summary>
    private async Task EndedAsync(IHost? host, Guid id, FaultReason reason)
    {
        await WaitAsync(async () => await CountAsync(FailQueue + ".dead-letters") == 1 && await HeardAsync(id) == 1 && (await FaultsAsync(id)).Count >= 1, "the message is ended", 60);
        if (host is not null) await host.StopAsync();
        // A message that is not ended comes back when its host is gone.
        Assert.Equal((0L, 0L, 1L), (await CountAsync(FailQueue), await CountAsync($"{_service}.{RecoveryHost.HearQueue}"), await CountAsync(FailQueue + ".dead-letters")));
        var faults = await FaultsAsync(id);
        Assert.Equal(reason.ToString(), faults[^1].Reason);
        Assert.All(faults, fault => Assert.Equal(2, fault.Attempts));
        Assert.Equal(1, faults.Select(fault => fault.MessageId).Distinct().Count());
        Assert.Equal(1, await HeardAsync(id));
    }

    /// <summary>No dead letter and no fault while the database is away, how often the host stopped.</summary>
    private async Task StillUndecidedAsync(Guid id)
    {
        Assert.Equal(0, await CountAsync(FailQueue + ".dead-letters"));
        Assert.Empty(await FaultsAsync(id));
    }

    private async Task<long> HeardAsync(params Guid[] messages) =>
        await ScalarAsync("SELECT count(*) FROM recovery_effects WHERE what = 'fault' AND order_id = ANY($1)", messages);

    /// <summary>The faults of the messages: the message that failed, the message id of the fault, its reason and its attempts.</summary>
    private async Task<List<(Guid Failed, Guid MessageId, string Reason, int Attempts)>> FaultsAsync(params Guid[] messages)
    {
        await using var command = _database.CreateCommand($"""
            SELECT (body ->> 'faultedMessageId')::uuid, (metadata::jsonb ->> 'messageId')::uuid, body ->> 'reason', (body ->> 'attempts')::int
            FROM (SELECT id, metadata, convert_from(content, 'UTF8')::jsonb AS body FROM {TestLayout.Tables.FirstInsert} WHERE type_id = {FaultTypeId}) AS faults
            WHERE (body ->> 'faultedMessageId')::uuid = ANY($1) ORDER BY id
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = messages });
        await using var reader = await command.ExecuteReaderAsync();
        var faults = new List<(Guid, Guid, string, int)>();
        while (await reader.ReadAsync()) faults.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3)));
        return faults;
    }

    private async Task<string> ReasonOfDeadLetterAsync()
    {
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        var dead = await channel.BasicGetAsync(FailQueue + ".dead-letters", autoAck: true);
        Assert.NotNull(dead);
        var death = (IDictionary<string, object>)((List<object>)dead.BasicProperties.Headers!["x-death"]!)[0];
        return Encoding.UTF8.GetString((byte[])death["reason"]);
    }

    /// <summary>The message straight into the queue of the handler that fails, as the dispatcher sends it: its id, its name and its JSON.</summary>
    private async Task DeliverAsync(Guid id)
    {
        await using var connection = await broker.ConnectAmqp091Async();
        await using var channel = await connection.CreateChannelAsync();
        await channel.BasicPublishAsync("", FailQueue, mandatory: true,
            new BasicProperties { MessageId = id.ToString("D"), Type = "recovery.fragile.v1", DeliveryMode = DeliveryModes.Persistent },
            JsonSerializer.SerializeToUtf8Bytes(new RecoveryHost.FragileWork(id, 0), JsonSerializerOptions.Web));
    }

    private async Task PublishFragileAsync(Guid[] ids)
    {
        await using var connection = await _database.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var outbox = _producer.Services.GetRequiredService<IOutbox>();
        foreach (var id in ids) await outbox.For(connection, transaction).InsertAsync(new RecoveryHost.FragileWork(Guid.NewGuid(), 0), id);
        await outbox.CommitAsync(connection, transaction);
    }

    private PausableTcpProxy ToBroker()
    {
        var uri = new Uri(broker.ConnectionString);
        return PausableTcpProxy.Start(uri.Host, uri.Port);
    }

    /// <summary>The broker through the proxy, with its user and password.</summary>
    private string BrokerThrough(PausableTcpProxy proxy) => new UriBuilder(new Uri(broker.ConnectionString)) { Host = "127.0.0.1", Port = proxy.Port }.Uri.ToString();

    /// <summary>The start of a Basic.Reject frame as the client sends it on the wire: class 60, method 90, the delivery tag and the requeue flag.</summary>
    private static byte[] RejectOf(ulong tag, bool requeue)
    {
        byte[] frame = [0, 60, 0, 90, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(4, 8), tag);
        frame[12] = requeue ? (byte)1 : (byte)0;
        return frame;
    }

    /// <summary>A host of this process with faults, built and not started. Building it registers the type of the fault here, so that the rows of the faults can be found.</summary>
    private IHost NewHost(RecoveryHost.Behaviour behaviour, string? database = null, string? brokerUri = null) =>
        RecoveryHost.Create(brokerUri ?? broker.ConnectionString, database ?? TestDbContextFactory.ConnectionString, _service, behaviour, faults: true);

    /// <summary>A child with faults. With a kind it fails once and then holds the last attempt of that kind.</summary>
    private async Task<Child> FailingChildAsync(string uri, string database, string? held = null)
    {
        var child = new Child([RecoveryHost.Mode, uri, database, _service, held ?? "", RecoveryHost.Faults]);
        try { await child.ExpectAsync(RecoveryHost.Ready); }
        catch { child.Dispose(); throw; }
        return child;
    }
}
