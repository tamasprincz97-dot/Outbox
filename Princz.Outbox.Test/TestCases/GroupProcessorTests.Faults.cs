using System.Data;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// How a message ends, and what is then stored for the subscribers of its faults.
public sealed partial class GroupProcessorTests
{
    private const int FaultedTypeId = 9877;
    private const string FaultQueue = "tests.work";

    private sealed class Transactional(Func<TransactionContext, ValueTask> handle) : IHandleInTransaction<Work>
    {
        public ValueTask HandleAsync(Work message, TransactionContext context, CancellationToken ct) => handle(context);
    }

    private List<Delivery> LastAttempts(int count)
    {
        _route.Fault = new(FaultedTypeId, FaultQueue);
        var group = Group(count);
        foreach (var delivery in group) (delivery.Counted, delivery.IsLast) = (5, true);
        return group;
    }

    private static void MakeSpare(Delivery delivery) => (delivery.Counted, delivery.IsLast, delivery.IsSpare) = (6, true, true);

    private async Task<List<(Faulted<Work> Fault, string MessageId, string Json)>> FaultsAsync(List<Delivery> group)
    {
        var rows = await RowsAsync($"""
            SELECT (metadata::jsonb ->> 'messageId') || convert_from(content, 'UTF8') FROM {TestLayout.Tables.FirstInsert}
            WHERE type_id = {FaultedTypeId} AND (convert_from(content, 'UTF8')::jsonb ->> 'faultedMessageId')::uuid = ANY($1) ORDER BY id
            """, group);
        return [.. rows.Select(row => (JsonSerializer.Deserialize<Faulted<Work>>(row[36..])!, row[..36], row[36..]))];
    }

    [Theory]
    [InlineData("throws", FaultReason.Failed, "System.FormatException")]
    [InlineData("statement", FaultReason.Failed, "Npgsql.PostgresException")]
    [InlineData("over its time", FaultReason.TimedOut, "System.Threading.Tasks.TaskCanceledException")]
    [InlineData("own timeout", FaultReason.Failed, "System.TimeoutException")]
    [InlineData("unreadable", FaultReason.Unreadable, "System.Text.Json.JsonException")]
    public async Task LastAttemptThatFails_StoresAFault_AndItsNeighboursCommit(string how, FaultReason reason, string exception)
    {
        await using var source = Source();
        using var processor = Processor(source, async (work, context, ct) =>
        {
            Record(work, context);
            if (work.Number != 1) return;
            if (how == "throws") throw new FormatException("secret");
            if (how == "own timeout") throw new TimeoutException("secret");
            if (how == "statement") context.Execute($"INSERT INTO group_effects VALUES ({context.MessageId}, {-1})");
            else await Task.Delay(Timeout.Infinite, ct);
        }, new() { HandlerTimeout = TimeSpan.FromMilliseconds(300) });
        var group = LastAttempts(3);
        // A field that this service does not know, and spaces as no serializer writes them.
        var body = how == "unreadable" ? "{\"Number\":\"one\"}" : "{ \"Number\" : 1, \"Later\" : [1.50] }";
        group[1].Body = System.Text.Encoding.UTF8.GetBytes(body);
        var before = DateTimeOffset.UtcNow;
        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.DeadLetter, Settlement.Acknowledge);
        var (fault, id, json) = Assert.Single(await FaultsAsync(group));
        Assert.Equal((group[1].MessageId, FaultQueue, reason, exception, 6), (fault.FaultedMessageId, fault.Queue, fault.Reason, fault.ExceptionType, fault.Attempts));
        Assert.Equal(GroupProcessor.FaultId(group[1].MessageId, FaultQueue, default).ToString(), id);
        Assert.InRange(fault.FaultedAt, before, DateTimeOffset.UtcNow);
        Assert.DoesNotContain("secret", json, StringComparison.Ordinal);
        if (how == "unreadable") Assert.Null(fault.Message);
        else Assert.Contains(body, json, StringComparison.Ordinal);
        if (how != "unreadable") await AssertStoredAsync([group[0], group[2]], 0, 2);
    }

    [Fact]
    public async Task HandlerThatEndsItsTransaction_IsReportedAsSuch_AlsoAtItsFirstAttempt_AndNeverComesAgain()
    {
        await using var source = Source();
        var writer = new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, TestLayout.Current, schema: TestSchema.Current);
        _route = new TransactionRoute<Work>(new Transactional(async context => await context.Transaction.CommitAsync()), Json, IsolationLevel.ReadCommitted);
        using var processor = new GroupProcessor(source, writer, ConsumerId, new() { Outage = TimeSpan.Zero }, TimeProvider.System, NullLogger.Instance);
        var group = LastAttempts(1);
        (group[0].Counted, group[0].IsLast) = (0, false);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter);
        var (fault, _, _) = Assert.Single(await FaultsAsync(group));
        Assert.Equal((FaultReason.TransactionEnded, null, 1), (fault.Reason, fault.ExceptionType, fault.Attempts));

        // Its marker is committed, so a further delivery would be acknowledged.
        await using var refusal = await RefuseFaultsAsync("42501");
        var second = LastAttempts(1);
        (second[0].Counted, second[0].IsLast) = (0, false);
        await processor.ProcessAsync(second, default);
        AssertSettled(second, Settlement.DeadLetter);
        Assert.Empty(await FaultsAsync(second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpareDelivery_RunsNoHandler_AndIsAcknowledgedWhenItsMessageIsDone(bool faults)
    {
        await using var source = Source();
        using var processor = Processor(source, Record);
        var group = LastAttempts(3);
        if (!faults) _route.Fault = null;
        await processor.ProcessAsync(group[..1], default);
        MakeSpare(group[0]);
        MakeSpare(group[1]);
        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.DeadLetter, Settlement.Acknowledge);
        Assert.Equal([0, 2], _calls);
        await AssertStoredAsync(group, 0, 2);
        var stored = await FaultsAsync(group);
        if (!faults)
        {
            Assert.Empty(stored);
            return;
        }
        var (fault, _, _) = Assert.Single(stored);
        Assert.Equal((group[1].MessageId, FaultReason.ConnectionLost, null, 6), (fault.FaultedMessageId, fault.Reason, fault.ExceptionType, fault.Attempts));
        Assert.Equal(new Work(1), fault.Message);
    }

    // The broker counts each copy. A spare one in front must not keep the other from its handler.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopiesInOneGroup_EndByTheirOwnCount(bool fails)
    {
        await using var source = Source();
        using var processor = Processor(source, (work, context) =>
        {
            if (fails) throw new FormatException();
            Record(work, context);
        });
        var group = LastAttempts(1);
        MakeSpare(group[0]);
        group.Add(Copy(group[0]));
        group.Add(Copy(group[0]));
        (group[2].Counted, group[2].IsLast) = (5, true);
        await processor.ProcessAsync(group, default);

        if (fails) AssertSettled(group, Settlement.DeadLetter, Settlement.Reject, Settlement.DeadLetter);
        else AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge);
        Assert.Single(_calls);
        Assert.True((await FaultsAsync(group)).DistinctBy(stored => stored.MessageId).Count() == (fails ? 1 : 0));
    }

    /// <summary>PostgreSQL answers each insert of a fault with this error until the object is disposed.</summary>
    private async Task<IAsyncDisposable> RefuseFaultsAsync(string state)
    {
        await ExecuteAsync($"""
            CREATE OR REPLACE FUNCTION refuse_faults() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused' USING ERRCODE = '{state}'; END $$;
            CREATE TRIGGER refuse_faults BEFORE INSERT ON {TestLayout.Tables.FirstInsert} FOR EACH ROW WHEN (NEW.type_id = {FaultedTypeId}) EXECUTE FUNCTION refuse_faults();
            """);
        return new Refusal(() => ExecuteAsync($"DROP TRIGGER refuse_faults ON {TestLayout.Tables.FirstInsert}"));
    }

    private sealed class Refusal(Func<Task> end) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await end();
    }

    // A missing right is corrected, and the fault waits for that without a further run of the handler. A value is refused every time.
    [Theory]
    [InlineData("42501", true)]
    [InlineData("53100", true)]
    [InlineData("22021", false)]
    public async Task FaultThatIsRefused_WaitsOrIsGivenUp_AndNeverRepeatsTheHandler(string state, bool waits)
    {
        await using var source = Source();
        using var processor = Processor(source, (_, _) => throw new FormatException(), new() { Outage = TimeSpan.Zero });
        var group = LastAttempts(2);
        // No handler sees it, so there is nothing to repeat either.
        group[1].Body = "?"u8.ToArray();
        await using (await RefuseFaultsAsync(state))
        {
            await processor.ProcessAsync(group, default);
            if (!waits)
            {
                AssertSettled(group, Settlement.DeadLetter, Settlement.DeadLetter);
                Assert.Empty(await FaultsAsync(group));
                return;
            }
            AssertSettled(group, Settlement.Reject, Settlement.Return);
            MakeSpare(group[0]);
            for (var i = 0; i < 3; i++)
            {
                await processor.ProcessAsync(group, default);
                AssertSettled(group, Settlement.Return, Settlement.Return);
            }
        }
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter, Settlement.DeadLetter);
        Assert.Equal([0], _calls);
        var faults = await FaultsAsync(group);
        Assert.Equal(2, faults.Count);
        Assert.Equal(FaultReason.ConnectionLost, Assert.Single(faults, stored => stored.Fault.FaultedMessageId == group[0].MessageId).Fault.Reason);
        Assert.Equal(FaultReason.Unreadable, Assert.Single(faults, stored => stored.Fault.FaultedMessageId == group[1].MessageId).Fault.Reason);
    }

    [Fact]
    public async Task LostAnswerOfTheInsert_LeadsToTheSpareDelivery_WhichStoresTheSameFault()
    {
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(database.Host!, database.Port);
        await using var source = Source(port: proxy.Port);
        using var processor = Processor(source, (_, _) => throw new FormatException(), new() { Outage = TimeSpan.Zero });
        var group = LastAttempts(1);
        var onTheWay = proxy.HoldAt("\"reason\":\"Failed\""u8.ToArray());
        var processed = processor.ProcessAsync(group, default).AsTask();
        await onTheWay.WaitAsync(TimeSpan.FromSeconds(30));
        proxy.HoldAnswers();
        proxy.Resume();
        while ((await FaultsAsync(group)).Count == 0) await Task.Delay(20);
        proxy.Cut();
        proxy.ReleaseAnswers();
        await processed;
        AssertSettled(group, Settlement.Reject);

        MakeSpare(group[0]);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter);
        Assert.Single(_calls);
        var stored = await FaultsAsync(group);
        Assert.Equal(2, stored.Count);
        Assert.Single(stored.DistinctBy(fault => fault.MessageId));
    }

    [Fact]
    public async Task StopAtTheLastAttempt_IsNotCounted_AndStoresNothing()
    {
        await using var source = Source();
        using var stop = new CancellationTokenSource();
        using var processor = Processor(source, async (_, _, _) =>
        {
            await stop.CancelAsync();
            throw new OperationCanceledException(stop.Token);
        });
        var group = LastAttempts(1);
        await processor.ProcessAsync(group, stop.Token);
        AssertSettled(group, Settlement.Return);
        Assert.Empty(await FaultsAsync(group));
    }

    // The row has an id of its own: an old or a random one would be refused or sent late.
    [Theory]
    [InlineData("ffffffff-ffff-4fff-bfff-ffffffffffff")]
    [InlineData("01700000-0000-7000-8000-000000000001")]
    public async Task IdFromOutside_IsNotTheIdOfTheRow(string messageId)
    {
        await using var source = Source();
        using var processor = Processor(source, (_, _) => throw new FormatException());
        var group = LastAttempts(1);
        group[0].MessageId = Guid.Parse(messageId);
        group[0].Round = (1, Random.Shared.NextInt64());
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter);
        var id = GroupProcessor.FaultId(group[0].MessageId, FaultQueue, group[0].Round);
        Assert.Single(await FaultsAsync(group), stored => stored.MessageId == id.ToString());
        var rows = await RowsAsync($"""
            SELECT id::text FROM {TestLayout.Tables.FirstInsert} WHERE metadata LIKE '%{id}%' AND cardinality($1::uuid[]) = 1
            """, group);
        Assert.True(OutboxMessageIds.GetTimestamp(Guid.Parse(Assert.Single(rows))) > before);
    }

    // Computed apart from this code. They never change: both halves of a deployment must give one fault one id.
    [Theory]
    [InlineData("01890a5d-ac96-774b-bcce-b302099a8057", "shipping.ship-order", 0, 0, "01890a5d-ac96-7501-a280-ea7129fb0b63")]
    [InlineData("01890a5d-ac96-774b-bcce-b302099a8057", "shipping.ship-order", 1, 1798814248, "01890a5d-ac96-7393-9ad2-7c03b0d54324")]
    [InlineData("01890a5d-ac96-774b-bcce-b302099a8057", "billing.ship-order", 0, 0, "01890a5d-ac96-7fed-b204-ad5cbe944dbc")]
    [InlineData("ffffffff-ffff-4fff-bfff-ffffffffffff", "áruház.rendelés", 3, 1798814248, "ffffffff-ffff-76b9-89df-808c00f991a4")]
    public void FaultId_IsFixed(string message, string queue, long count, long time, string expected) =>
        Assert.Equal(expected, GroupProcessor.FaultId(Guid.Parse(message), queue, (count, time)).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SpareDeliveryWithEmptyOrWhitespaceBody_WritesValidFaultJson(string body)
    {
        await using var source = Source();
        using var processor = Processor(source, Record);
        var group = LastAttempts(1);
        MakeSpare(group[0]);
        group[0].Body = System.Text.Encoding.UTF8.GetBytes(body);
        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.DeadLetter);
        Assert.Empty(_calls);
        var (fault, _, _) = Assert.Single(await FaultsAsync(group));
        Assert.Equal((group[0].MessageId, FaultReason.ConnectionLost, null, 6), (fault.FaultedMessageId, fault.Reason, fault.ExceptionType, fault.Attempts));
        Assert.Null(fault.Message);
    }

    [Fact]
    public async Task ReplayedLastAttempts_WhileNoFaultCanBeStored_AreDeadLetters_AndEachIsCounted()
    {
        await using var source = Source();
        var logger = new FaultStorageLog();
        using var processor = Processor(source, (_, _, _) => throw new FormatException(), new() { Outage = TimeSpan.Zero }, logger: logger);
        var group = LastAttempts(2);
        // One from its own dead-letter queue, and one from that of another queue, which has no round here.
        (group[0].IsReplayed, group[0].Round, group[1].IsReplayed) = (true, (1, 1798814248), true);
        var notStored = 0L;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref notStored, value));
        listener.EnableMeasurementEvents(OutboxInstrumentation.InboxFaultsNotStored);
        await using (await RefuseFaultsAsync("53100")) await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter, Settlement.DeadLetter);
        Assert.Equal(2, _calls.Count);
        Assert.Empty(await FaultsAsync(group));
        Assert.Equal(2, Interlocked.Read(ref notStored));
        Assert.Equal(2, logger.Errors.Count);
        Assert.All(logger.Errors, error => Assert.Equal("53100", Assert.IsType<PostgresException>(error).SqlState));
    }

    private sealed class FaultStorageLog : ILogger
    {
        internal List<Exception?> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 5 && logLevel == LogLevel.Error) Errors.Add(exception);
        }
    }

    [Theory]
    [InlineData("TimedOut", FaultReason.TimedOut)]
    [InlineData("AddedLater", FaultReason.Unknown)]
    [InlineData("77", FaultReason.Unknown)]
    [InlineData("1", FaultReason.Unknown)]
    [InlineData("+2", FaultReason.Unknown)]
    [InlineData(" Failed ", FaultReason.Unknown)]
    [InlineData("Failed, TimedOut", FaultReason.Unknown)]
    [InlineData("failed", FaultReason.Unknown)]
    [InlineData("Failed", FaultReason.Failed)]
    public void ReasonOfANewerSender_CanBeRead(string text, FaultReason expected) =>
        Assert.Equal(expected, JsonSerializer.Deserialize<FaultReason>($"\"{text}\""));
}
