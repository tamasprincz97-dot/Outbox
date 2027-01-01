using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Xunit.Abstractions;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="GroupProcessor"/> without a broker: what each failure does to its own message and to the others of the group, checked
/// on the settlements and on the committed rows.
/// </summary>
public sealed partial class GroupProcessorTests(TestDbInDockerFixture fixture, ITestOutputHelper output) : TestDbTestBase(fixture), IAsyncLifetime
{
    public sealed record Work(int Number, string? Note = null);

    public sealed record WorkDone(Guid Message, int Number);

    private const int ConsumerId = 7_911;
    private const int WorkDoneTypeId = 9875;
    private readonly ConcurrentQueue<int> _calls = new();

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(WorkDoneTypeId, typeof(WorkDone));
        await ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS group_effects (message_id uuid NOT NULL, number int NOT NULL CHECK (number >= 0), note text);
            CREATE TABLE IF NOT EXISTS group_deferred (number int UNIQUE DEFERRABLE INITIALLY DEFERRED);
            CREATE TABLE IF NOT EXISTS group_versions (id uuid PRIMARY KEY, version int NOT NULL);
            CREATE SEQUENCE IF NOT EXISTS group_failures;
            CREATE OR REPLACE FUNCTION group_fail(state text, times int) RETURNS int LANGUAGE plpgsql AS $$
            BEGIN
                -- A sequence keeps its value when the transaction is undone.
                IF nextval('group_failures') <= times THEN RAISE EXCEPTION 'failed' USING ERRCODE = state; END IF;
                RETURN 1;
            END $$;
            ALTER SEQUENCE group_failures RESTART;
            TRUNCATE group_deferred;
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>What a healthy message does: one row and one event.</summary>
    private static void Record(Work work, MessageContext context)
    {
        context.Execute($"INSERT INTO group_effects VALUES ({context.MessageId}, {work.Number}, {work.Note})");
        context.Publish(new WorkDone(context.MessageId, work.Number));
    }

    [Fact]
    public async Task HealthyGroup_IsOneCommand_AndACopyInItIsAcknowledgedWithItsOriginal()
    {
        await using var source = Source();
        using var processor = Processor(source, Record);
        var group = Group(4);
        group.Add(Copy(group[1]));

        await using (await source.OpenConnectionAsync()) { }
        Assert.Equal(1, await NpgsqlOutboxWriterTests.CountCommandsAsync(() => processor.ProcessAsync(group, default).AsTask()));

        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge);
        Assert.True(group[4].Duplicate);
        Assert.Equal([0, 1, 2, 3], _calls);
        await AssertStoredAsync(group[..4], 0, 1, 2, 3);
    }

    // Three ways for one message to fail. Its neighbours commit, and no handler runs a second time.
    [Theory]
    [InlineData("throws", 0)]
    [InlineData("statement", 0)]
    [InlineData("statement", 20)]
    [InlineData("lock_timeout of its own", 0)]
    [InlineData("quoted value", 0)]
    [InlineData("division by zero", 0)]
    public async Task MessageThatFails_IsRejected_WithoutItsRows_AndTheOthersCommit(string how, int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number % 10 != 2) return;
            if (how == "throws") throw new JsonException("Not from the body.");
            if (how == "statement") context.Execute($"INSERT INTO group_effects VALUES ({context.MessageId}, {-1})");
            else if (how == "quoted value") context.Execute($"INSERT INTO group_effects VALUES ({context.MessageId}, 1, 'it''s \"{work.Note}')");
            else if (how == "division by zero") context.Execute($"SELECT 1 / {0}");
            else context.Execute($"SELECT group_fail({"55P03"}, {int.MaxValue})");
        });
        for (var round = 0; round < 4; round++)
        {
            var group = Group(4, round * 10);
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge);
            await AssertStoredAsync(group, round * 10, (round * 10) + 1, (round * 10) + 3);
        }
        Assert.Equal(16, _calls.Count);
    }

    [Fact]
    public async Task FinishedMessages_AreAcknowledged_AlsoWhenTheirHandlerNowThrows_AndNothingRepeats()
    {
        await using var source = Source();
        using var processor = Processor(source, (work, context) =>
        {
            if (work.Number == 2 && _calls.Count > 4) throw new InvalidOperationException("The row is there already.");
            Record(work, context);
        });
        var first = Group(4);
        await processor.ProcessAsync(first[1..3], default);
        // Two are done, and one of these fails now. One more fails that is not done.
        await processor.ProcessAsync(first, default);
        await processor.ProcessAsync(first, default);

        AssertSettled(first, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge);
        Assert.All(first, delivery => Assert.True(delivery.Duplicate));
        Assert.Equal(10, _calls.Count);
        await AssertStoredAsync(first, 0, 1, 2, 3);
    }

    [Fact]
    public async Task UnreadableBody_IsADeadLetterAtOnce_UnlessItsMessageIsDone()
    {
        await using var source = Source();
        using var processor = Processor(source, Record);
        var group = Group(4);
        group[0].Body = "{\"Number\":"u8.ToArray();
        group[2].Body = "null"u8.ToArray();
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter, Settlement.Acknowledge, Settlement.DeadLetter, Settlement.Acknowledge);
        await AssertStoredAsync(group, 1, 3);

        group[1].Body = "?"u8.ToArray();
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter, Settlement.Acknowledge, Settlement.DeadLetter, Settlement.Acknowledge);
    }

    // Many messages change one row by its version: all but one of a group read an old one, and read again alone.
    [Fact]
    public async Task ExecuteOneThatFindsNoRow_RunsItsHandlerAgain_AndLosesNoUpdate()
    {
        await using var source = Source(maxAutoPrepare: 20);
        var row = await NewVersionAsync();
        using var processor = Processor(source, async (work, context, ct) =>
        {
            await using var read = source.CreateCommand("SELECT version FROM group_versions WHERE id = $1");
            read.Parameters.AddWithValue(row);
            var version = (int)(await read.ExecuteScalarAsync(ct))!;
            context.ExecuteOne($"UPDATE group_versions SET version = {version + 1} WHERE id = {row} AND version = {version}");
            Record(work, context);
        });
        var group = Group(8);

        await processor.ProcessAsync(group, default);

        Assert.All(group, delivery => Assert.Equal(Settlement.Acknowledge, delivery.Settlement));
        await AssertStoredAsync(group, 0, 1, 2, 3, 4, 5, 6, 7);
        Assert.Equal(8, await ScalarAsync($"SELECT version FROM group_versions WHERE id = '{row}'"));
        Assert.Equal(15, _calls.Count);
    }

    [Fact]
    public async Task ExecuteOneThatNeverFindsOneRow_IsRejected_AfterThreeMoreReads()
    {
        await using var source = Source();
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number == 1) context.ExecuteOne($"UPDATE group_versions SET version = 1 WHERE id = {Guid.NewGuid()}");
        });
        var group = Group(3);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge);
        Assert.Equal([0, 1, 2, 1, 1, 1], _calls);
        await AssertStoredAsync(group, 0, 2);
    }

    [Theory]
    [InlineData("40P01", 3, true)]
    [InlineData("40001", 3, true)]
    [InlineData("40001", 4, false)]
    public async Task DeadlockOrSerializationFailure_IsRepeatedThreeTimes_AndNeverCounted(string state, int times, bool commits)
    {
        await using var source = Source();
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number == 1) context.Execute($"SELECT group_fail({state}, {times})");
        });
        var group = Group(3);

        await processor.ProcessAsync(group, default);

        var expected = commits ? Settlement.Acknowledge : Settlement.Return;
        AssertSettled(group, expected, expected, expected);
        Assert.Equal([0, 1, 2], _calls);
        await AssertStoredAsync(group, commits ? [0, 1, 2] : []);
    }

    // A constraint that is checked at the commit names no statement, and a value that Npgsql cannot send ends the recording.
    [Theory]
    [InlineData("commit", 0)]
    [InlineData("commit", 20)]
    [InlineData("value", 0)]
    [InlineData("value", 20)]
    [InlineData("timeout", 20)]
    public async Task ErrorThatNamesNoMessage_IsFoundByTryingEachAlone_AndTheNextGroupsAreHealthy(string how, int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare, commandTimeout: 1);
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number != 1) return;
            if (how == "commit") context.Execute($"INSERT INTO group_deferred VALUES ({1}), ({1})");
            else if (how == "timeout") context.Execute($"SELECT pg_sleep({3})");
            else context.Execute($"SELECT {new object()}");
        });
        var group = Group(3);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge);
        Assert.Equal([0, 1, 2, 0, 1, 2], _calls);
        await AssertStoredAsync(group, 0, 2);
        for (var round = 1; round < 4; round++)
        {
            var next = Group(3, round * 10);
            await processor.ProcessAsync(next, default);
            await AssertStoredAsync(next, round * 10, (round * 10) + 1, (round * 10) + 2);
        }
    }

    // One message and one event go as plain values, several as arrays. Each form names its message, its duplicate and its events alike.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task GroupsOfOneAndOfMany_InTurn_StoreTheSame_AndFindTheirDuplicates(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number == 90) context.Execute($"SELECT {new object()}");
        });
        foreach (var size in new[] { 1, 3, 1, 1, 2, 1 })
        {
            var group = Group(size);
            await processor.ProcessAsync(group, default);
            await AssertStoredAsync(group, [.. Enumerable.Range(0, size)]);
            await processor.ProcessAsync(group, default);
            Assert.All(group, delivery => Assert.Equal((Settlement.Acknowledge, true), (delivery.Settlement, delivery.Duplicate)));
            await AssertStoredAsync(group, [.. Enumerable.Range(0, size)]);
            // Npgsql gives the commands up, so the next group needs new ones.
            var bad = Group(1, 90);
            await processor.ProcessAsync(bad, default);
            AssertSettled(bad, Settlement.Reject);
        }
        // The columns beside the content.
        Assert.Equal(["1 0"], (await RowsAsync($"SELECT DISTINCT content_format || ' ' || content_encoding FROM {TestLayout.Tables.FirstInsert} WHERE type_id = {WorkDoneTypeId} AND $1 IS NOT NULL", [])));
    }

    // A slow group must end before the broker loses patience, and must still get on: the first message is always tried.
    [Fact]
    public async Task GroupOverItsTime_TriesOneMessageAlone_CountsIt_AndReturnsTheRest()
    {
        await using var source = Source();
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number == 0) context.Execute($"INSERT INTO group_deferred VALUES ({1}), ({1})");
        }, new() { Group = TimeSpan.Zero });
        var group = Group(3);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Reject, Settlement.Return, Settlement.Return);
        await AssertStoredAsync(group);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("read")]
    [InlineData("batch")]
    [InlineData("too many connections")]
    public async Task DatabaseAway_ReturnsTheWholeGroup_AfterAWait_AndTheNextTimeItCommits(string when)
    {
        await using var proxy = when == "connect" ? Proxy() : null;
        await using var source = Source(20, port: proxy?.Port);
        var time = new CountingTime();
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number != 1) return;
            if (when == "read" && _calls.Count < 4) throw new InvalidOperationException("EF Core", new NpgsqlException("lost", new IOException()));
            if (when == "batch") context.Execute($"SELECT pg_terminate_backend(pg_backend_pid()) WHERE nextval('group_failures') = 1");
            if (when == "too many connections") context.Execute($"SELECT group_fail({"53300"}, {1})");
        }, new() { Outage = TimeSpan.FromMilliseconds(1) }, time: time);
        var group = Group(3);

        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Return, Settlement.Return, Settlement.Return);
        Assert.Equal(1, time.Waits);
        await AssertStoredAsync(group);

        proxy?.RefuseNewConnections(TimeSpan.Zero);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 1, 2);
    }

    // Npgsql finds out while it prepares the batch, and leaves the commands of that batch unusable.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task ConnectionLostUnderABatch_ReturnsTheGroup_AndTheNextGroupsCommit(int maxAutoPrepare)
    {
        await using var proxy = Proxy();
        proxy.RefuseNewConnections(TimeSpan.Zero);
        await using var source = Source(maxAutoPrepare, port: proxy.Port);
        var cut = false;
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number == 1 && cut) proxy.Cut();
        }, new() { Outage = TimeSpan.Zero });
        for (var round = 0; round < 3; round++)
        {
            cut = false;
            var healthy = Group(3);
            await processor.ProcessAsync(healthy, default);
            await AssertStoredAsync(healthy, 0, 1, 2);
            cut = true;
            var lost = Group(4);
            await processor.ProcessAsync(lost, default);
            AssertSettled(lost, Settlement.Return, Settlement.Return, Settlement.Return, Settlement.Return);
            await AssertStoredAsync(lost);
        }
    }

    [Fact]
    public async Task MarkerThatAnotherTransactionHolds_ReturnsTheGroupInTime_ButItsFailuresCount()
    {
        await using var source = Source();
        using var processor = Processor(source, (work, context) =>
        {
            if (work.Number == 2) throw new InvalidOperationException("It always fails.");
            Record(work, context);
        }, new() { MarkerWait = TimeSpan.FromMilliseconds(200) });
        var group = Group(3);
        await using var holder = await source.OpenConnectionAsync();
        await using (var held = await holder.BeginTransactionAsync())
        {
            Assert.True(await NpgsqlInbox.TryClaimAsync(holder, held, group[1].MessageId, ConsumerId, TestSchema.Current));
            await processor.ProcessAsync(group, default).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            AssertSettled(group, Settlement.Return, Settlement.Return, Settlement.Reject);
        }
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Reject);
        await AssertStoredAsync(group, 0, 1);
    }

    // A missing table is no fault of the messages, which would all become dead letters.
    [Fact]
    public async Task InboxThatCannotBeWritten_ReturnsTheGroup()
    {
        await using var source = Source();
        using var processor = Processor(source, Record, new() { Outage = TimeSpan.Zero }, schema: "nowhere");
        var group = Group(2);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Return, Settlement.Return);
    }

    // The grant is no fault of the messages, and it names no message. A constraint that is checked at the commit names none either,
    // and is the fault of one: ErrorThatNamesNoMessage_IsFoundByTryingEachAlone_AndTheNextGroupsAreHealthy.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task OutboxThatCannotBeWritten_ReturnsTheGroup_AndNothingIsLostOrRepeatedOnceItCan(int size)
    {
        var role = "group_consumer_" + Guid.NewGuid().ToString("N");
        var schema = TestSchema.Current;
        await ExecuteAsync($"""
            CREATE ROLE {role} LOGIN PASSWORD 'consumer';
            GRANT USAGE ON SCHEMA {schema}, public TO {role};
            GRANT SELECT, INSERT ON ALL TABLES IN SCHEMA {schema}, public TO {role};
            REVOKE INSERT ON {TestLayout.Tables.FirstInsert} FROM {role};
            """);
        await using (var source = Source(user: role))
        {
            var time = new CountingTime();
            using var processor = Processor(source, Record, new() { Outage = TimeSpan.FromMilliseconds(1) }, time: time);
            var group = Group(size);
            var all = Enumerable.Range(0, size).ToArray();
            // More often than the delivery limit.
            for (var delivery = 1; delivery <= 6; delivery++)
            {
                await processor.ProcessAsync(group, default);
                Assert.All(group, message => Assert.Equal(Settlement.Return, message.Settlement));
                Assert.Equal(delivery, time.Waits);
                Assert.Equal(delivery * size, _calls.Count);
            }
            await AssertStoredAsync(group);

            await ExecuteAsync($"GRANT INSERT ON {TestLayout.Tables.FirstInsert} TO {role}");
            await processor.ProcessAsync(group, default);
            Assert.All(group, message => Assert.Equal((Settlement.Acknowledge, false), (message.Settlement, message.Duplicate)));
            await AssertStoredAsync(group, all);
        }
        await ExecuteAsync($"DROP OWNED BY {role}; DROP ROLE {role};");
    }

    [Fact]
    public async Task ScheduledMessages_BelongToTheirMessage_AndInheritItsCorrelation()
    {
        await using var source = Source();
        var due = new DateTimeOffset(2099, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var (kept, dropped, earlier) = (new Guid[3], Guid.Empty, Guid.Empty);
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            kept[work.Number] = context.Schedule(new WorkDone(context.MessageId, work.Number), due);
            if (work.Number == 1) context.Execute($"SELECT 1 / {0}");
            if (work.Number != 2) return;
            dropped = context.Schedule(new WorkDone(context.MessageId, work.Number), due);
            context.CancelScheduled(dropped);
            context.CancelScheduled(Guid.NewGuid());
            if (earlier != Guid.Empty) context.CancelScheduled(earlier);
        });
        var group = Group(3);
        group[0].CorrelationId = Guid.NewGuid();
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 2);
        Assert.Equal([$"{kept[0]} {group[0].CorrelationId} {due.ToUnixTimeSeconds()}", $"{kept[2]}  {due.ToUnixTimeSeconds()}"], await ScheduledAsync([.. kept, dropped]));

        earlier = kept[0];
        group = [Group(1, 2)[0]];
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        Assert.Empty(await ScheduledAsync([earlier, dropped]));
        Assert.Single(await ScheduledAsync([kept[2]]));
    }

    private async Task<List<string>> ScheduledAsync(Guid[] ids)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(TestSchema.In(
            "SELECT concat(id, ' ', correlation_id, ' ', extract(epoch FROM due_at)::bigint) FROM outbox.scheduled_messages WHERE id = ANY($1) ORDER BY array_position($1, id)"));
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    // As the outbox that cannot be written: the migration or the grant is missing, and no message is to blame.
    [Theory]
    [InlineData("INSERT")]
    [InlineData("DELETE")]
    public async Task ScheduleTableThatCannotBeWritten_ReturnsTheGroup(string right)
    {
        var role = "group_consumer_" + Guid.NewGuid().ToString("N");
        var (schema, table) = (TestSchema.Current, TestSchema.In("outbox.scheduled_messages"));
        await ExecuteAsync($"""
            CREATE ROLE {role} LOGIN PASSWORD 'consumer';
            GRANT USAGE ON SCHEMA {schema}, public TO {role};
            GRANT SELECT, INSERT, DELETE ON ALL TABLES IN SCHEMA {schema}, public TO {role};
            REVOKE {right} ON {table} FROM {role};
            """);
        await using (var source = Source(user: role))
        {
            using var processor = Processor(source, (work, context) =>
            {
                Record(work, context);
                context.CancelScheduled(context.Schedule(new WorkDone(context.MessageId, work.Number), DateTimeOffset.MaxValue));
            }, new() { Outage = TimeSpan.FromMilliseconds(1) });
            var group = Group(3);
            for (var delivery = 0; delivery < 6; delivery++)
            {
                await processor.ProcessAsync(group, default);
                AssertSettled(group, Settlement.Return, Settlement.Return, Settlement.Return);
            }
            await AssertStoredAsync(group);
            await ExecuteAsync($"GRANT {right} ON {table} TO {role}");
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge, Settlement.Acknowledge);
            await AssertStoredAsync(group, 0, 1, 2);
        }
        await ExecuteAsync($"DROP OWNED BY {role}; DROP ROLE {role};");
    }

    // The outbox insert fails here as well, but because of what one message publishes.
    [Fact]
    public async Task EventThatTheOutboxRefuses_CountsForItsMessageOnly()
    {
        await using var source = Source();
        var used = OutboxMessageIds.New();
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number != 1) return;
            context.Publish(new WorkDone(Guid.Empty, 1), new() { EventId = used });
            context.Publish(new WorkDone(Guid.Empty, 1), new() { EventId = used });
        });
        var group = Group(3);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 2);
    }

    // The commit is seen from another connection while its answer is held back, so the connection is cut after it.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task AnswerOfTheCommitLost_ReturnsTheGroup_AndTheNextDeliveryFindsTheMarkers(int maxAutoPrepare)
    {
        await using var proxy = Proxy();
        proxy.RefuseNewConnections(TimeSpan.Zero);
        await using var source = Source(maxAutoPrepare, port: proxy.Port);
        var hold = false;
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (hold && work.Number == 12) proxy.HoldAnswers();
        }, new() { Outage = TimeSpan.Zero });
        await processor.ProcessAsync(Group(3), default);
        var group = Group(3, 10);

        hold = true;
        var processing = processor.ProcessAsync(group, default).AsTask();
        for (var wait = 0; await StoredMarkersAsync(group) < 3; wait++)
        {
            Assert.True(wait < 400, "The commit is not seen.");
            await Task.Delay(25);
        }
        Assert.False(processing.IsCompleted);
        hold = false;
        proxy.Cut();
        proxy.ReleaseAnswers();
        await processing.WaitAsync(TimeSpan.FromSeconds(20));
        AssertSettled(group, Settlement.Return, Settlement.Return, Settlement.Return);
        await AssertStoredAsync(group, 10, 11, 12);

        await processor.ProcessAsync(group, default);
        Assert.All(group, delivery => Assert.Equal((Settlement.Acknowledge, true), (delivery.Settlement, delivery.Duplicate)));
        await AssertStoredAsync(group, 10, 11, 12);
    }

    [Fact]
    public async Task GroupOverItsTime_IsNotSentAgain_AfterItsDuplicatesLeft()
    {
        await using var source = Source();
        using var processor = Processor(source, Record, new() { Group = TimeSpan.Zero });
        var group = Group(2);
        await processor.ProcessAsync(group[..1], default);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Return);
        Assert.True(group[0].Duplicate);
        await AssertStoredAsync(group, 0);
    }

    // The guard of ExecuteOne and the statement in it are one command, and only the guard means that the handler must read again.
    [Fact]
    public async Task ExecuteOneWhoseStatementItselfFails_IsRejected_WithoutAnotherRead()
    {
        await using var source = Source();
        var row = await NewVersionAsync();
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number == 1) context.ExecuteOne($"UPDATE group_versions SET version = 1 / {0} WHERE id = {row}");
            if (work.Number == 2) context.ExecuteOne($"UPDATE group_versions SET version = {"x"}::text::int WHERE id = {row}");
        });
        var group = Group(4);

        await processor.ProcessAsync(group, default);

        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Reject, Settlement.Acknowledge);
        Assert.Equal([0, 1, 2, 3], _calls);
        await AssertStoredAsync(group, 0, 3);
    }

    [Fact]
    public async Task ExecuteOneThatChangesSeveralRows_RunsItsHandlerAgain_AndIsRejected()
    {
        await using var source = Source();
        Guid[] rows = [await NewVersionAsync(), await NewVersionAsync()];
        using var processor = Processor(source, (_, context) => context.ExecuteOne($"UPDATE group_versions SET version = 9 WHERE id = ANY({rows})"));
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Reject);
        Assert.Equal(4, _calls.Count);
        Assert.Equal(0, await ScalarAsync($"SELECT max(version) FROM group_versions WHERE id IN ('{rows[0]}', '{rows[1]}')"));
    }

    [Fact]
    public async Task StopThatNoLongerWaits_ReturnsWhatIsNotCommitted()
    {
        await using var source = Source();
        using var stop = new CancellationTokenSource();
        using var processor = Processor(source, async (work, context, ct) =>
        {
            Record(work, context);
            if (work.Number != 1) return;
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
        });
        var group = Group(3);
        await processor.ProcessAsync(group, stop.Token);
        AssertSettled(group, Settlement.Return, Settlement.Return, Settlement.Return);
        await AssertStoredAsync(group);
    }

    [Fact]
    public async Task ContextUsedAfterItsHandler_Throws_AndRecordsForNobody()
    {
        await using var source = Source();
        MessageContext? kept = null;
        using var processor = Processor(source, (_, context) => kept = context);
        await processor.ProcessAsync(Group(1), default);
        Assert.Throws<InvalidOperationException>(() => kept!.Execute($"SELECT 1"));
        Assert.Throws<InvalidOperationException>(() => kept!.Publish(new WorkDone(Guid.Empty, 1)));
        Assert.Throws<InvalidOperationException>(() => kept!.MessageId);
    }

    [Fact]
    public void DataSourceWithoutTheFailedCommand_IsRefused()
    {
        using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        Assert.Throws<ArgumentException>(() => Processor(source, Record));
    }

    // Texts that begin alike, are equally long and have as many values share their commands, whose values change their types too.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task RecordedStatements_KeepTheirTextAndValues_WhateverRanBefore(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        using var processor = Processor(source, (work, context) =>
        {
            var id = context.MessageId;
            switch (work.Number % 5)
            {
                case 0: context.Execute($"INSERT INTO group_effects VALUES ({id}, {work.Number}, 'a')"); break;
                case 1: context.Execute($"INSERT INTO group_effects VALUES ({id}, {work.Number}, 'b')"); break;
                case 2: context.Execute($"INSERT INTO group_effects VALUES ({id}, {(long)work.Number}, 'b')"); break;
                case 3: context.Execute($"INSERT INTO group_effects SELECT {id}, n, {work.Note} FROM unnest({new List<int>(Enumerable.Repeat(work.Number, work.Number))}) AS u(n) LIMIT 1"); break;
                default: context.ExecuteOne($"INSERT INTO group_effects VALUES ({id}, {work.Number}, {work.Note})"); break;
            }
        });
        foreach (var size in new[] { 16, 3, 16, 7, 16 })
        {
            var group = Group(size);
            await processor.ProcessAsync(group, default);
            Assert.All(group, delivery => Assert.Equal(Settlement.Acknowledge, delivery.Settlement));
            var rows = await RowsAsync("SELECT message_id || ' ' || number || ' ' || coalesce(note, '-') FROM group_effects WHERE message_id = ANY($1)", group);
            Assert.Equal(group.Select((delivery, i) => $"{delivery.MessageId} {i} " + (i % 5) switch { 0 => "a", 1 or 2 => "b", _ => i % 2 == 0 ? $"note {i}" : "-" }).Order(),
                rows.Order());
        }
    }

    // A handler that gives up quietly may have done only half of its work, so nothing of it is committed either.
    [Theory]
    [InlineData("throws")]
    [InlineData("returns")]
    public async Task HandlerThatTakesTooLong_IsCanceled_AndFailsItsMessageOnly(string end)
    {
        await using var source = Source();
        using var processor = Processor(source, async (work, context, ct) =>
        {
            Record(work, context);
            if (work.Number != 1) return;
            var waited = Task.Delay(Timeout.Infinite, ct);
            if (end == "throws") await waited;
            else await waited.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }, new() { HandlerTimeout = TimeSpan.FromMilliseconds(200) });

        var group = Group(4);
        await processor.ProcessAsync(group, default).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge, Settlement.Acknowledge);
        await AssertStoredAsync(group, 0, 2, 3);

        var next = Group(2, first: 2);
        await processor.ProcessAsync(next, default);
        AssertSettled(next, Settlement.Acknowledge, Settlement.Acknowledge);
    }

    [Fact]
    public async Task StoredMessageWhoseHandlerTakesTooLong_IsAcknowledged()
    {
        await using var source = Source();
        var hangs = false;
        using var processor = Processor(source, async (work, context, ct) =>
        {
            Record(work, context);
            if (hangs) await Task.Delay(Timeout.Infinite, ct);
        }, new() { HandlerTimeout = TimeSpan.FromMilliseconds(200) });
        var group = Group(1);
        await processor.ProcessAsync(group, default);
        hangs = true;
        await processor.ProcessAsync(group, default).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        AssertSettled(group, Settlement.Acknowledge);
        Assert.True(group[0].Duplicate);
        await AssertStoredAsync(group, 0);
    }

    // The limit is for one message and not for the group.
    [Fact]
    public async Task HandlersThatTakeLongTogether_AreNotCanceled()
    {
        await using var source = Source();
        using var processor = Processor(source, async (work, context, ct) =>
        {
            await Task.Delay(400, ct);
            Record(work, context);
        }, new() { HandlerTimeout = TimeSpan.FromSeconds(1.5) });
        var group = Group(5);
        await processor.ProcessAsync(group, default);
        Assert.All(group, delivery => Assert.Equal(Settlement.Acknowledge, delivery.Settlement));
        await AssertStoredAsync(group, 0, 1, 2, 3, 4);
    }

    [Fact]
    public async Task StatementThatIsNotAllowed_FailsItsMessageOnly()
    {
        await using var source = Source();
        using var processor = Processor(source, (work, context) =>
        {
            Record(work, context);
            if (work.Number == 0) context.Execute($"COMMIT");
            if (work.Number == 1) context.Execute($"{"SELECT"} 1");
        });
        var group = Group(3);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Reject, Settlement.Reject, Settlement.Acknowledge);
        await AssertStoredAsync(group, 2);
    }

    // Without the decoded message. The gates of the design, 2,400 B alone and 1,300 B in groups of 16, include 760 B of RabbitMQ.Client.
    // What the receiver itself will need must fit in the rest too.
    [Theory]
    [InlineData(16)]
    [InlineData(1)]
    public async Task WarmGroup_AllocatesLittleForEachMessage(int size)
    {
        await using var source = Source(maxAutoPrepare: 20);
        // With the same library assemblies, a group of one took 1,460 B on Npgsql 10.0.3 and 1,685 B on 11.0.0: the rest is Npgsql's own.
        var npgsql11 = typeof(NpgsqlConnection).Assembly.GetName().Version!.Major >= 11;
        var limit = size == 1 ? (npgsql11 ? 1_880 : 1_640) : 540;
        using var processor = Processor(source, static (work, context) => Record(work, context), count: false);
        var allocated = await WarmAllocation.MeasureAsync(async () =>
        {
            const int Rounds = 200;
            var groups = Enumerable.Range(0, Rounds * 2).Select(_ => Group(size)).ToArray();
            for (var i = 0; i < Rounds; i++) await processor.ProcessAsync(groups[i], default);
            var body = groups[0][0].Body;
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < Rounds * size; i++) JsonSerializer.Deserialize(body.Span, Json);
            var decoded = GC.GetTotalAllocatedBytes(precise: true) - before;
            before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = Rounds; i < groups.Length; i++) await processor.ProcessAsync(groups[i], default);
            return (GC.GetTotalAllocatedBytes(precise: true) - before - decoded) / (double)(Rounds * size);
        }, limit);
        output.WriteLine($"{allocated:F0} B for each message in groups of {size}");
        Assert.InRange(allocated, 0, limit);
    }

    private PausableTcpProxy Proxy()
    {
        var database = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        var proxy = PausableTcpProxy.Start(database.Host!, database.Port);
        proxy.RefuseNewConnections(TimeSpan.FromMinutes(1));
        return proxy;
    }

    private static readonly JsonTypeInfo<Work> Json = (JsonTypeInfo<Work>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Work));

    private sealed class Handler(Func<Work, MessageContext, CancellationToken, ValueTask> handle) : IHandle<Work>
    {
        public ValueTask HandleAsync(Work message, MessageContext context, CancellationToken ct) => handle(message, context, ct);
    }

    private sealed class CountingTime : TimeProvider
    {
        public int Waits;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // The timer for the handlers begins without a time.
            if (dueTime != Timeout.InfiniteTimeSpan) Waits++;
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private HandlerRoute _route = null!;

    private GroupProcessor Processor(NpgsqlDataSource source, Action<Work, MessageContext> handle, GroupLimits? limits = null,
        string? schema = null, TimeProvider? time = null, bool count = true) => Processor(source, (work, context, _) =>
        {
            handle(work, context);
            return ValueTask.CompletedTask;
        }, limits, schema, time, count);

    private GroupProcessor Processor(NpgsqlDataSource source, Func<Work, MessageContext, CancellationToken, ValueTask> handle,
        GroupLimits? limits = null, string? schema = null, TimeProvider? time = null, bool count = true, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        _route = new HandlerRoute<Work>(new Handler(!count ? handle : (work, context, ct) =>
        {
            _calls.Enqueue(work.Number);
            return handle(work, context, ct);
        }), Json);
        return new(source, new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, null, TestLayout.Current,
            schema: schema ?? TestSchema.Current), ConsumerId, limits, time ?? TimeProvider.System, logger ?? NullLogger.Instance);
    }

    private List<Delivery> Group(int count, int first = 0) => [.. Enumerable.Range(first, count).Select(number => new Delivery
    {
        MessageId = OutboxMessageIds.New(),
        Route = _route,
        Body = JsonSerializer.SerializeToUtf8Bytes(new Work(number, number % 2 == 0 ? $"note {number}" : null)),
    })];

    private static Delivery Copy(Delivery of) => new() { MessageId = of.MessageId, Route = of.Route, Body = of.Body };

    private static void AssertSettled(List<Delivery> group, params Settlement[] expected) =>
        Assert.Equal(expected, group.Select(delivery => delivery.Settlement));

    /// <summary>Exactly the messages with <paramref name="numbers"/> have their row, their marker and, by content, their event.</summary>
    private async Task AssertStoredAsync(List<Delivery> group, params int[] numbers)
    {
        var messages = group.ToDictionary(delivery => delivery.MessageId, delivery => Number(delivery));
        var expected = numbers.Order().ToArray();
        var rows = await RowsAsync("SELECT message_id || ' ' || number FROM group_effects WHERE message_id = ANY($1)", group);
        Assert.Equal(messages.Where(m => m.Value is { } n && expected.Contains(n)).Select(m => $"{m.Key} {m.Value}").Order(), rows.Order());
        Assert.Equal(expected.Length, rows.Count);
        var markers = await RowsAsync(TestSchema.In($"SELECT message_id::text FROM outbox.inbox_messages WHERE consumer_id = {ConsumerId} AND message_id = ANY($1)"), group);
        Assert.Equal(rows.Select(row => row[..36]).Order(), markers.Order());
        var events = await RowsAsync($"""
            SELECT convert_from(content, 'UTF8') FROM {TestLayout.Tables.FirstInsert}
            WHERE type_id = {WorkDoneTypeId} AND substring(convert_from(content, 'UTF8') FROM '[0-9a-f-]{"{36}"}')::uuid = ANY($1)
            """, group);
        Assert.Equal(rows.Order(), events.Select(json => JsonSerializer.Deserialize<WorkDone>(json, JsonSerializerOptions.Web)!)
            .Select(done => $"{done.Message} {done.Number}").Order());
    }

    private async Task<int> StoredMarkersAsync(List<Delivery> group) => (await RowsAsync(TestSchema.In(
        $"SELECT message_id::text FROM outbox.inbox_messages WHERE consumer_id = {ConsumerId} AND message_id = ANY($1)"), group)).Count;

    private static int? Number(Delivery delivery)
    {
        try { return JsonSerializer.Deserialize<Work>(delivery.Body.Span)?.Number; }
        catch (JsonException) { return null; }
    }

    private async Task<List<string>> RowsAsync(string sql, List<Delivery> group)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. group.Select(delivery => delivery.MessageId)] });
        var rows = new List<string>();
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    private async Task<Guid> NewVersionAsync()
    {
        var id = Guid.NewGuid();
        await ExecuteAsync($"INSERT INTO group_versions VALUES ('{id}', 0)");
        return id;
    }

    private NpgsqlDataSource Source(int maxAutoPrepare = 0, int commandTimeout = 30, int? port = null, string? user = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
        {
            IncludeFailedBatchedCommand = true, MaxAutoPrepare = maxAutoPrepare, AutoPrepareMinUsages = 1, CommandTimeout = commandTimeout,
        };
        if (user is not null) (builder.Username, builder.Password) = (user, "consumer");
        if (port is { } other) (builder.Host, builder.Port) = ("127.0.0.1", other);
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    private async Task<int> ScalarAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
