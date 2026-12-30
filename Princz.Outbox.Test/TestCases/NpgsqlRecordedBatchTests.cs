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

        await using var connection = await source.OpenConnectionAsync();
        Assert.Equal(1, await NpgsqlOutboxWriterTests.CountCommandsAsync(() => batch.SendAsync(connection, default).AsTask()));

        Assert.Equal((4, 3, 4), await StoredAsync(ids, events));
        Assert.Equal(1, _notifier.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task FailedStatement_NamesItsMessage_AndTheRestIsSentAgain_OnAnyConnection(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        using var batch = Batch();
        // Several rounds on two connections: a kept command moves between them, also after a failure.
        for (var round = 0; round < 6; round++)
        {
            await using var first = await source.OpenConnectionAsync();
            await using var second = await source.OpenConnectionAsync();
            var connection = round % 2 == 0 ? first : second;
            var ids = NewIds(4);
            var events = new List<Guid>();
            for (var i = 0; i < ids.Length; i++) events.Add(Record(batch, ids[i], number: i == 2 ? -1 : i, effects: i));

            var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(connection, default).AsTask());
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.False(batch.IsMarkerConflict(error));
            Assert.Equal(2, batch.OwnerOf(error));
            Assert.Equal((0, 0, 0), await StoredAsync(ids, events));

            Assert.Equal(ids[2], batch.RemoveAt(2));
            await batch.SendAsync(connection, default);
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
        await using var connection = await source.OpenConnectionAsync();
        using var batch = Batch();
        var ids = NewIds(4);
        Record(batch, ids[3]);
        Record(batch, ids[1]);
        await batch.SendAsync(connection, default);
        batch.Clear();

        var events = ids.Select(id => Record(batch, id)).ToArray();
        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(connection, default).AsTask());
        Assert.True(batch.IsMarkerConflict(error));
        Assert.Equal(-1, batch.OwnerOf(error));
        Assert.Equal((2, 2, 0), await StoredAsync(ids, events));

        var stored = new List<Guid>();
        await batch.RemoveStoredAsync(connection, stored, default);
        Assert.Equal(new[] { ids[1], ids[3] }, stored.Order());
        Assert.Equal(2, batch.Count);
        await batch.SendAsync(connection, default);

        Assert.Equal((4, 4, 2), await StoredAsync(ids, events));
        Assert.Equal((2, 2, 0), await StoredAsync([ids[1], ids[3]], [events[1], events[3]]));
    }

    // The same key for another consumer is another marker, and a handler's own unique violation is not a marker conflict.
    [Fact]
    public async Task UniqueViolationOfAHandler_IsNotAMarkerConflict_AndAnotherConsumerHasItsOwnMarkers()
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS recorded_unique (id uuid PRIMARY KEY)");
        using var batch = Batch();
        using var other = Batch(ConsumerId + 1);
        var id = OutboxMessageIds.New();
        Record(batch, id);
        await batch.SendAsync(connection, default);
        batch.Clear();
        Record(other, id);
        await other.SendAsync(connection, default);

        batch.Execute(Command("INSERT INTO recorded_unique VALUES ($1), ($1)", id));
        batch.Keep(OutboxMessageIds.New());
        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(connection, default).AsTask());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.False(batch.IsMarkerConflict(error));
        Assert.Equal(0, batch.OwnerOf(error));
    }

    // A handler that threw after it had recorded something: only its own recording is forgotten.
    [Fact]
    public async Task Forget_DropsWhatWasRecordedSinceTheLastMessage()
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        using var batch = Batch();
        var ids = NewIds(2);
        var kept = Record(batch, ids[0]);
        batch.Execute(Effect(ids[1], 1));
        var forgotten = batch.Publish(new RecordedEvent(1));
        batch.Forget();
        var last = Record(batch, ids[1]);
        // Never kept, so it is not sent either.
        batch.Execute(Effect(ids[1], 2));
        await batch.SendAsync(connection, default);

        Assert.Equal((2, 2, 2), await StoredAsync(ids, [kept, last]));
        Assert.Equal((0, 0, 0), await StoredAsync([], [forgotten]));
    }

    // The error comes with the answer to the commit, after every statement has succeeded.
    [Fact]
    public async Task CommitThatFails_Throws_KeepsNothing_AndWakesNobody()
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        using var batch = Batch();
        var id = OutboxMessageIds.New();
        var published = Record(batch, id);
        batch.Execute(Command("INSERT INTO recorded_deferred VALUES ($1), ($1)", id));
        batch.Keep(OutboxMessageIds.New());

        var error = await Assert.ThrowsAsync<PostgresException>(() => batch.SendAsync(connection, default).AsTask());

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.False(batch.IsMarkerConflict(error));
        Assert.Equal((0, 0, 0), await StoredAsync([id], [published]));
        Assert.Equal(0, _notifier.Calls);
    }

    // Disposing a reader would swallow this timeout, and the delivery would be acknowledged with nothing stored.
    [Fact]
    public async Task TimeoutAfterAStatementWithRows_Throws_AndKeepsNothing()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Include Failed Batched Command=true;Command Timeout=1");
        await using var connection = await source.OpenConnectionAsync();
        using var batch = Batch();
        var id = OutboxMessageIds.New();
        batch.Execute(Command("INSERT INTO recorded_effects VALUES ($1, 1) RETURNING number", id));
        batch.Execute(new NpgsqlBatchCommand("SELECT pg_sleep(10)"));
        var published = Record(batch, id);

        await Assert.ThrowsAnyAsync<NpgsqlException>(() => batch.SendAsync(connection, default).AsTask());

        Assert.Equal((0, 0, 0), await StoredAsync([id], [published]));
        Assert.Equal(0, _notifier.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarkerInAnOpenTransaction_MakesTheBatchWait_ForItsOutcome(bool commits)
    {
        await using var source = Source();
        await using var connection = await source.OpenConnectionAsync();
        await using var holder = await source.OpenConnectionAsync();
        await using var held = await holder.BeginTransactionAsync();
        var id = OutboxMessageIds.New();
        Assert.True(await NpgsqlInbox.TryClaimAsync(holder, held, id, ConsumerId, TestSchema.Current));
        using var batch = Batch();
        var published = Record(batch, id);

        var sending = batch.SendAsync(connection, default).AsTask();
        while (await ScalarAsync($"SELECT count(*) FROM pg_locks WHERE pid = {connection.ProcessID} AND NOT granted") == 0)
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
                await using var connection = await source.OpenConnectionAsync();
                while (batch.Count > 0)
                {
                    try { await batch.SendAsync(connection, default); break; }
                    catch (PostgresException e) when (batch.IsMarkerConflict(e)) { await batch.RemoveStoredAsync(connection, [], default); }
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
        await using var connection = await source.OpenConnectionAsync();
        using var batch = Batch();
        Assert.Equal(0, await NpgsqlOutboxWriterTests.CountCommandsAsync(() => batch.SendAsync(connection, default).AsTask()));

        // An id from the year 2100 would be dispatched last, for ever.
        Assert.ThrowsAny<ArgumentException>(() => batch.Publish(new RecordedEvent(1), Guid.CreateVersion7(new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero))));
        Assert.Throws<InvalidOperationException>(() => batch.Publish("not registered"));
        var id = OutboxMessageIds.New();
        var published = Record(batch, id);
        await batch.SendAsync(connection, default);
        Assert.Equal((1, 1, 1), await StoredAsync([id], [published]));
    }

    public static TheoryData<Exception?, bool> Failures => new()
    {
        { new NpgsqlException("connect", new SocketException()), true },
        { new NpgsqlException("read", new IOException()), true },
        { new InvalidOperationException("wrapped", new NpgsqlException("read", new IOException())), true },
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

    private NpgsqlDataSource Source(int maxAutoPrepare = 0) => NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
        {
            IncludeFailedBatchedCommand = true, MaxAutoPrepare = maxAutoPrepare, AutoPrepareMinUsages = 1,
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
