using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="NpgsqlOutboxWriter"/> in the session of the Npgsql inbox repository: the events commit with the delivery's
/// marker, and the session wakes the dispatcher once, after its commit has succeeded. Runs through
/// <see cref="InboxProcessor"/> for one delivery and for a group, on the layout OUTBOX_TEST_LAYOUT selects.
/// </summary>
public sealed class NpgsqlOutboxWriterInboxTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    private const int ConsumerId = 7_802;

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(9871, typeof(WriterEvent));
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        // A deferred foreign key fails at COMMIT, so a commit can fail after the handler has returned.
        await using var create = source.CreateCommand("""
            CREATE TABLE IF NOT EXISTS writer_orders (id uuid PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS writer_order_lines (id uuid PRIMARY KEY,
                order_id uuid NOT NULL REFERENCES writer_orders (id) DEFERRABLE INITIALLY DEFERRED)
            """);
        await create.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Two inserts in one session wake once, and only when the rows are visible to another connection.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EventsCommitWithTheMarker_AndTheDispatcherIsWokenOnce_AfterTheCommit(bool group)
    {
        var (order, first, second) = (Guid.CreateVersion7(), Event(), Event());
        var notifier = new VisibilityNotifier(TestDbContextFactory.ConnectionString, first.OutboxMessageId, second.OutboxMessageId);
        var writer = Writer(notifier);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var ids = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };

        await ProcessAsync(new NpgsqlInboxRepository(source, schema: TestSchema.Current), group, ids, async (session, ct) =>
        {
            await InsertOrderAsync(session, order);
            await writer.InsertAsync(session, [first], ct);
            Assert.Equal(0, notifier.Calls);
            await writer.InsertAsync(session, [second], ct);
        });

        Assert.Equal(1, notifier.Calls);
        Assert.Equal(2L, notifier.VisibleAtSignal);
        Assert.Equal(group ? 2 : 1, await CountMarkersAsync(ids));
        Assert.True(await OrderExistsAsync(order));
    }

    public static TheoryData<bool, string> Failures => new()
    {
        { false, "handler throws" }, { true, "handler throws" }, { false, "commit fails" }, { true, "commit fails" },
        { false, "handler swallows an SQL error" }, { true, "handler swallows an SQL error" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task HandlerThrowsOrCommitFails_StoresNothing_AndWakesNothing(bool group, string failure)
    {
        var message = Event();
        var notifier = new VisibilityNotifier(TestDbContextFactory.ConnectionString, message.OutboxMessageId);
        var writer = Writer(notifier);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var ids = new[] { Guid.CreateVersion7() };

        var process = () => ProcessAsync(new NpgsqlInboxRepository(source, schema: TestSchema.Current), group, ids, async (session, ct) =>
        {
            await writer.InsertAsync(session, [message], ct);
            if (failure == "handler throws") throw new InvalidOperationException("The handler failed.");
            await using var line = new NpgsqlCommand("INSERT INTO writer_order_lines (id, order_id) VALUES ($1, $1)",
                (NpgsqlConnection)session.Transaction.Connection!, (NpgsqlTransaction)session.Transaction)
                { Parameters = { new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7() } } };
            await line.ExecuteNonQueryAsync(ct);
            // The same key again: the statement fails, and the handler goes on as if nothing had happened.
            if (failure == "handler swallows an SQL error") await Assert.ThrowsAsync<PostgresException>(() => line.ExecuteNonQueryAsync(ct));
        });

        if (failure != "commit fails") await Assert.ThrowsAsync<InvalidOperationException>(process);
        else Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, (await Assert.ThrowsAsync<PostgresException>(process)).SqlState);
        Assert.Equal(0, notifier.Calls);
        Assert.Equal(0L, await CountEventsAsync(message.OutboxMessageId));
        Assert.Equal(0, await CountMarkersAsync(ids));
    }

    [Fact]
    public async Task SessionDisposedWithoutCommit_RollsBack_AndWakesNothing()
    {
        var message = Event();
        var notifier = new VisibilityNotifier(TestDbContextFactory.ConnectionString, message.OutboxMessageId);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var session = await new NpgsqlInboxRepository(source, schema: TestSchema.Current).BeginProcessingAsync(Guid.CreateVersion7(), ConsumerId))
            await Writer(notifier).InsertAsync(session!, [message]);

        Assert.Equal(0, notifier.Calls);
        Assert.Equal(0L, await CountEventsAsync(message.OutboxMessageId));
    }

    [Fact]
    public async Task NotifierThrows_TheDeliveryStillSucceeds()
    {
        var message = Event();
        var notifier = new VisibilityNotifier(TestDbContextFactory.ConnectionString, message.OutboxMessageId) { Throw = true };
        var writer = Writer(notifier);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var ids = new[] { Guid.CreateVersion7() };

        await ProcessAsync(new NpgsqlInboxRepository(source, schema: TestSchema.Current), false, ids, (session, ct) => writer.InsertAsync(session, [message], ct));

        Assert.Equal(1, notifier.Calls);
        Assert.Equal(1L, await CountEventsAsync(message.OutboxMessageId));
        Assert.Equal(1, await CountMarkersAsync(ids));
    }

    // An empty collection, and a batch with a business statement but no events, insert nothing to wake for.
    [Theory]
    [InlineData(false, "nothing")]
    [InlineData(false, "empty")]
    [InlineData(true, "empty")]
    [InlineData(false, "batch without events")]
    [InlineData(true, "batch without events")]
    public async Task SessionWithoutEvents_WakesNothing(bool group, string call)
    {
        var order = Guid.CreateVersion7();
        var notifier = new VisibilityNotifier(TestDbContextFactory.ConnectionString);
        var writer = Writer(notifier);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var ids = new[] { Guid.CreateVersion7() };

        await ProcessAsync(new NpgsqlInboxRepository(source, schema: TestSchema.Current), group, ids, async (session, ct) =>
        {
            if (call == "empty") await writer.InsertAsync(session, [], ct);
            if (call != "batch without events") return;
            await using var batch = new NpgsqlBatch { BatchCommands = { InsertOrder(order) } };
            await writer.InsertAsync(session, batch, [], ct);
            Assert.Equal(1, batch.BatchCommands[0].RecordsAffected);
        });

        Assert.Equal(0, notifier.Calls);
        Assert.Equal(1, await CountMarkersAsync(ids));
        Assert.Equal(call == "batch without events", await OrderExistsAsync(order));
    }

    // The handler of the guide writes the batch's commands alone: the writer takes the connection and the transaction from the
    // session.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchInTheSession_CommitsTheBusinessRowAndTheEventsWithTheMarker_AndWakesOnce(bool group)
    {
        var (order, message) = (Guid.CreateVersion7(), Event());
        var notifier = new VisibilityNotifier(TestDbContextFactory.ConnectionString, message.OutboxMessageId);
        var writer = Writer(notifier);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var ids = new[] { Guid.CreateVersion7() };

        await ProcessAsync(new NpgsqlInboxRepository(source, schema: TestSchema.Current), group, ids, async (session, ct) =>
        {
            var insert = InsertOrder(order);
            await using var batch = new NpgsqlBatch { BatchCommands = { insert } };
            await writer.InsertAsync(session, batch, [message], ct);
            Assert.Equal(1, insert.RecordsAffected);
            Assert.Equal<NpgsqlBatchCommand>([insert], batch.BatchCommands);
            Assert.Null(batch.Connection);
            Assert.Null(batch.Transaction);
        });

        Assert.Equal(1, notifier.Calls);
        Assert.Equal(1L, notifier.VisibleAtSignal);
        Assert.Equal(1, await CountMarkersAsync(ids));
        Assert.True(await OrderExistsAsync(order));
    }

    // A handler may keep one batch and change its values per delivery: the writer takes the session's connection and
    // transaction off the batch again, also after a refused call.
    [Fact]
    public async Task KeptBatch_RunsInEveryDelivery()
    {
        var orders = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        var writer = Writer();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var repository = new NpgsqlInboxRepository(source, schema: TestSchema.Current);
        var insert = InsertOrder(orders[0]);
        await using var batch = new NpgsqlBatch { BatchCommands = { insert } };

        foreach (var order in orders)
            await ProcessAsync(repository, false, [Guid.CreateVersion7()], async (session, ct) =>
            {
                await Assert.ThrowsAsync<ArgumentNullException>(() => writer.InsertAsync(session, batch, null!, ct).AsTask());
                Assert.Null(batch.Connection);
                insert.Parameters[0].Value = order;
                await writer.InsertAsync(session, batch, [Event()], ct);
                Assert.Equal(1, insert.RecordsAffected);
            });

        Assert.Null(batch.Connection);
        Assert.Null(batch.Transaction);
        Assert.True(await OrderExistsAsync(orders[0]));
        Assert.True(await OrderExistsAsync(orders[1]));
    }

    // Every event is serialized before the first await, so the caller may clear its list while the insert runs.
    [Fact]
    public async Task ListClearedWhileTheInsertRuns_IsCounted_AndWakesOnce()
    {
        var message = Event();
        var notifier = new VisibilityNotifier(TestDbContextFactory.ConnectionString, message.OutboxMessageId);
        var writer = Writer(notifier);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var enqueued = new OutboxContentColumnsTests.MeasuredCounter("outbox.messages_enqueued");

        await ProcessAsync(new NpgsqlInboxRepository(source, schema: TestSchema.Current), false, [Guid.CreateVersion7()], async (session, ct) =>
        {
            List<IOutboxEvent> pending = [message];
            var insert = writer.InsertAsync(session, pending, ct);
            pending.Clear();
            await insert;
        });

        Assert.Equal(1, enqueued.Total);
        Assert.Equal(1, notifier.Calls);
        Assert.Equal(1L, notifier.VisibleAtSignal);
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("transaction")]
    public async Task BatchOfAnotherConnectionOrTransaction_IsRefused_AndLeftAsItWas(string other)
    {
        var message = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var otherConnection = await source.OpenConnectionAsync();
        await using var otherTransaction = await otherConnection.BeginTransactionAsync();

        await using (var session = await new NpgsqlInboxRepository(source, schema: TestSchema.Current).BeginProcessingAsync(Guid.CreateVersion7(), ConsumerId))
        {
            var insert = InsertOrder(Guid.CreateVersion7());
            await using var batch = other == "connection"
                ? new NpgsqlBatch(otherConnection) { BatchCommands = { insert } }
                : new NpgsqlBatch { Transaction = otherTransaction, BatchCommands = { insert } };
            var error = await Assert.ThrowsAsync<ArgumentException>(() => Writer().InsertAsync(session!, batch, [message]).AsTask());
            Assert.Equal("batch", error.ParamName);
            Assert.Same(other == "connection" ? otherConnection : null, batch.Connection);
            Assert.Same(other == "connection" ? null : otherTransaction, batch.Transaction);
            Assert.Equal<NpgsqlBatchCommand>([insert], batch.BatchCommands);
            await session!.CommitAsync();
        }

        Assert.Equal(0L, await CountEventsAsync(message.OutboxMessageId));
    }

    [Theory]
    [InlineData("EF Core", false)]
    [InlineData("EF Core", true)]
    [InlineData("custom", false)]
    [InlineData("custom", true)]
    public async Task OtherSessions_AreRefused_WithWhatToDoInstead(string kind, bool batch)
    {
        var message = Event();
        await using var context = TestDbContextFactory.CreateDbContext();
        await using var repository = new EFCoreInboxRepository<FirstMicroserviceDbContext>(context, ownsContext: false);
        await using var session = kind == "EF Core"
            ? (await repository.BeginProcessingAsync(Guid.CreateVersion7(), ConsumerId))!
            : new CustomSession();
        await using var commands = new NpgsqlBatch();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => batch
            ? Writer().InsertAsync(session, commands, [message]).AsTask()
            : Writer().InsertAsync(session, [message]).AsTask());

        Assert.Equal("session", error.ParamName);
        Assert.Contains("context", error.Message);
        Assert.Contains(nameof(NpgsqlOutboxWriter.NotifyCommitted), error.Message);
        Assert.Null(commands.Connection);
    }

    // Npgsql starts one activity per command or batch it executes. The session sends its COMMIT as a command, behind a check of
    // the transaction (NpgsqlCheckedCommit), so each count includes it and equals the round trips after BEGIN, which Npgsql sends
    // with the claim. The first delivery prepares the statements on the only physical connection.
    [Fact]
    public async Task HandlerWithOneBusinessStatementAndEvents_TakesTheClaimAndOneBatch()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        var repository = new NpgsqlInboxRepository(source, schema: TestSchema.Current);
        var writer = Writer();

        Task Separate() => ProcessAsync(repository, false, [Guid.CreateVersion7()], async (session, ct) =>
        {
            var (connection, transaction) = ((NpgsqlConnection)session.Transaction.Connection!, (NpgsqlTransaction)session.Transaction);
            await using var insert = new NpgsqlCommand("INSERT INTO writer_orders (id) VALUES ($1)", connection, transaction)
                { Parameters = { new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7() } } };
            await insert.ExecuteNonQueryAsync(ct);
            await writer.InsertAsync(connection, transaction, [Event()], ct);
        });

        Task Batched() => ProcessAsync(repository, false, [Guid.CreateVersion7()], async (session, ct) =>
        {
            await using var batch = new NpgsqlBatch { BatchCommands = { InsertOrder(Guid.CreateVersion7()) } };
            await writer.InsertAsync(session, batch, [Event()], ct);
        });

        await Separate();
        await Batched();
        Assert.Equal(4, await NpgsqlOutboxWriterTests.CountCommandsAsync(Separate));
        Assert.Equal(3, await NpgsqlOutboxWriterTests.CountCommandsAsync(Batched));
    }

    private static Task ProcessAsync(IInboxRepository repository, bool group, Guid[] ids,
        Func<IInboxProcessingSession, CancellationToken, ValueTask> handler) =>
        (group
            ? InboxProcessor.ProcessBatchAsync(repository, ids, ConsumerId, static (h, session, ct) => h(session, ct), handler)
            : InboxProcessor.ProcessAsync(repository, ids[0], ConsumerId, static (h, session, ct) => h(session, ct), handler,
                NullLogger.Instance)).AsTask();

    private static NpgsqlOutboxWriter Writer(IOutboxNotifier? notifier = null) =>
        new(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, notifier, TestLayout.Current, schema: TestSchema.Current);

    private static WriterEvent Event() => new(OutboxMessageIds.New(), null, "inbox event");

    private static NpgsqlBatchCommand InsertOrder(Guid order) =>
        new("INSERT INTO writer_orders (id) VALUES ($1)") { Parameters = { new NpgsqlParameter<Guid> { TypedValue = order } } };

    private static async Task InsertOrderAsync(IInboxProcessingSession session, Guid order) =>
        await NpgsqlOutboxWriterTests.InsertOrderAsync((NpgsqlConnection)session.Transaction.Connection!,
            (NpgsqlTransaction)session.Transaction, order);

    private async Task<bool> OrderExistsAsync(Guid order)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var select = source.CreateCommand("SELECT count(*) FROM writer_orders WHERE id = $1");
        select.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = order });
        return (long)(await select.ExecuteScalarAsync())! == 1;
    }

    private async Task<long> CountEventsAsync(params Guid[] ids)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var count = source.CreateCommand(CountEventsSql);
        count.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private static string CountEventsSql => $"SELECT count(*) FROM {TestLayout.Tables.State} WHERE id = ANY($1)";

    private async Task<int> CountMarkersAsync(Guid[] ids)
    {
        await using var db = TestDbContextFactory.CreateDbContext();
        return await db.InboxMessages.CountAsync(x => ids.Contains(x.MessageId) && x.ConsumerId == ConsumerId);
    }

    /// <summary>Counts the wakes, and how many of the events another connection sees at the first one.</summary>
    private sealed class VisibilityNotifier(string connectionString, params Guid[] ids) : IOutboxNotifier
    {
        public bool Throw { get; init; }
        public int Calls { get; private set; }
        public long VisibleAtSignal { get; private set; } = -1;
        public ValueTask WaitAsync(CancellationToken ct) => throw new NotSupportedException();

        public void SignalNewMessages()
        {
            if (Calls++ == 0 && ids.Length > 0)
            {
                using var connection = new NpgsqlConnection(connectionString);
                connection.Open();
                using var count = new NpgsqlCommand(CountEventsSql, connection) { Parameters = { new NpgsqlParameter<Guid[]> { TypedValue = ids } } };
                VisibleAtSignal = (long)count.ExecuteScalar()!;
            }
            if (Throw) throw new InvalidOperationException("The notifier failed.");
        }
    }

    private sealed class CustomSession : IInboxProcessingSession
    {
        public System.Data.Common.DbTransaction Transaction => throw new NotSupportedException();
        public ValueTask CommitAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
