using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using CountingNotifier = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.CountingNotifier;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

/// <summary>Marks <see cref="InvoiceIssued"/>, so that it can be inserted as an interface.</summary>
public interface IInvoiceMessage;

/// <summary>An ordinary message: a class without an interface of the library.</summary>
public sealed record InvoiceIssued(string Number) : IInvoiceMessage;

/// <summary>An ordinary message that is a struct.</summary>
public readonly record struct StockTaken(Guid Product, int Pieces);

// outbox.For(connection, transaction), outbox.For(session), InsertAsync, InsertManyAsync, outbox.CommitAsync and NotifyCommitted
// on a real server, and what each outcome of the COMMIT means: committed, surely not committed, or unknown (Q10).
public sealed class TransactionOutboxTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    private const int ConsumerId = 7_803;

    static TransactionOutboxTests()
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

    private async Task<string> ContentAsync(OutboxStorageLayout layout, Guid id)
    {
        await using var db = databases.Factory(layout).CreateDbContext();
        var row = await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == id);
        return Encoding.UTF8.GetString(row.Content) + "|" + row.TypeId;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task InsertAsync_AnyRegisteredType_CommitAsync_StoresThem_AndWakesOnceAfterTheCommit(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        var own = new WriterEvent(OutboxMessageIds.New(), null, "own id");
        IInvoiceMessage invoice = new InvoiceIssued("A-1");
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var handle = outbox.For(connection, transaction);
        var stock = await handle.InsertAsync(new StockTaken(Guid.CreateVersion7(), 3));
        var held = await handle.InsertAsync(invoice);
        Assert.Equal(own.OutboxMessageId, await handle.InsertAsync(own));
        var chosen = OutboxMessageIds.New();
        Assert.Equal(chosen, await handle.InsertAsync(new InvoiceIssued("A-2"), chosen));
        Assert.Equal(0L, await CountAsync(layout, stock, held, own.OutboxMessageId, chosen));

        await outbox.CommitAsync(connection, transaction);

        Assert.Equal(1, notifier.Calls);
        Assert.Equal(4L, await CountAsync(layout, stock, held, own.OutboxMessageId, chosen));
        Assert.Contains("\"Pieces\":3", await ContentAsync(layout, stock), StringComparison.Ordinal);
        // The runtime type decides, so a message held as an interface keeps its fields and its type id.
        Assert.EndsWith("\"Number\":\"A-1\"}|9962", await ContentAsync(layout, held), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task InsertManyAsync_MixedTypes_ReturnsTheIdsInOrder_AndAnEmptyListSendsNothing(OutboxStorageLayout layout)
    {
        var outbox = Outbox(layout, null);
        var own = new WriterEvent(OutboxMessageIds.New(), null, "own id");
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var handle = outbox.For(connection, transaction);

        Assert.Empty(await handle.InsertManyAsync([]));
        var ids = await handle.InsertManyAsync([new StockTaken(Guid.CreateVersion7(), 1), new InvoiceIssued("B-1"), own]);
        await outbox.CommitAsync(connection, transaction);

        Assert.Equal(3, ids.Distinct().Count());
        Assert.Equal(own.OutboxMessageId, ids[2]);
        Assert.Equal(3L, await CountAsync(layout, ids));
        Assert.EndsWith("|9962", await ContentAsync(layout, ids[1]), StringComparison.Ordinal);
    }

    // Thrown by the call itself, before there is a task, so a forgotten await still shows them. The transaction stays usable.
    [Fact]
    public async Task Mistakes_AreThrownBeforeThereIsATask_AndLeaveTheTransactionUsable()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        var outbox = Outbox(layout, null);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var connection = await source.OpenConnectionAsync();
        await using var other = await source.OpenConnectionAsync();
        await using var otherTransaction = await other.BeginTransactionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var handle = outbox.For(connection, transaction);
        var own = new WriterEvent(OutboxMessageIds.New(), null, "own id");

        var unknown = Assert.Throws<InvalidOperationException>(() => { _ = handle.InsertAsync(new Product { Name = "x" }); });
        Assert.Contains("not registered", unknown.Message, StringComparison.Ordinal);
        var list = Assert.Throws<InvalidOperationException>(() => { _ = handle.InsertAsync(new List<StockTaken> { new() }); });
        Assert.Contains("InsertManyAsync", list.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => { _ = default(TransactionOutbox).InsertAsync(new StockTaken()); });
        Assert.Throws<ArgumentException>(() => { _ = handle.InsertAsync(new StockTaken(), Guid.Empty); });
        Assert.Throws<ArgumentException>(() => { _ = handle.InsertAsync(own, OutboxMessageIds.New()); });
        Assert.Throws<ArgumentException>(() => { _ = handle.InsertAsync(new WriterEvent(Guid.Empty, null, "unset")); });
        Assert.Throws<ArgumentNullException>(() => { _ = handle.InsertManyAsync([new StockTaken(), null!]); });
        Assert.Throws<ArgumentException>(() => { _ = outbox.For(connection, otherTransaction).InsertAsync(new StockTaken()); });
        var ex = Assert.Throws<ArgumentException>(() => outbox.For(new ForeignSession()));
        Assert.Contains("GetDbContext", ex.Message, StringComparison.Ordinal);
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            Assert.Throws<InvalidOperationException>(() => { _ = outbox.CommitAsync(connection, transaction); });

        var stored = await handle.InsertAsync(own);
        await outbox.CommitAsync(connection, transaction);
        Assert.Equal(1L, await CountAsync(layout, stored));
        Assert.Throws<InvalidOperationException>(() => { _ = handle.InsertAsync(new StockTaken()); });
        Assert.Throws<InvalidOperationException>(() => { _ = outbox.CommitAsync(connection, transaction); });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CommitAsync_TokenCanceledBefore_CommitsNothing_AndWakesNobody(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));

        var commit = outbox.CommitAsync(connection, transaction, new CancellationToken(canceled: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await commit);

        await transaction.RollbackAsync();
        Assert.Equal((0L, 0), (await CountAsync(layout, id), notifier.Calls));
    }

    // The token is not passed to a COMMIT that was sent: canceling it could only turn a known answer into an unknown one.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CommitAsync_TokenCanceledDuringTheCommit_Commits(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await SlowCommit.CreateAsync(source);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await SlowCommit.AddAsync(connection, transaction, seconds: 1);
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        using var cancel = new CancellationTokenSource();

        var commit = outbox.CommitAsync(connection, transaction, cancel.Token).AsTask();
        await SlowCommit.WaitForSleepAsync(source, connection.ProcessID);
        await cancel.CancelAsync();
        await commit;

        Assert.Equal((1L, 1), (await CountAsync(layout, id), notifier.Calls));
    }

    // PostgreSQL answers COMMIT with a rollback after an error that the application caught; Npgsql would report success.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CommitAsync_AbortedTransaction_ThrowsWithoutCommitting(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        await using (var fail = new NpgsqlCommand("SELECT 1/0", connection, transaction))
            await Assert.ThrowsAsync<PostgresException>(() => fail.ExecuteNonQueryAsync());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await outbox.CommitAsync(connection, transaction));

        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
        Assert.Equal((0L, 0), (await CountAsync(layout, id), notifier.Calls));
    }

    // A violated deferred key ends the transaction at the COMMIT, and nothing is stored: a certain failure, not an unknown one.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CommitAsync_DeferredUniqueViolation_IsACertainFailure(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var create = new NpgsqlCommand("""
            CREATE TEMP TABLE deferred_keys (k int UNIQUE DEFERRABLE INITIALLY DEFERRED) ON COMMIT DROP;
            INSERT INTO deferred_keys VALUES (1), (1);
            """, connection, transaction))
            await create.ExecuteNonQueryAsync();
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));

        var ex = await Assert.ThrowsAsync<PostgresException>(async () => await outbox.CommitAsync(connection, transaction));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, ex.SqlState);
        Assert.Equal((0L, 0), (await CountAsync(layout, id), notifier.Calls));
    }

    // A serialization failure at the COMMIT asks for a retry, so it must not be reported as unknown.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CommitAsync_SerializationFailure_IsACertainFailure(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        var run = Guid.NewGuid().ToString("N");
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using (var create = source.CreateCommand("CREATE TABLE IF NOT EXISTS ssi_skew (run text NOT NULL, k text NOT NULL)"))
            await create.ExecuteNonQueryAsync();
        await using var first = await source.OpenConnectionAsync();
        await using var second = await source.OpenConnectionAsync();
        await using var t1 = await first.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await using var t2 = await second.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await ExecuteAsync(first, t1, "SELECT count(*) FROM ssi_skew WHERE run = $1 AND k = 'a'", run);
        await ExecuteAsync(second, t2, "SELECT count(*) FROM ssi_skew WHERE run = $1 AND k = 'b'", run);
        await ExecuteAsync(first, t1, "INSERT INTO ssi_skew VALUES ($1, 'b')", run);
        await ExecuteAsync(second, t2, "INSERT INTO ssi_skew VALUES ($1, 'a')", run);
        var id = await outbox.For(second, t2).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        await t1.CommitAsync();

        var ex = await Assert.ThrowsAsync<PostgresException>(async () => await outbox.CommitAsync(second, t2));

        Assert.Equal(PostgresErrorCodes.SerializationFailure, ex.SqlState);
        Assert.Equal((0L, 0), (await CountAsync(layout, id), notifier.Calls));
    }

    // The answer to the COMMIT is lost after the server has committed: the event is stored, and the call must not say otherwise.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CommitAsync_LostAnswer_IsUnknown_AndTheEventIsStored(OutboxStorageLayout layout)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var proxy = Proxy(layout);
        await using var source = NpgsqlDataSource.Create(ThroughProxy(layout, proxy, commandTimeout: 30));
        await using var connection = await WarmConnectionAsync(source, outbox);
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        var woken = notifier.Calls;

        proxy.CutServerAfter(0);
        var ex = await Assert.ThrowsAsync<OutboxCommitUnknownException>(async () => await outbox.CommitAsync(connection, transaction));

        Assert.Empty(ex.EventIds);
        Assert.NotNull(ex.InnerException);
        Assert.False(ex is DbException);
        Assert.Equal((1L, 0), (await CountAsync(layout, id), notifier.Calls - woken));
    }

    // With Command Timeout=0 and a silent server the COMMIT waited for more than 40 s (Q10). Its own limit is 30 s then.
    [Fact]
    public async Task CommitAsync_SilentServer_WithoutACommandTimeout_IsUnknownAfterTheOwnTimeLimit()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var proxy = Proxy(layout);
        await using var source = NpgsqlDataSource.Create(ThroughProxy(layout, proxy, commandTimeout: 0));
        await using var connection = await WarmConnectionAsync(source, outbox);
        await using var transaction = await connection.BeginTransactionAsync();
        await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        var woken = notifier.Calls;

        proxy.Pause();
        // After the timeout Npgsql sends a cancellation on a new connection and waits for the server to close it. A server that
        // cannot be reached refuses that connection; held by the paused proxy, the request would add another 30 s.
        proxy.RefuseNewConnections(TimeSpan.FromMinutes(1));
        // The read in progress still forwards the next bytes the client sends, so these go first, and the COMMIT is held.
        await using (var last = new NpgsqlCommand("SELECT 1", connection, transaction))
            await last.ExecuteScalarAsync();
        var clock = Stopwatch.StartNew();
        var commit = outbox.CommitAsync(connection, transaction).AsTask();
        var ended = await Task.WhenAny(commit, Task.Delay(TimeSpan.FromSeconds(50)));

        Assert.Same(commit, ended);
        await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => commit);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(40));
        Assert.Equal(0, notifier.Calls - woken);
    }

    // On a new physical connection the commit statements are prepared first, in a round trip that sends no COMMIT. With Command
    // Timeout=0 it had no time limit and ignored the token (Q10): the call waited without end. It has the same limit and the
    // token now, and a failure there is certain.
    [Fact]
    public async Task CommitAsync_SilentServerBeforeThePreparation_WithoutACommandTimeout_FailsAfterTheOwnTimeLimit()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.Split;
        var outbox = Outbox(layout, null);
        await using var proxy = Proxy(layout);
        await using var source = NpgsqlDataSource.Create(ThroughProxy(layout, proxy, commandTimeout: 0));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        await SilenceAsync(proxy, connection, transaction);

        var clock = Stopwatch.StartNew();
        var commit = outbox.CommitAsync(connection, transaction).AsTask();
        var ended = await Task.WhenAny(commit, Task.Delay(TimeSpan.FromSeconds(50)));

        Assert.Same(commit, ended);
        var ex = await Assert.ThrowsAsync<NpgsqlException>(() => commit);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(40));
        proxy.Resume();
        Assert.Equal(0L, await CountAsync(layout, id));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task CommitAsync_TokenCanceledDuringThePreparation_IsAPlainCancellation(int commandTimeout)
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        var outbox = Outbox(layout, null);
        await using var proxy = Proxy(layout);
        await using var source = NpgsqlDataSource.Create(ThroughProxy(layout, proxy, commandTimeout));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        await SilenceAsync(proxy, connection, transaction);
        var clock = Stopwatch.StartNew();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var commit = outbox.CommitAsync(connection, transaction, cancel.Token).AsTask();
        var ended = await Task.WhenAny(commit, Task.Delay(TimeSpan.FromSeconds(20)));

        Assert.Same(commit, ended);
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit);
        Assert.Equal(cancel.Token, ex.CancellationToken);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(10));
        proxy.Resume();
        Assert.Equal(0L, await CountAsync(layout, id));
    }

    // A prepared connection needs no round trip before the COMMIT, so Npgsql does not look at the token there. The token is
    // canceled here at the only moment that no other check covers: after the preparation, and before the COMMIT is sent (Q10).
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task CheckedCommit_TokenCanceledAfterThePreparation_SendsNoCommit(OutboxStorageLayout layout)
    {
        var outbox = Outbox(layout, null);
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Cs(layout)) { MaxPoolSize = 1 }.ConnectionString);
        await using var connection = await WarmConnectionAsync(source, outbox);
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await NpgsqlCheckedCommit.CommitAsync(transaction, cancel.Token, 30, reportUnknown: true));

        Assert.Equal(cancel.Token, ex.CancellationToken);
        await transaction.RollbackAsync();
        Assert.Equal(0L, await CountAsync(layout, id));
    }

    /// <summary>
    /// Holds what the client sends next. After the timeout or a cancellation Npgsql sends a cancellation on a new connection and
    /// waits for the server to close it; refused, it does not wait.
    /// </summary>
    internal static async Task SilenceAsync(PausableTcpProxy proxy, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        proxy.Pause();
        proxy.RefuseNewConnections(TimeSpan.FromMinutes(1));
        // The read in progress still forwards the next bytes the client sends, so these go first, and the rest is held.
        await using var last = new NpgsqlCommand("SELECT 1", connection, transaction);
        await last.ExecuteScalarAsync();
    }

    // 57014 after the transaction has ended can mean both outcomes, so it is unknown. Here the cancellation stopped a slow
    // deferred trigger inside the COMMIT, and nothing was stored. A FATAL error that ends the connection is unknown as well.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, "pg_cancel_backend")]
    [InlineData(OutboxStorageLayout.Split, "pg_cancel_backend")]
    [InlineData(OutboxStorageLayout.SingleTable, "pg_terminate_backend")]
    public async Task CommitAsync_CanceledOrTerminatedDuringTheCommit_IsUnknown(OutboxStorageLayout layout, string function)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await SlowCommit.CreateAsync(source);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await SlowCommit.AddAsync(connection, transaction, seconds: 30);
        var id = await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));

        var commit = outbox.CommitAsync(connection, transaction).AsTask();
        await SlowCommit.WaitForSleepAsync(source, connection.ProcessID);
        await using (var stop = source.CreateCommand($"SELECT {function}($1)"))
        {
            stop.Parameters.AddWithValue(connection.ProcessID);
            await stop.ExecuteNonQueryAsync();
        }

        var ex = await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => commit);
        var postgres = Assert.IsType<PostgresException>(ex.InnerException is PostgresException ? ex.InnerException : ex.InnerException?.InnerException);
        Assert.Equal(function == "pg_cancel_backend" ? PostgresErrorCodes.QueryCanceled : PostgresErrorCodes.AdminShutdown, postgres.SqlState);
        Assert.Equal((0L, 0), (await CountAsync(layout, id), notifier.Calls));
    }

    // A commit that the library does not see wakes nobody; NotifyCommitted does (Q5, Q8).
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true)]
    [InlineData(OutboxStorageLayout.Split, true)]
    public async Task CommitThroughEFCore_WakesOnlyWithNotifyCommitted(OutboxStorageLayout layout, bool notify)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var db = databases.Factory(layout).CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();

        var id = await outbox.For((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction())
            .InsertAsync(new InvoiceIssued("C-1"));
        await transaction.CommitAsync();
        if (notify) outbox.NotifyCommitted();

        Assert.Equal((1L, notify ? 1 : 0), (await CountAsync(layout, id), notifier.Calls));
    }

    // The inbox commits the events with its marker and wakes once after that commit; a failed delivery stores and wakes nothing.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, false, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true, false)]
    [InlineData(OutboxStorageLayout.Split, true, false)]
    [InlineData(OutboxStorageLayout.SingleTable, true, true)]
    public async Task ForSession_EventsCommitWithTheMarker_AndWakeOnceAfterIt(OutboxStorageLayout layout, bool group, bool fail)
    {
        var notifier = new CountingNotifier();
        var outbox = Outbox(layout, notifier);
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        var deliveries = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        var inserted = new List<Guid>();
        Func<IInboxProcessingSession, CancellationToken, ValueTask> handler = async (session, ct) =>
        {
            var handle = outbox.For(session);
            inserted.Add(await handle.InsertAsync(new StockTaken(Guid.CreateVersion7(), 1), ct));
            inserted.AddRange(await handle.InsertManyAsync([new InvoiceIssued("D-1")], ct));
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

        Assert.Equal((fail ? 0L : 2L, fail ? 0 : 1), (await CountAsync(layout, [.. inserted]), notifier.Calls));
    }

    // An application with only EF Core: the handle writes the registered layout, and SingleTable without a registration.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyEFCoreRegistered_WritesTheRegisteredLayout_AndFailsOnSplitTablesWithoutIt(bool registerLayout)
    {
        var services = new ServiceCollection().AddSingleton(NpgsqlOutboxWriterTests.Serializer);
        services.AddTestSchema().AddOutboxWriter();
        if (registerLayout) services.AddOutboxStorageLayout(OutboxStorageLayout.Split);
        await using var provider = services.BuildServiceProvider();
        var outbox = provider.GetRequiredService<IOutbox>();
        await using var source = NpgsqlDataSource.Create(Cs(OutboxStorageLayout.Split));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var insert = outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 1));
        if (!registerLayout)
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(async () => await insert);
            Assert.Equal(PostgresErrorCodes.UndefinedTable, ex.SqlState);
            return;
        }
        var id = await insert;
        await outbox.CommitAsync(connection, transaction);
        Assert.Equal(1L, await CountAsync(OutboxStorageLayout.Split, id));
    }

    [Fact]
    public async Task For_AllocatesNothing()
    {
        var outbox = Outbox(OutboxStorageLayout.SingleTable, null);
        await using var source = NpgsqlDataSource.Create(Cs(OutboxStorageLayout.SingleTable));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        outbox.For(connection, transaction);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) outbox.For(connection, transaction);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    internal static PausableTcpProxy Proxy(OutboxStorageLayout layout, LayoutDatabases databases)
    {
        var server = new NpgsqlConnectionStringBuilder(databases.Factory(layout).ConnectionString);
        return PausableTcpProxy.Start(server.Host!, server.Port);
    }

    private PausableTcpProxy Proxy(OutboxStorageLayout layout) => Proxy(layout, databases);

    // One physical connection, so the commit statements prepared by the warm-up are the ones the test sends.
    private string ThroughProxy(OutboxStorageLayout layout, PausableTcpProxy proxy, int commandTimeout) =>
        new NpgsqlConnectionStringBuilder(Cs(layout))
        {
            Host = "127.0.0.1", Port = proxy.Port, MaxPoolSize = 1, CommandTimeout = commandTimeout,
        }.ConnectionString;

    private static async Task<NpgsqlConnection> WarmConnectionAsync(NpgsqlDataSource source, IOutbox outbox)
    {
        var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await outbox.For(connection, transaction).InsertAsync(new StockTaken(Guid.CreateVersion7(), 0));
        await outbox.CommitAsync(connection, transaction);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, string run)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(run);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ForeignSession : IInboxProcessingSession
    {
        public DbTransaction Transaction => throw new NotSupportedException();
        public ValueTask CommitAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
