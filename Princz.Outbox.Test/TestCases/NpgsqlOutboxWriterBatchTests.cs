using System.Data;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using SelectorEvent = Princz.Outbox.Test.TestCases.OutboxWriterPerformanceContractTests.SelectorEvent;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="NpgsqlOutboxWriter"/> with the caller's <see cref="NpgsqlBatch"/>: the caller's commands and the event insert
/// go in one round trip, the caller reads the affected rows and commits. The batch has its own commands again after every
/// outcome. Runs on the layout OUTBOX_TEST_LAYOUT selects.
/// </summary>
public sealed class NpgsqlOutboxWriterBatchTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    /// <summary>Its serialization throws after the writer has serialized the events before it.</summary>
    public sealed record ThrowingEvent(Guid OutboxMessageId) : IOutboxEvent
    {
        public string Text => throw new InvalidOperationException("The event cannot be serialized.");
    }

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(9871, typeof(WriterEvent));
        MessageTypeHelper.Add(9601, typeof(SelectorEvent));
        MessageTypeHelper.Add(9872, typeof(ThrowingEvent));
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var create = source.CreateCommand("""
            CREATE TABLE IF NOT EXISTS writer_orders (id uuid PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS writer_accounts (id uuid PRIMARY KEY, balance int NOT NULL, version int NOT NULL)
            """);
        await create.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusinessRowAndEvents_CommitOrRollBackTogether(bool commit)
    {
        var account = await AccountAsync();
        var (first, second) = (Event(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var deposit = Deposit(account, version: 0);
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { deposit } };
            await Writer().InsertAsync(batch, [first, second]);
            Assert.Equal(1, deposit.RecordsAffected);
            AssertCommands(batch, deposit);
            if (commit) await transaction.CommitAsync();
            else await transaction.RollbackAsync();
        }

        Assert.Equal(commit ? (10, 1) : (0, 0), await AccountStateAsync(account));
        Assert.Equal(commit ? 2L : 0L, await CountEventsAsync(first.OutboxMessageId, second.OutboxMessageId));
    }

    // The optimistic update of the guide: a stale version matches no row, and the caller rolls back.
    [Fact]
    public async Task StaleVersion_AffectsNoRow_AndTheCallerRollsBack()
    {
        var account = await AccountAsync();
        var message = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var stale = Deposit(account, version: 5);
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { stale } };
            await Writer().InsertAsync(batch, [message]);
            Assert.Equal(0, stale.RecordsAffected);
            await transaction.RollbackAsync();
        }

        Assert.Equal((0, 0), await AccountStateAsync(account));
        Assert.Equal(0L, await CountEventsAsync(message.OutboxMessageId));
    }

    public static TheoryData<string> Outcomes =>
        ["success", "business statement fails", "insert fails", "serialization fails", "canceled before", "canceled while running"];

    // After each outcome the transaction is rolled back, and the same batch runs again in a new one.
    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task EveryOutcome_LeavesTheBatchWithItsOwnCommands_AndTheBatchCanRunAgain(string outcome)
    {
        var account = await AccountAsync();
        var (existingOrder, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (duplicate, again) = (Event(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await NpgsqlOutboxWriterTests.InsertOrderAsync(connection, transaction, existingOrder);
            await writer.InsertAsync(connection, transaction, [duplicate]);
            await transaction.CommitAsync();
        }
        // Holds an uncommitted event with a new id: an insert of the same id waits for it until the token cancels.
        await using var holder = await source.OpenConnectionAsync();
        await using var held = await holder.BeginTransactionAsync();
        var contended = Event();
        await writer.InsertAsync(holder, held, [contended]);

        await using (var connection = await source.OpenConnectionAsync())
        {
            var deposit = Deposit(account, version: 0);
            var insertOrder = InsertOrder(outcome == "business statement fails" ? existingOrder : order);
            await using var batch = new NpgsqlBatch(connection, await connection.BeginTransactionAsync()) { BatchCommands = { deposit, insertOrder } };
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            Func<Task> call = outcome switch
            {
                "success" => () => writer.InsertAsync(batch, [Event()]).AsTask(),
                "business statement fails" => () => writer.InsertAsync(batch, [Event()]).AsTask(),
                "insert fails" => () => writer.InsertAsync(batch, [Event(), duplicate]).AsTask(),
                "serialization fails" => () => writer.InsertAsync(batch, [Event(), new ThrowingEvent(OutboxMessageIds.New())]).AsTask(),
                "canceled before" => () => writer.InsertAsync(batch, [Event()], new CancellationToken(canceled: true)).AsTask(),
                _ => () => writer.InsertAsync(batch, [contended], cancel.Token).AsTask(),
            };
            switch (outcome)
            {
                case "success": await call(); break;
                case "business statement fails" or "insert fails":
                    Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(call)).SqlState);
                    break;
                case "serialization fails": await Assert.ThrowsAsync<InvalidOperationException>(call); break;
                default: await Assert.ThrowsAnyAsync<OperationCanceledException>(call); break;
            }
            AssertCommands(batch, deposit, insertOrder);
            Assert.Same(connection, batch.Connection);
            await batch.Transaction!.RollbackAsync();

            batch.Transaction = await connection.BeginTransactionAsync();
            insertOrder.Parameters[0].Value = order;
            await writer.InsertAsync(batch, [again]);
            Assert.Equal(1, deposit.RecordsAffected);
            Assert.Equal(1, insertOrder.RecordsAffected);
            AssertCommands(batch, deposit, insertOrder);
            await batch.Transaction.CommitAsync();
        }
        await held.RollbackAsync();

        Assert.Equal((10, 1), await AccountStateAsync(account));
        Assert.True(await OrderExistsAsync(order));
        Assert.Equal(1L, await CountEventsAsync(again.OutboxMessageId));
        Assert.Equal(0L, await CountEventsAsync(contended.OutboxMessageId));
    }

    /// <summary>
    /// A caller may keep its batch, as in a retry loop. Prepared on one physical connection, a command keeps that
    /// connection's statement name, which names another statement on the next connection (here the bonus).
    /// </summary>
    [Fact]
    public async Task ReusedBatch_OnAnotherConnection_RunsItsOwnStatement()
    {
        var (account, other) = (await AccountAsync(), await AccountAsync());
        var ids = new[] { Event(), Event(), Event() };
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=2");
        var writer = Writer();
        await using var deposit = new NpgsqlBatch { BatchCommands = { Add(account, "UPDATE writer_accounts SET balance = balance + 1 WHERE id = $1") } };
        await using var bonus = new NpgsqlBatch { BatchCommands = { Add(other, "UPDATE writer_accounts SET balance = balance + 100 WHERE id = $1") } };

        // Two connections open at once are the two physical connections. Each prepares its batch first, as statement _p1.
        int second;
        await using (var a = await source.OpenConnectionAsync())
        await using (var b = await source.OpenConnectionAsync())
        {
            Assert.NotEqual(a.ProcessID, b.ProcessID);
            second = b.ProcessID;
            await RunAsync(writer, bonus, b, ids[0]);
            await RunAsync(writer, deposit, a, ids[1]);
        }

        // The deposit again, on the second connection.
        await using (var c = await source.OpenConnectionAsync())
        await using (var d = await source.OpenConnectionAsync())
            await RunAsync(writer, deposit, c.ProcessID == second ? c : d, ids[2]);

        Assert.Equal((2, 0), await AccountStateAsync(account));
        Assert.Equal((100, 0), await AccountStateAsync(other));
        Assert.Equal(3L, await CountEventsAsync([.. ids.Select(e => e.OutboxMessageId)]));
    }

    [Theory]
    [InlineData("commands without events")]
    [InlineData("events without commands")]
    [InlineData("no commands and no events")]
    public async Task CommandsOrEventsAlone(string call)
    {
        var order = Guid.CreateVersion7();
        var message = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var insert = InsertOrder(order);
            await using var batch = new NpgsqlBatch(connection, transaction);
            if (call == "commands without events") batch.BatchCommands.Add(insert);
            IOutboxEvent[] messages = call == "events without commands" ? [message] : [];
            var commands = await NpgsqlOutboxWriterTests.CountCommandsAsync(() => Writer().InsertAsync(batch, messages).AsTask());
            Assert.Equal(call == "no commands and no events" ? 0 : 1, commands);
            if (call == "commands without events")
            {
                Assert.Equal(1, insert.RecordsAffected);
                AssertCommands(batch, insert);
            }
            else
            {
                AssertCommands(batch);
            }
            await transaction.CommitAsync();
        }

        Assert.Equal(call == "commands without events", await OrderExistsAsync(order));
        Assert.Equal(call == "events without commands" ? 1L : 0L, await CountEventsAsync(message.OutboxMessageId));
    }

    [Fact]
    public async Task TwoSerializerFormats_AreStoredWithTheirFormats()
    {
        var account = await AccountAsync();
        var (json, messagePack) = (Event(), new SelectorEvent(OutboxMessageIds.New(), 7));
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { Deposit(account, version: 0) } };
            await Writer().InsertAsync(batch, [json, messagePack]);
            await transaction.CommitAsync();
        }

        Assert.Equal((10, 1), await AccountStateAsync(account));
        Assert.Equal((short)OutboxContentFormat.Json, await FormatAsync(json.OutboxMessageId));
        Assert.Equal((short)OutboxContentFormat.MessagePack, await FormatAsync(messagePack.OutboxMessageId));
    }

    public static TheoryData<string> Refused =>
    [
        "null batch", "no connection", "no transaction", "transaction of another connection", "null command", "null messages",
        "null element", "unregistered", "canceled",
    ];

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task RefusedCall_SendsNothing_LeavesTheBatch_AndTheTransactionStaysUsable(string call)
    {
        var (order, business) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var valid = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var otherConnection = await source.OpenConnectionAsync();
        await using var otherTransaction = await otherConnection.BeginTransactionAsync();

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await NpgsqlOutboxWriterTests.InsertOrderAsync(connection, transaction, order);
            var insert = InsertOrder(business);
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { insert } };
            NpgsqlBatchCommand[] expected = [insert];
            switch (call)
            {
                case "no connection": batch.Connection = null; break;
                case "no transaction": batch.Transaction = null; break;
                case "transaction of another connection": batch.Transaction = otherTransaction; break;
                case "null command": batch.BatchCommands.Add(null!); expected = [insert, null!]; break;
            }
            var writer = Writer();
            Func<Task> refused = call switch
            {
                "null batch" => () => writer.InsertAsync((NpgsqlBatch)null!, [valid]).AsTask(),
                "null messages" => () => writer.InsertAsync(batch, null!).AsTask(),
                "null element" => () => writer.InsertAsync(batch, [valid, null!]).AsTask(),
                "unregistered" => () => writer.InsertAsync(batch, [valid, new NpgsqlOutboxWriterTests.UnregisteredEvent(OutboxMessageIds.New())]).AsTask(),
                "canceled" => () => writer.InsertAsync(batch, [valid], new CancellationToken(canceled: true)).AsTask(),
                _ => () => writer.InsertAsync(batch, [valid]).AsTask(),
            };
            var commands = await NpgsqlOutboxWriterTests.CountCommandsAsync(async () =>
            {
                switch (call)
                {
                    case "null batch" or "null messages" or "null element": await Assert.ThrowsAsync<ArgumentNullException>(refused); break;
                    case "unregistered": await Assert.ThrowsAsync<InvalidOperationException>(refused); break;
                    case "canceled": await Assert.ThrowsAnyAsync<OperationCanceledException>(refused); break;
                    default: await Assert.ThrowsAsync<ArgumentException>(refused); break;
                }
            });
            Assert.Equal(0, commands);
            AssertCommands(batch, expected);
            await transaction.CommitAsync();
        }

        Assert.True(await OrderExistsAsync(order));
        Assert.False(await OrderExistsAsync(business));
        Assert.Equal(0L, await CountEventsAsync(valid.OutboxMessageId));
    }

    // A second call with the batch while the first one runs is refused before it touches the batch; the first one inserts
    // its own events only.
    [Fact]
    public async Task BatchThatAnotherCallIsRunning_IsRefused_AndTheFirstCallFinishes()
    {
        var account = await AccountAsync();
        var (first, second) = (Event(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();
        await using var holder = await source.OpenConnectionAsync();
        await using var held = await holder.BeginTransactionAsync();
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM writer_accounts WHERE id = $1 FOR UPDATE", holder, held)
            { Parameters = { new NpgsqlParameter<Guid> { TypedValue = account } } })
        {
            await lockRow.ExecuteNonQueryAsync();
        }

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var deposit = Deposit(account, version: 0);
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { deposit } };
            var running = writer.InsertAsync(batch, [first]).AsTask();
            while ((connection.FullState & ConnectionState.Executing) == 0)
            {
                Assert.False(running.IsCompleted);
                await Task.Delay(10);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.InsertAsync(batch, [second]).AsTask());
            await held.CommitAsync();
            await running;
            Assert.Equal(1, deposit.RecordsAffected);
            AssertCommands(batch, deposit);
            await transaction.CommitAsync();
        }

        Assert.Equal((10, 1), await AccountStateAsync(account));
        Assert.Equal(1L, await CountEventsAsync(first.OutboxMessageId));
        Assert.Equal(0L, await CountEventsAsync(second.OutboxMessageId));
    }

    // Npgsql starts one activity per command or batch it executes; COMMIT is not a command and is not counted, it is one more
    // round trip in both cases. The first round prepares the statements on the connection.
    [Fact]
    public async Task OneBusinessStatementAndEvents_TakeOneBatch()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();
        await using var connection = await source.OpenConnectionAsync();

        async Task Separate()
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await NpgsqlOutboxWriterTests.InsertOrderAsync(connection, transaction, Guid.CreateVersion7());
            await writer.InsertAsync(connection, transaction, [Event()]);
            await transaction.CommitAsync();
        }

        async Task Batched()
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { InsertOrder(Guid.CreateVersion7()) } };
            await writer.InsertAsync(batch, [Event()]);
            await transaction.CommitAsync();
        }

        await Separate();
        await Batched();
        Assert.Equal(2, await NpgsqlOutboxWriterTests.CountCommandsAsync(Separate));
        Assert.Equal(1, await NpgsqlOutboxWriterTests.CountCommandsAsync(Batched));
    }

    // Npgsql registers a command's statement on the connection before it checks the parameters of the next command, and a
    // statement registered without being sent would be missing on every later call there with the same text.
    [Fact]
    public async Task BadParameterInALaterCommand_OnANewConnection_LeavesTheConnectionUsable()
    {
        var (order, message) = (Guid.CreateVersion7(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        var writer = Writer();
        await using var connection = await source.OpenConnectionAsync();

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var noValue = new NpgsqlBatchCommand("SELECT $1") { Parameters = { new NpgsqlParameter() } };
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { InsertOrder(Guid.CreateVersion7()), noValue } };
            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.InsertAsync(batch, [Event()]).AsTask());
            await transaction.RollbackAsync();
        }
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { InsertOrder(order) } };
            await writer.InsertAsync(batch, [message]);
            await transaction.CommitAsync();
        }

        Assert.True(await OrderExistsAsync(order));
        Assert.Equal(1L, await CountEventsAsync(message.OutboxMessageId));
    }

    /// <summary>
    /// A caller may keep a command object and run it later in a batch of its own, without the writer. The writer leaves it
    /// unprepared, so it does not carry a statement name of the first connection to the next one (here the bonus).
    /// </summary>
    [Fact]
    public async Task KeptCommand_InTheCallersOwnBatchOnAnotherConnection_RunsItsOwnStatement()
    {
        var (account, other) = (await AccountAsync(), await AccountAsync());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=2");
        var writer = Writer();
        var deposit = Add(account, "UPDATE writer_accounts SET balance = balance + 1 WHERE id = $1");
        await using var depositBatch = new NpgsqlBatch { BatchCommands = { deposit } };
        await using var bonus = new NpgsqlBatch { BatchCommands = { Add(other, "UPDATE writer_accounts SET balance = balance + 100 WHERE id = $1") } };

        int second;
        await using (var a = await source.OpenConnectionAsync())
        await using (var b = await source.OpenConnectionAsync())
        {
            second = b.ProcessID;
            await RunAsync(writer, bonus, b, Event());
            await RunAsync(writer, depositBatch, a, Event());
        }

        await using (var c = await source.OpenConnectionAsync())
        await using (var d = await source.OpenConnectionAsync())
        {
            var target = c.ProcessID == second ? c : d;
            await using var transaction = await target.BeginTransactionAsync();
            await using var own = new NpgsqlBatch(target, transaction) { BatchCommands = { deposit } };
            await own.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal((2, 0), await AccountStateAsync(account));
        Assert.Equal((100, 0), await AccountStateAsync(other));
    }

    // Disposing a reader would not throw the insert's timeout after a command that returns rows; the caller would commit a
    // transaction that PostgreSQL has aborted.
    [Fact]
    public async Task InsertTimesOutAfterACommandWithRows_ThrowsAndStoresNothing()
    {
        var account = await AccountAsync();
        var (warm, blocked) = (Event(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Command Timeout=1");
        var writer = Writer();
        const string returning = "UPDATE writer_accounts SET balance = balance + 1 WHERE id = $1 RETURNING balance";
        // Prepares both statements on the only connection: preparing the insert would wait for the lock below by itself.
        await using (var connection = await source.OpenConnectionAsync())
        await using (var batch = new NpgsqlBatch { BatchCommands = { Add(account, returning) } })
            await RunAsync(writer, batch, connection, warm);

        await using (var locking = new NpgsqlConnection(TestDbContextFactory.ConnectionString))
        {
            await locking.OpenAsync();
            await using var held = await locking.BeginTransactionAsync();
            await using var share = new NpgsqlCommand($"LOCK TABLE {TestLayout.Tables.FirstInsert} IN SHARE MODE", locking, held);
            await share.ExecuteNonQueryAsync();
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { Add(account, returning) } };
            var error = await Assert.ThrowsAsync<NpgsqlException>(() => writer.InsertAsync(batch, [blocked]).AsTask());
            Assert.IsType<TimeoutException>(error.InnerException);
        }

        Assert.Equal((1, 0), await AccountStateAsync(account));
        Assert.Equal(1L, await CountEventsAsync(warm.OutboxMessageId, blocked.OutboxMessageId));
    }

    private static async Task RunAsync(NpgsqlOutboxWriter writer, NpgsqlBatch batch, NpgsqlConnection connection, WriterEvent message)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        (batch.Connection, batch.Transaction) = (connection, transaction);
        await writer.InsertAsync(batch, [message]);
        Assert.Equal(1, batch.BatchCommands[0].RecordsAffected);
        await transaction.CommitAsync();
    }

    private static void AssertCommands(NpgsqlBatch batch, params NpgsqlBatchCommand[] expected) =>
        Assert.Equal<NpgsqlBatchCommand>(expected, batch.BatchCommands);

    private static NpgsqlOutboxWriter Writer() => new(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, layout: TestLayout.Current, schema: TestSchema.Current);

    private static WriterEvent Event() => new(OutboxMessageIds.New(), null, "batch event");

    private static NpgsqlBatchCommand Deposit(Guid account, int version) =>
        new("UPDATE writer_accounts SET balance = balance + 10, version = version + 1 WHERE id = $1 AND version = $2")
        {
            Parameters = { new NpgsqlParameter<Guid> { TypedValue = account }, new NpgsqlParameter<int> { TypedValue = version } },
        };

    private static NpgsqlBatchCommand Add(Guid account, string sql) =>
        new(sql) { Parameters = { new NpgsqlParameter<Guid> { TypedValue = account } } };

    private static NpgsqlBatchCommand InsertOrder(Guid order) =>
        new("INSERT INTO writer_orders (id) VALUES ($1)") { Parameters = { new NpgsqlParameter<Guid> { TypedValue = order } } };

    private async Task<Guid> AccountAsync()
    {
        var id = Guid.CreateVersion7();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var insert = source.CreateCommand("INSERT INTO writer_accounts (id, balance, version) VALUES ($1, 0, 0)");
        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await insert.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<(int Balance, int Version)> AccountStateAsync(Guid account)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var select = source.CreateCommand("SELECT balance, version FROM writer_accounts WHERE id = $1");
        select.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = account });
        await using var reader = await select.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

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
        await using var count = source.CreateCommand($"SELECT count(*) FROM {TestLayout.Tables.State} WHERE id = ANY($1)");
        count.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private async Task<short> FormatAsync(Guid id)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var select = source.CreateCommand($"SELECT content_format FROM {TestLayout.Tables.FirstInsert} WHERE id = $1");
        select.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return (short)(await select.ExecuteScalarAsync())!;
    }
}
