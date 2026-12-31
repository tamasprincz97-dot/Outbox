using System.Net.Sockets;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using SelectorEvent = Princz.Outbox.Test.TestCases.OutboxWriterPerformanceContractTests.SelectorEvent;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="NpgsqlRecordedBatch"/>: markers, recorded statements and events of a group commit in one round trip or not at
/// all, and a message that fails or was processed before leaves the recording without its neighbours.
/// </summary>
public sealed class NpgsqlRecordedBatchTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    public sealed record RecordedEvent(int Number);

    private const int ConsumerId = 7_901;
    private readonly NpgsqlOutboxWriterTests.CountingNotifier _notifier = new();

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(9873, typeof(RecordedEvent));
        MessageTypeHelper.Add(9601, typeof(SelectorEvent));
        await ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS recorded_effects (message_id uuid NOT NULL, number int NOT NULL CHECK (number >= 0));
            CREATE TABLE IF NOT EXISTS recorded_deferred (id uuid UNIQUE DEFERRABLE INITIALLY DEFERRED)
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Group_CommitsMarkersStatementsAndEvents_InOneCommand_AndWakesTheDispatcherOnce()
    {
        await using var source = Source();
        using var batch = Batch();
        var ids = NewIds(4);
        var events = ids[..3].Select(id => Record(batch, id)).ToList();
        // Another serializer format: the insert then has a format for each row.
        events.Add(batch.Publish(new SelectorEvent(OutboxMessageIds.New(), 1)));
        batch.Keep(ids[3]);

        await using (await source.OpenConnectionAsync()) { } // a new physical connection would count as one more
        Assert.Equal(1, await NpgsqlOutboxWriterTests.CountCommandsAsync(() => batch.SendAsync(source, default).AsTask()));

        Assert.Equal((4, 3, 4), await StoredAsync(ids, events));
        Assert.Equal(1, _notifier.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task FailedStatement_NamesItsMessage_AndTheRestIsSentAgain(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        using var batch = Batch();
        // Several rounds, because the commands and their prepared statements are kept.
        for (var round = 0; round < 6; round++)
        {
            var ids = NewIds(4);
            var events = new List<Guid>();
            for (var i = 0; i < ids.Length; i++) events.Add(Record(batch, ids[i], number: i == 2 ? -1 : i, effects: i));

            var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(source, default).AsTask());
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.False(batch.IsMarkerConflict(error));
            Assert.Equal(2, batch.OwnerOf(error));
            Assert.Equal((0, 0, 0), await StoredAsync(ids, events));

            Assert.Equal(ids[2], batch.RemoveAt(2));
            await batch.SendAsync(source, default);
            // Messages 1 and 3 recorded one and three statements, message 0 none.
            Assert.Equal((3, 4, 3), await StoredAsync(ids, events));
            Assert.Equal((0, 0, 0), await StoredAsync([ids[2]], [events[2]]));
            batch.Clear();
            Assert.Equal(0, batch.Count);
        }
        Assert.Equal(6, _notifier.Calls);
    }

    [Fact]
    public async Task ExistingMarkers_KeepNothing_AndTheRestIsSentWithoutThem()
    {
        await using var source = Source();
        using var batch = Batch();
        var ids = NewIds(4);
        Record(batch, ids[3]);
        Record(batch, ids[1]);
        await batch.SendAsync(source, default);
        batch.Clear();

        var events = ids.Select(id => Record(batch, id)).ToArray();
        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(source, default).AsTask());
        Assert.True(batch.IsMarkerConflict(error));
        Assert.Equal(-1, batch.OwnerOf(error));
        Assert.Equal((2, 2, 0), await StoredAsync(ids, events));

        var stored = new List<Guid>();
        await batch.RemoveStoredAsync(source, stored, default);
        Assert.Equal(new[] { ids[1], ids[3] }, stored.Order());
        Assert.Equal(2, batch.Count);
        await batch.SendAsync(source, default);

        Assert.Equal((4, 4, 2), await StoredAsync(ids, events));
        Assert.Equal((2, 2, 0), await StoredAsync([ids[1], ids[3]], [events[1], events[3]]));
    }

    // The same key for another consumer is another marker, and a handler's own unique violation is not a marker conflict.
    [Fact]
    public async Task UniqueViolationOfAHandler_IsNotAMarkerConflict_AndAnotherConsumerHasItsOwnMarkers()
    {
        await using var source = Source();
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS recorded_unique (id uuid PRIMARY KEY)");
        using var batch = Batch();
        using var other = Batch(ConsumerId + 1);
        var id = OutboxMessageIds.New();
        Record(batch, id);
        await batch.SendAsync(source, default);
        batch.Clear();
        Record(other, id);
        await other.SendAsync(source, default);

        batch.Execute(Command("INSERT INTO recorded_unique VALUES ($1), ($1)", id));
        batch.Keep(OutboxMessageIds.New());
        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(source, default).AsTask());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.False(batch.IsMarkerConflict(error));
        Assert.Equal(0, batch.OwnerOf(error));
    }

    // A handler that threw after it had recorded something: only its own recording is forgotten.
    [Fact]
    public async Task Forget_DropsWhatWasRecordedSinceTheLastMessage()
    {
        await using var source = Source();
        using var batch = Batch();
        var ids = NewIds(2);
        var kept = Record(batch, ids[0]);
        batch.Execute(Effect(ids[1], 1));
        var forgotten = batch.Publish(new RecordedEvent(1));
        batch.Forget();
        var last = Record(batch, ids[1]);
        // Never kept, so it is not sent either.
        batch.Execute(Effect(ids[1], 2));
        await batch.SendAsync(source, default);

        Assert.Equal((2, 2, 2), await StoredAsync(ids, [kept, last]));
        Assert.Equal((0, 0, 0), await StoredAsync([], [forgotten]));
    }

    // The error comes with the answer to the commit, after every statement has succeeded.
    [Fact]
    public async Task CommitThatFails_Throws_KeepsNothing_AndWakesNobody()
    {
        await using var source = Source();
        using var batch = Batch();
        var id = OutboxMessageIds.New();
        var published = Record(batch, id);
        batch.Execute(Command("INSERT INTO recorded_deferred VALUES ($1), ($1)", id));
        batch.Keep(OutboxMessageIds.New());

        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(source, default).AsTask());

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.False(batch.IsMarkerConflict(error));
        Assert.Equal((0, 0, 0), await StoredAsync([id], [published]));
        Assert.Equal(0, _notifier.Calls);
    }

    // Disposing a reader would swallow this timeout, and the delivery would be acknowledged with nothing stored.
    [Fact]
    public async Task TimeoutAfterAStatementWithRows_Throws_AndKeepsNothing()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Include Failed Batched Command=true;Command Timeout=1;Max Auto Prepare=20;Auto Prepare Min Usages=1");
        using var batch = Batch();
        var id = OutboxMessageIds.New();
        batch.Execute(Command("INSERT INTO recorded_effects VALUES ($1, 1) RETURNING number", id));
        batch.Execute(new NpgsqlBatchCommand("SELECT pg_sleep(10)"));
        var published = Record(batch, id);

        await Assert.ThrowsAnyAsync<NpgsqlException>(() => batch.SendAsync(source, default).AsTask());

        Assert.Equal((0, 0, 0), await StoredAsync([id], [published]));
        Assert.Equal(0, _notifier.Calls);

        // The recording is empty, and works on the next connection.
        Assert.Equal(0, batch.Count);
        var next = OutboxMessageIds.New();
        var last = Record(batch, next);
        await batch.SendAsync(source, default);
        Assert.Equal((1, 1, 1), await StoredAsync([next], [last]));
    }

    // The server answers with an error before it closes the connection, so the recording stays, and must work on the next one.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task ServerThatEndsTheConnection_LeavesARecordingThatCanBeSentAgain(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        await ExecuteAsync("DROP TABLE IF EXISTS recorded_restart; CREATE TABLE recorded_restart (done int)");
        using var batch = Batch();
        var ids = NewIds(3);
        var events = new List<Guid> { Record(batch, ids[0]) };
        batch.Execute(new NpgsqlBatchCommand("SELECT pg_terminate_backend(pg_backend_pid()) WHERE NOT EXISTS (SELECT FROM recorded_restart)"));
        events.Add(Record(batch, ids[1]));
        events.Add(Record(batch, ids[2]));

        Assert.True(NpgsqlOutage.IsDatabaseAway(await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(source, default).AsTask())));
        Assert.Equal(3, batch.Count);
        Assert.Equal((0, 0, 0), await StoredAsync(ids, events));

        await ExecuteAsync("INSERT INTO recorded_restart VALUES (1)");
        await batch.SendAsync(source, default);
        Assert.Equal((3, 3, 3), await StoredAsync(ids, events));
    }

    // Each row keeps its own type, format and content when a neighbour leaves, also when the group changes to the other insert.
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task EventsAfterARemoval_KeepTheirOwnContent(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        using var batch = Batch();
        for (var round = 0; round < 6; round++)
        {
            var expected = new List<string>();
            var published = new List<Guid>();
            for (var i = 0; i < 5; i++)
            {
                // Messages 1 and, in every other round, 3 have another serializer format. Message 1 leaves.
                object message = i == 1 || (i == 3 && round % 2 == 1) ? new SelectorEvent(OutboxMessageIds.New(), i) : new RecordedEvent((int)Math.Pow(10, i) + round);
                var id = message is SelectorEvent other ? batch.Publish(other) : batch.Publish((RecordedEvent)message);
                published.Add(id);
                batch.Keep(OutboxMessageIds.New());
                var serializer = ((OutboxSerializers)NpgsqlOutboxWriterTests.Serializer).For(message.GetType());
                if (i != 1) expected.Add($"{id} {MessageTypeHelper.GetIdFromType(message.GetType())} {Convert.ToHexStringLower(serializer.Serialize(message, message.GetType()).Content)} {(short)serializer.Format}");
            }
            batch.RemoveAt(1);
            await batch.SendAsync(source, default);
            batch.Clear();

            await using var check = source.CreateCommand($"SELECT id || ' ' || type_id || ' ' || encode(content, 'hex') || ' ' || content_format FROM {TestLayout.Tables.FirstInsert} WHERE id = ANY($1)");
            check.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. published] });
            var actual = new List<string>();
            await using var reader = await check.ExecuteReaderAsync();
            while (await reader.ReadAsync()) actual.Add(reader.GetString(0));
            Assert.Equal(expected.Order(), actual.Order());
        }
    }

    // Npgsql refuses the parameter after it has measured the marker ids. The next group has another size.
    [Theory]
    [InlineData(0, 1, 3)]
    [InlineData(0, 2, 1)]
    [InlineData(20, 1, 3)]
    [InlineData(20, 2, 1)]
    public async Task GroupAfterAParameterThatCannotBeSent_StoresEachOfItsMarkersAndEvents(int maxAutoPrepare, int refused, int next)
    {
        await using var source = Source(maxAutoPrepare);
        using var batch = Batch();
        foreach (var id in NewIds(refused)) Record(batch, id);
        batch.Execute(new NpgsqlBatchCommand("SELECT $1") { Parameters = { new NpgsqlParameter() } });
        batch.Keep(OutboxMessageIds.New());
        await Assert.ThrowsAsync<InvalidOperationException>(() => batch.SendAsync(source, default).AsTask());
        batch.Clear();

        // Several groups, because a connection that was left half prepared fails at every one.
        for (var round = 0; round < 3; round++)
        {
            var ids = NewIds(next);
            var events = ids.Select(id => Record(batch, id)).ToArray();
            await batch.SendAsync(source, default);
            Assert.Equal((next, next, next), await StoredAsync(ids, events));
            batch.Clear();
        }
    }

    // The server does not end the connection, so the pool must not give it to the next group.
    [Fact]
    public async Task HalfPreparedConnection_ThatTheServerDoesNotEnd_LeavesThePool()
    {
        await ExecuteAsync("""
            CREATE SCHEMA IF NOT EXISTS recorded_shadow;
            CREATE OR REPLACE FUNCTION recorded_shadow.pg_terminate_backend(int) RETURNS boolean LANGUAGE sql AS 'SELECT false'
            """);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString
            + ";Include Failed Batched Command=true;Max Auto Prepare=20;Auto Prepare Min Usages=1;Search Path=recorded_shadow,pg_catalog,public");
        var before = await BackendAsync(source);
        using var batch = Batch();
        batch.Execute(new NpgsqlBatchCommand("SELECT $1") { Parameters = { new NpgsqlParameter() } });
        batch.Keep(OutboxMessageIds.New());
        await Assert.ThrowsAsync<InvalidOperationException>(() => batch.SendAsync(source, default).AsTask());

        Assert.NotEqual(before, await BackendAsync(source));
        for (var round = 0; round < 3; round++)
        {
            var ids = NewIds(3);
            var events = ids.Select(id => Record(batch, id)).ToArray();
            await batch.SendAsync(source, default);
            Assert.Equal((3, 3, 3), await StoredAsync(ids, events));
            batch.Clear();
        }
    }

    private static async Task<int> BackendAsync(NpgsqlDataSource source)
    {
        await using var command = source.CreateCommand("SELECT pg_backend_pid()");
        return (int)(await command.ExecuteScalarAsync())!;
    }

    // Statement names belong to a connection. A command that waited out a group on a new one must not bring its old name along.
    [Fact]
    public async Task CommandThatWaitedOutAGroup_DoesNotRunAStatementOfAnotherConnection()
    {
        await using var source = Source(maxAutoPrepare: 20, minUsages: 2);
        await using var elsewhere = Source(maxAutoPrepare: 20, minUsages: 2);
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS recorded_elsewhere (id uuid, number int)");
        await using (var warm = await elsewhere.OpenConnectionAsync())
            for (var i = 0; i < 8; i++)
                await using (var command = new NpgsqlCommand($"INSERT INTO recorded_elsewhere VALUES (NULL, {i / 2})", warm))
                    await command.ExecuteNonQueryAsync();
        using var batch = Batch();
        for (var i = 0; i < 3; i++)
        {
            Record(batch, OutboxMessageIds.New());
            await batch.SendAsync(source, default);
            batch.Clear();
        }
        // Rows of different formats use another insert, so the plain one waits.
        batch.Publish(new SelectorEvent(OutboxMessageIds.New(), 1));
        Record(batch, OutboxMessageIds.New());
        await batch.SendAsync(elsewhere, default);
        batch.Clear();

        var last = OutboxMessageIds.New();
        var published = Record(batch, last);
        await batch.SendAsync(elsewhere, default);
        Assert.Equal((1, 1, 1), await StoredAsync([last], [published]));
    }

    // The batch could not commit by itself there: the caller's rollback would undo what was acknowledged.
    [Fact]
    public async Task TransactionScope_IsRefused_AndTheRecordingStays()
    {
        await using var source = Source();
        using var batch = Batch();
        var id = OutboxMessageIds.New();
        var published = Record(batch, id);
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            await Assert.ThrowsAsync<InvalidOperationException>(() => batch.SendAsync(source, default).AsTask());

        await batch.SendAsync(source, default);
        Assert.Equal((1, 1, 1), await StoredAsync([id], [published]));
    }

    [Theory]
    [InlineData("COMMIT")]
    [InlineData(" rollback")]
    [InlineData("BEGIN")]
    [InlineData("SET lock_timeout = 1")]
    [InlineData("-- a comment\nCOMMIT")]
    [InlineData("SELECTED")]
    [InlineData("")]
    public void StatementThatCanEndTheTransaction_IsRefused(string sql)
    {
        using var batch = Batch();
        Assert.Throws<ArgumentException>(() => batch.Execute(new NpgsqlBatchCommand(sql)));
    }

    [Fact]
    public async Task SecondStatementInOneCommand_KeepsNothing()
    {
        await using var source = Source();
        foreach (var positional in new[] { false, true })
        {
            using var batch = Batch();
            var id = OutboxMessageIds.New();
            batch.Execute(Effect(id, 1));
            batch.Execute(positional ? Command("INSERT INTO recorded_effects VALUES ($1, 1); COMMIT", id)
                : new NpgsqlBatchCommand("INSERT INTO recorded_effects VALUES (gen_random_uuid(), 1); COMMIT"));
            batch.Keep(id);
            await Assert.ThrowsAnyAsync<Exception>(() => batch.SendAsync(source, default).AsTask());
            Assert.Equal((0, 0, 0), await StoredAsync([id], []));
        }
    }

    [Fact]
    public void CommandThatWouldBreakTheGroup_AndRepeatedMessages_AreRefused()
    {
        using var batch = Batch();
        var id = OutboxMessageIds.New();
        var command = Effect(id, 1);
        batch.Execute(command);
        // One object for two messages could not name the one that failed.
        Assert.Throws<ArgumentException>(() => batch.Execute(command));
        var barrier = Effect(id, 1);
        barrier.AppendErrorBarrier = true;
        Assert.Throws<ArgumentException>(() => batch.Execute(barrier));
        // Npgsql would send CALL merge.close_day(), and a procedure can commit. The text alone reads as a MERGE.
        Assert.Throws<ArgumentException>(() => batch.Execute(new NpgsqlBatchCommand("merge.close_day") { CommandType = System.Data.CommandType.StoredProcedure }));

        batch.Keep(id);
        Assert.Throws<ArgumentException>(() => batch.Keep(id));
        Assert.Throws<ArgumentException>(() => batch.Keep(Guid.Empty));
        Assert.Equal(1, batch.Count);
    }

    // The error belongs to the first message, but it comes after the statement of the second one.
    [Fact]
    public async Task CommitThatFails_WithoutEvents_BlamesNoMessage()
    {
        await using var source = Source();
        using var batch = Batch();
        var ids = NewIds(2);
        batch.Execute(Command("INSERT INTO recorded_deferred VALUES ($1), ($1)", ids[0]));
        batch.Keep(ids[0]);
        batch.Execute(Effect(ids[1], 1));
        batch.Keep(ids[1]);

        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(source, default).AsTask());

        Assert.Equal(-1, batch.OwnerOf(error));
        Assert.Equal((0, 0, 0), await StoredAsync(ids, []));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarkerInAnOpenTransaction_MakesTheBatchWait_ForItsOutcome(bool commits)
    {
        await using var source = Source();
        await using var holder = await source.OpenConnectionAsync();
        await using var held = await holder.BeginTransactionAsync();
        var id = OutboxMessageIds.New();
        Assert.True(await NpgsqlInbox.TryClaimAsync(holder, held, id, ConsumerId, TestSchema.Current));
        using var batch = Batch();
        var published = Record(batch, id);

        var sending = batch.SendAsync(source, default).AsTask();
        while (await ScalarAsync("SELECT count(*) FROM pg_locks WHERE NOT granted") == 0)
            Assert.False(sending.IsCompleted);
        if (commits) await held.CommitAsync();
        else await held.RollbackAsync();

        if (commits) Assert.True(batch.IsMarkerConflict(await Assert.ThrowsAsync<PostgresException>(() => sending)));
        else await sending;
        Assert.Equal(commits ? (1, 0, 0) : (1, 1, 1), await StoredAsync([id], [published]));
    }

    // Duplicates between hosts: every delivery of the same messages at the same time, in another order.
    [Fact]
    public async Task SameMessagesOnManyConnections_HaveOneEffectEach_WithoutADeadlock()
    {
        await using var source = Source(maxAutoPrepare: 20);
        var ids = NewIds(64);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            using var batch = Batch();
            var order = ids.ToArray();
            new Random(worker).Shuffle(order);
            foreach (var group in order.Chunk(16))
            {
                foreach (var id in group) Record(batch, id);
                while (batch.Count > 0)
                {
                    try { await batch.SendAsync(source, default); break; }
                    catch (PostgresException e) when (batch.IsMarkerConflict(e)) { await batch.RemoveStoredAsync(source, [], default); }
                }
                batch.Clear();
            }
        })));

        Assert.Equal((64, 64, 0), await StoredAsync(ids, []));
        Assert.Equal(64, await ScalarAsync("SELECT count(DISTINCT message_id) FROM recorded_effects WHERE message_id = ANY($1)", ids));
    }

    [Fact]
    public async Task EmptyBatch_SendsNothing_AndARefusedEventLeavesTheRecordingUsable()
    {
        await using var source = Source();
        using var batch = Batch();
        Assert.Equal(0, await NpgsqlOutboxWriterTests.CountCommandsAsync(() => batch.SendAsync(source, default).AsTask()));

        // An id from the year 2100 would be dispatched last, for ever.
        Assert.ThrowsAny<ArgumentException>(() => batch.Publish(new RecordedEvent(1), Guid.CreateVersion7(new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero))));
        Assert.Throws<InvalidOperationException>(() => batch.Publish("not registered"));
        var id = OutboxMessageIds.New();
        var published = Record(batch, id);
        await batch.SendAsync(source, default);
        Assert.Equal((1, 1, 1), await StoredAsync([id], [published]));
    }

    public static TheoryData<Exception?, bool> Failures => new()
    {
        { new NpgsqlException("connect", new SocketException()), true },
        { new NpgsqlException("read", new IOException()), true },
        { new InvalidOperationException("wrapped", new NpgsqlException("read", new IOException())), true },
        // Several hosts: Npgsql reports the error of each.
        { new NpgsqlException("hosts", new AggregateException(new NpgsqlException("one", new TimeoutException()), new NpgsqlException("two", new SocketException()))), true },
        { new NpgsqlException("hosts", new AggregateException(new NpgsqlException("one", new TimeoutException()))), false },
        { Postgres("57P01"), true }, { Postgres("57P02"), true }, { Postgres("57P03"), true },
        // These do not end when the server is back.
        { new NpgsqlException("timeout", new TimeoutException()), false },
        { Postgres(PostgresErrorCodes.DeadlockDetected), false }, { Postgres(PostgresErrorCodes.QueryCanceled), false },
        { new IOException(), false }, { null, false },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void DatabaseIsAway_OnlyForALostConnectionOrARestart(Exception? exception, bool away) =>
        Assert.Equal(away, NpgsqlOutage.IsDatabaseAway(exception));

    // Npgsql remembers for 10 seconds that a host is away, and then names no cause.
    [Fact]
    public async Task EveryHostRememberedAsAway_ReadsAsAway()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1:1,127.0.0.1:2;Username=nobody;Password=none");
        await Assert.ThrowsAsync<NpgsqlException>(() => source.OpenConnectionAsync().AsTask());

        var second = await Assert.ThrowsAsync<NpgsqlException>(() => source.OpenConnectionAsync().AsTask());

        Assert.Null(second.InnerException); // else this test shows nothing
        Assert.True(NpgsqlOutage.IsDatabaseAway(second));
        Assert.True(NpgsqlOutage.IsDatabaseAway(new InvalidOperationException("EF Core", second)));
    }

    private static PostgresException Postgres(string state) => new("failed", "FATAL", "FATAL", state);

    private NpgsqlRecordedBatch Batch(int consumerId = ConsumerId) => new(
        new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, _notifier, TestLayout.Current, schema: TestSchema.Current),
        consumerId);

    /// <summary>What a handler does: <paramref name="effects"/> rows and one event.</summary>
    private static Guid Record(NpgsqlRecordedBatch batch, Guid messageId, int number = 0, int effects = 1)
    {
        for (var i = 0; i < effects; i++) batch.Execute(Effect(messageId, number));
        var published = batch.Publish(new RecordedEvent(number));
        batch.Keep(messageId);
        return published;
    }

    private static NpgsqlBatchCommand Effect(Guid messageId, int number)
    {
        var command = Command("INSERT INTO recorded_effects VALUES ($1, $2)", messageId);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = number });
        return command;
    }

    private static NpgsqlBatchCommand Command(string sql, Guid id) => new(sql) { Parameters = { new NpgsqlParameter<Guid> { TypedValue = id } } };

    private static Guid[] NewIds(int count) => [.. Enumerable.Range(0, count).Select(static _ => OutboxMessageIds.New()).Order()];

    private NpgsqlDataSource Source(int maxAutoPrepare = 0, int minUsages = 1) => NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
        {
            IncludeFailedBatchedCommand = true, MaxAutoPrepare = maxAutoPrepare, AutoPrepareMinUsages = minUsages,
        }.ConnectionString);

    private async Task<(long Markers, long Effects, long Events)> StoredAsync(IEnumerable<Guid> messages, IEnumerable<Guid> events)
    {
        var ids = messages.ToArray();
        return (await ScalarAsync(TestSchema.In($"SELECT count(*) FROM outbox.inbox_messages WHERE consumer_id = {ConsumerId} AND message_id = ANY($1)"), ids),
            await ScalarAsync("SELECT count(*) FROM recorded_effects WHERE message_id = ANY($1)", ids),
            await ScalarAsync($"SELECT count(*) FROM {TestLayout.Tables.State} WHERE id = ANY($1)", events.ToArray()));
    }

    private async Task<long> ScalarAsync(string sql, Guid[]? ids = null)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        if (ids is not null) command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
