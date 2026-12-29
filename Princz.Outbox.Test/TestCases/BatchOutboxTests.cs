using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using CountingNotifier = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.CountingNotifier;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

// outbox.For(batch) and outbox.For(session, batch): the caller's statements and the insert in one round trip, on a real server.
public sealed class BatchOutboxTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    private const int ConsumerId = 7_804;
    private const string TakeStock = "UPDATE batch_outbox_stock SET quantity = quantity - $1 WHERE id = $2 AND quantity >= $1";

    static BatchOutboxTests()
    {
        MessageTypeHelper.Add(9961, typeof(StockTaken));
        MessageTypeHelper.Add(9962, typeof(InvoiceIssued));
        MessageTypeHelper.Add(9871, typeof(WriterEvent));
    }

    public static TheoryData<OutboxStorageLayout> Layouts() => [OutboxStorageLayout.SingleTable, OutboxStorageLayout.Split];

    private string Cs(OutboxStorageLayout layout) => databases.Factory(layout).ConnectionString;

    private static IOutbox Outbox(OutboxStorageLayout layout, IOutboxNotifier? notifier) =>
        new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, notifier, layout, schema: TestSchema.Current));

    private async Task<long> CountAsync(OutboxStorageLayout layout, params Guid[] ids)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        return await db.OutboxMessages.LongCountAsync(m => ids.Contains(m.Id));
    }

    // A stock row of its own for each test, so that the tests can run in parallel.
    private static async Task<Guid> NewStockAsync(NpgsqlDataSource source, int quantity)
    {
        var id = Guid.CreateVersion7();
        await using (var create = source.CreateCommand("CREATE TABLE IF NOT EXISTS batch_outbox_stock (id uuid PRIMARY KEY, quantity int NOT NULL)"))
        {
            // Two tests that create the table at once: the second creation fails, and the table exists.
            try { await create.ExecuteNonQueryAsync(); }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.DuplicateTable) { }
        }
        await using var insert = source.CreateCommand("INSERT INTO batch_outbox_stock VALUES ($1, $2)");
        insert.Parameters.AddWithValue(id);
        insert.Parameters.AddWithValue(quantity);
        await insert.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<int> QuantityAsync(NpgsqlDataSource source, Guid stock)
    {
        await using var command = source.CreateCommand("SELECT quantity FROM batch_outbox_stock WHERE id = $1");
        command.Parameters.AddWithValue(stock);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static NpgsqlBatchCommand Take(Guid stock, int pieces) => new(TakeStock) { Parameters = { new() { Value = pieces }, new() { Value = stock } } };

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ExecuteAndInsertAsync_RunsTheStatementsThenTheInsert_NothingIsCommittedUntilCommitAsync(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var stock = await NewStockAsync(source, 10);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var take = Take(stock, 3);
        await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { take } };

        var first = await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(stock, 3));
        Assert.Equal(1, take.RecordsAffected);
        Assert.Single(batch.BatchCommands);
        var chosen = OutboxMessageIds.New();
        Assert.Equal(chosen, await outbox.For(batch).ExecuteAndInsertAsync(new InvoiceIssued("E-1"), chosen));
        var own = new WriterEvent(OutboxMessageIds.New(), null, "own id");
        var many = await outbox.For(batch).ExecuteAndInsertManyAsync([new StockTaken(stock, 3), own]);
        Assert.Equal(own.OutboxMessageId, many[1]);
        Assert.Empty(await outbox.For(batch).ExecuteAndInsertManyAsync([]));   // the statement still runs, and finds 1 < 3
        Assert.Equal(0, take.RecordsAffected);
        Assert.Equal(0, notifier.Calls);
        await outbox.CommitAsync(connection, transaction);

        Assert.Equal((4L, 1, 1), (await CountAsync(layout, [first, chosen, .. many]), notifier.Calls, await QuantityAsync(source, stock)));
    }

    // A statement that changed no row: the caller does not commit, and the event is rolled back with it.
    [Fact]
    public async Task ExecuteAndInsertAsync_RejectedStatement_RolledBack_StoresNothing()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        var outbox = Outbox(layout, null);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var stock = await NewStockAsync(source, 1);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var take = Take(stock, 5);
        await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { take } };

        var id = await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(stock, 5));
        Assert.Equal(0, take.RecordsAffected);
        await transaction.RollbackAsync();

        Assert.Equal((0L, 1), (await CountAsync(layout, id), await QuantityAsync(source, stock)));
    }

    // Nobody stops a second call: the statements run twice. The batch can also be used again in a new transaction, on another
    // physical connection, because the writer leaves its commands unprepared.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task BatchUsedTwice_RunsTheStatementsTwice_AndWorksAgainInANewTransaction(OutboxStorageLayout layout)
    {
        var outbox = Outbox(layout, null);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var stock = await NewStockAsync(source, 10);
        var take = Take(stock, 2);
        await using var batch = new NpgsqlBatch { BatchCommands = { take } };
        var ids = new List<Guid>();
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            (batch.Connection, batch.Transaction) = (connection, transaction);
            ids.Add(await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(stock, 2)));
            ids.Add(await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(stock, 2)));
            await outbox.CommitAsync(connection, transaction);
        }
        Assert.Equal((2L, 6), (await CountAsync(layout, [.. ids]), await QuantityAsync(source, stock)));

        await using (var hold = await source.OpenConnectionAsync())   // the next connection is another physical one
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            (batch.Connection, batch.Transaction) = (connection, transaction);
            ids.Add(await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(stock, 2)));
            await outbox.CommitAsync(connection, transaction);
        }
        Assert.Equal((3L, 4), (await CountAsync(layout, [.. ids]), await QuantityAsync(source, stock)));
    }

    // Thrown by the call itself, before there is a task. Nothing is sent, so the transaction stays usable.
    [Fact]
    public async Task Mistakes_AreThrownBeforeThereIsATask_AndLeaveTheTransactionUsable()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        var outbox = Outbox(layout, null);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var stock = await NewStockAsync(source, 10);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { Take(stock, 1) } };
        var handle = outbox.For(batch);

        Assert.Throws<ArgumentNullException>(() => outbox.For((NpgsqlBatch)null!));
        await using (var unset = new NpgsqlBatch { BatchCommands = { Take(stock, 1) } })
        {
            var noConnection = Assert.Throws<ArgumentException>(() => { _ = outbox.For(unset).ExecuteAndInsertAsync(new StockTaken()); });
            Assert.Contains("Connection", noConnection.Message, StringComparison.Ordinal);
            unset.Connection = connection;
            Assert.Throws<ArgumentException>(() => { _ = outbox.For(unset).ExecuteAndInsertManyAsync([new StockTaken()]); });
        }
        var unknown = Assert.Throws<InvalidOperationException>(() => { _ = handle.ExecuteAndInsertAsync(new Product { Name = "x" }); });
        Assert.Contains("not registered", unknown.Message, StringComparison.Ordinal);
        var list = Assert.Throws<InvalidOperationException>(() => { _ = handle.ExecuteAndInsertAsync(new List<StockTaken> { new() }); });
        Assert.Contains("ExecuteAndInsertManyAsync", list.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => { _ = default(BatchOutbox).ExecuteAndInsertAsync(new StockTaken()); });
        Assert.Throws<ArgumentException>(() => { _ = handle.ExecuteAndInsertAsync(new StockTaken(), Guid.Empty); });
        Assert.Throws<ArgumentNullException>(() => { _ = handle.ExecuteAndInsertManyAsync([new StockTaken(), null!]); });
        batch.BatchCommands.Add(null!);
        Assert.Throws<ArgumentException>(() => { _ = handle.ExecuteAndInsertAsync(new StockTaken()); });
        batch.BatchCommands.RemoveAt(1);
        Assert.Throws<ArgumentNullException>(() => outbox.For(null!, batch));

        var id = await handle.ExecuteAndInsertAsync(new StockTaken(stock, 1));
        await outbox.CommitAsync(connection, transaction);
        Assert.Equal((1L, 9), (await CountAsync(layout, id), await QuantityAsync(source, stock)));
        Assert.Throws<InvalidOperationException>(() => { _ = handle.ExecuteAndInsertAsync(new StockTaken()); });
    }

    // For(session, batch) sets the session's connection and transaction for the call and unsets them after it, so one batch
    // serves every delivery of a group. The inbox commits the statements and the events with its marker, and wakes once after
    // that commit; a failed delivery stores and wakes nothing.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true, false)]
    [InlineData(OutboxStorageLayout.Split, true, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true, true)]
    public async Task ForSessionAndBatch_CommitsWithTheMarker_AndWakesOnceAfterIt(OutboxStorageLayout layout, bool group, bool fail)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var stock = await NewStockAsync(source, 10);
        var deliveries = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        var inserted = new List<Guid>();
        var take = Take(stock, 1);
        await using var batch = new NpgsqlBatch { BatchCommands = { take } };
        Func<IInboxProcessingSession, CancellationToken, ValueTask> handler = async (session, ct) =>
        {
            inserted.Add(await outbox.For(session, batch).ExecuteAndInsertAsync(new StockTaken(stock, 1), ct));
            Assert.Equal(1, take.RecordsAffected);
            Assert.Null(batch.Connection);
            inserted.AddRange(await outbox.For(session, batch).ExecuteAndInsertManyAsync([new InvoiceIssued("F-1")], ct));
            Assert.Equal(0, notifier.Calls);
            if (fail) throw new InvalidOperationException("The handler failed.");
        };
        var repository = new NpgsqlInboxRepository(source, schema: TestSchema.Current);

        var run = group
            ? InboxProcessor.ProcessBatchAsync(repository, deliveries, ConsumerId, static (h, s, ct) => h(s, ct), handler).AsTask()
            : InboxProcessor.ProcessAsync(repository, deliveries[0], ConsumerId, static (h, s, ct) => h(s, ct), handler,
                NullLogger.Instance).AsTask();
        if (fail) await Assert.ThrowsAnyAsync<Exception>(() => run);
        else await run;

        Assert.Equal((fail ? 0L : 2L, fail ? 0 : 1, fail ? 10 : 8),
            (await CountAsync(layout, [.. inserted]), notifier.Calls, await QuantityAsync(source, stock)));
    }

    [Fact]
    public async Task ForSessionAndBatch_ABatchOfAnotherConnection_IsRefusedBeforeThereIsATask()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        var outbox = Outbox(layout, null);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var other = await source.OpenConnectionAsync();
        await using var batch = new NpgsqlBatch(other);
        ArgumentException? refused = null;
        Func<IInboxProcessingSession, CancellationToken, ValueTask> handler = (session, ct) =>
        {
            refused = Assert.Throws<ArgumentException>(() => { _ = outbox.For(session, batch).ExecuteAndInsertAsync(new StockTaken()); });
            return ValueTask.CompletedTask;
        };

        await InboxProcessor.ProcessAsync(new NpgsqlInboxRepository(source, schema: TestSchema.Current), Guid.CreateVersion7(), ConsumerId,
            static (h, s, ct) => h(s, ct), handler, NullLogger.Instance);

        Assert.NotNull(refused);
        Assert.Same(other, batch.Connection);
    }

    // A commit that the library does not see wakes nobody; NotifyCommitted does (Q5).
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task CommitThroughEFCore_WakesOnlyWithNotifyCommitted(OutboxStorageLayout layout, bool notify)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var stock = await NewStockAsync(source, 10);
        await using var db = databases.Factory(layout).CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await using var batch = new NpgsqlBatch((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction())
        {
            BatchCommands = { Take(stock, 4) },
        };

        var id = await outbox.For(batch).ExecuteAndInsertAsync(new StockTaken(stock, 4));
        await transaction.CommitAsync();
        if (notify) outbox.NotifyCommitted();

        Assert.Equal((1L, notify ? 1 : 0, 6), (await CountAsync(layout, id), notifier.Calls, await QuantityAsync(source, stock)));
    }

    [Fact]
    public async Task For_AllocatesNothing()
    {
        var outbox = Outbox(OutboxStorageLayout.SingleTable, null);
        await using var source = NpgsqlDataSource.Create(Cs(OutboxStorageLayout.SingleTable));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var batch = new NpgsqlBatch(connection, transaction);
        outbox.For(batch);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) outbox.For(batch);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
