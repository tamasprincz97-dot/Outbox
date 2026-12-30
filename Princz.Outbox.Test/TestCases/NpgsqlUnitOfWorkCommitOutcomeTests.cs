using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using CountingNotifier = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.CountingNotifier;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

// Decision A6: where the library commits a unit of work through Npgsql, an outcome it cannot know arrives as
// OutboxCommitUnknownException, and a certain failure keeps its own error. The token is not passed to a separate COMMIT.
public sealed class NpgsqlUnitOfWorkCommitOutcomeTests(LayoutDatabases databases) : IClassFixture<LayoutDatabases>
{
    static NpgsqlUnitOfWorkCommitOutcomeTests() => MessageTypeHelper.Add(9871, typeof(WriterEvent));

    public static TheoryData<OutboxStorageLayout, OutboxWriterMode, bool> Writers() => new()
    {
        { OutboxStorageLayout.SingleTable, OutboxWriterMode.Array, false },
        { OutboxStorageLayout.SingleTable, OutboxWriterMode.Batch, false },
        { OutboxStorageLayout.SingleTable, OutboxWriterMode.Copy, false },
        { OutboxStorageLayout.SingleTable, OutboxWriterMode.Array, true },
        { OutboxStorageLayout.SingleTable, OutboxWriterMode.Batch, true },
        { OutboxStorageLayout.Split, OutboxWriterMode.Array, false },
        { OutboxStorageLayout.Split, OutboxWriterMode.Batch, true },
    };

    public static TheoryData<OutboxStorageLayout, OutboxWriterMode> CommitWithInsertWriters() => new()
    {
        { OutboxStorageLayout.SingleTable, OutboxWriterMode.Array },
        { OutboxStorageLayout.SingleTable, OutboxWriterMode.Batch },
        { OutboxStorageLayout.Split, OutboxWriterMode.Array },
    };

    private string Cs(OutboxStorageLayout layout) => databases.Factory(layout).ConnectionString;

    private static NpgsqlOutboxUnitOfWorkProvider Provider(NpgsqlDataSource source, OutboxStorageLayout layout, OutboxWriterMode mode,
        bool commitWithInsert, IOutboxNotifier notifier) =>
        new(source, NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, notifier, writerMode: mode,
            commitWithInsert: commitWithInsert, layout: layout, schema: TestSchema.Current);

    private static WriterEvent Event() => new(OutboxMessageIds.New(), null, "unit");

    private async Task<long> CountAsync(OutboxStorageLayout layout, Guid id)
    {
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await using var count = source.CreateCommand($"SELECT count(*) FROM {OutboxTestTables.For(layout).State} WHERE id = $1");
        count.Parameters.AddWithValue(id);
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private static async Task<long> WaitForCountAsync(Func<Task<long>> count, long expected)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var value = await count();
            if (value == expected) return value;
            await Task.Delay(50);
        }
        return await count();
    }

    // The network is lost while the COMMIT runs on the server, which then completes it: stored, and reported as unknown.
    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ConnectionLostDuringTheCommit_IsUnknown_AndTheEventIsStored(OutboxStorageLayout layout, OutboxWriterMode mode,
        bool commitWithInsert)
    {
        var notifier = new CountingNotifier();
        var server = new NpgsqlConnectionStringBuilder(Cs(layout));
        await using var proxy = PausableTcpProxy.Start(server.Host!, server.Port);
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Cs(layout))
            { Host = "127.0.0.1", Port = proxy.Port, MaxPoolSize = 1 }.ConnectionString);
        await using var direct = NpgsqlDataSource.Create(Cs(layout));
        await SlowCommit.CreateAsync(direct);
        var provider = Provider(source, layout, mode, commitWithInsert, notifier);
        var message = Event();

        await using (var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            await SlowCommit.AddAsync(unit.Connection, unit.Transaction, seconds: 1);
            unit.AddOutboxMessage(message);
            var pid = unit.Connection.ProcessID;
            var commit = unit.CommitAsync().AsTask();
            await SlowCommit.WaitForSleepAsync(direct, pid);
            proxy.Cut();

            var ex = await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => commit);
            Assert.Empty(ex.EventIds);
            Assert.IsAssignableFrom<NpgsqlException>(ex.InnerException);
        }

        Assert.Equal(1L, await WaitForCountAsync(() => CountAsync(layout, message.OutboxMessageId), 1));
        Assert.Equal(0, notifier.Calls);
    }

    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable)]
    [InlineData(OutboxStorageLayout.Split)]
    public async Task UnitWithoutEvents_ConnectionLostDuringTheCommit_IsUnknown(OutboxStorageLayout layout)
    {
        var server = new NpgsqlConnectionStringBuilder(Cs(layout));
        await using var proxy = PausableTcpProxy.Start(server.Host!, server.Port);
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Cs(layout))
            { Host = "127.0.0.1", Port = proxy.Port, MaxPoolSize = 1 }.ConnectionString);
        await using var direct = NpgsqlDataSource.Create(Cs(layout));
        await SlowCommit.CreateAsync(direct);
        var provider = Provider(source, layout, OutboxWriterMode.Array, commitWithInsert: false, new CountingNotifier());
        // Prepares the commit statements on the one connection, so the test's COMMIT is the round trip that is lost.
        await using (var warm = await provider.CreateUnitOfWorkAsync())
            await warm.CommitAsync();

        await using var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync();
        await SlowCommit.AddAsync(unit.Connection, unit.Transaction, seconds: 1);
        var pid = unit.Connection.ProcessID;
        var commit = unit.CommitAsync().AsTask();
        await SlowCommit.WaitForSleepAsync(direct, pid);
        proxy.Cut();

        await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => commit);
    }

    // With CommitWithInsert the token goes with the batch. Canceled while the insert waits for a lock, the server stops the
    // insert, skips the COMMIT and keeps the transaction open and failed: nothing is stored, a plain cancellation.
    [Theory]
    [MemberData(nameof(CommitWithInsertWriters))]
    public async Task CommitWithInsert_CanceledBeforeTheCommitRan_IsAPlainCancellation(OutboxStorageLayout layout, OutboxWriterMode mode)
    {
        var notifier = new CountingNotifier();
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        // One connection, warmed, so the insert is prepared and the canceled round trip is the one that carries the COMMIT.
        await using var writers = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Cs(layout)) { MaxPoolSize = 1 }.ConnectionString);
        var provider = Provider(writers, layout, mode, commitWithInsert: true, notifier);
        await using (var warm = await provider.CreateUnitOfWorkAsync())
        {
            warm.AddOutboxMessage(Event());
            await warm.CommitAsync();
        }
        var woken = notifier.Calls;
        var message = Event();
        await using var blocker = await source.OpenConnectionAsync();
        await using var block = await blocker.BeginTransactionAsync();
        await using (var lockTable = new NpgsqlCommand($"LOCK TABLE {OutboxTestTables.For(layout).FirstInsert} IN ACCESS EXCLUSIVE MODE",
            blocker, block))
            await lockTable.ExecuteNonQueryAsync();
        using var cancel = new CancellationTokenSource();

        await using (var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            unit.AddOutboxMessage(message);
            // Read before the commit: the unit refuses its connection once the commit has started.
            var pid = unit.Connection.ProcessID;
            var commit = unit.CommitAsync(cancel.Token).AsTask();
            await WaitForLockAsync(source, pid, commit);
            await cancel.CancelAsync();

            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit);
            Assert.Equal(PostgresErrorCodes.QueryCanceled, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
        }
        await block.RollbackAsync();

        Assert.Equal((0L, 0), (await CountAsync(layout, message.OutboxMessageId), notifier.Calls - woken));
    }

    // Canceled while the COMMIT of the batch runs: 57014 on an ended transaction can mean both outcomes, so it is unknown. Here
    // the cancellation stopped a slow deferred trigger, and nothing was stored.
    [Theory]
    [MemberData(nameof(CommitWithInsertWriters))]
    public async Task CommitWithInsert_CanceledDuringTheCommit_IsUnknown(OutboxStorageLayout layout, OutboxWriterMode mode)
    {
        var notifier = new CountingNotifier();
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await SlowCommit.CreateAsync(source);
        var provider = Provider(source, layout, mode, commitWithInsert: true, notifier);
        var message = Event();
        using var cancel = new CancellationTokenSource();

        await using (var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            await SlowCommit.AddAsync(unit.Connection, unit.Transaction, seconds: 30);
            unit.AddOutboxMessage(message);
            var pid = unit.Connection.ProcessID;
            var commit = unit.CommitAsync(cancel.Token).AsTask();
            await SlowCommit.WaitForSleepAsync(source, pid);
            await cancel.CancelAsync();

            var ex = await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => commit);
            var inner = Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
            Assert.Equal(PostgresErrorCodes.QueryCanceled, Assert.IsType<PostgresException>(inner.InnerException).SqlState);
        }

        Assert.Equal((0L, 0), (await CountAsync(layout, message.OutboxMessageId), notifier.Calls));
    }

    // Without CommitWithInsert the COMMIT is sent on its own, and the token is not passed to it.
    [Theory]
    [InlineData(OutboxStorageLayout.SingleTable, OutboxWriterMode.Array)]
    [InlineData(OutboxStorageLayout.SingleTable, OutboxWriterMode.Batch)]
    [InlineData(OutboxStorageLayout.Split, OutboxWriterMode.Copy)]
    public async Task SeparateCommit_TokenCanceledDuringTheCommit_Commits(OutboxStorageLayout layout, OutboxWriterMode mode)
    {
        var notifier = new CountingNotifier();
        await using var source = NpgsqlDataSource.Create(Cs(layout));
        await SlowCommit.CreateAsync(source);
        var provider = Provider(source, layout, mode, commitWithInsert: false, notifier);
        var message = Event();
        using var cancel = new CancellationTokenSource();

        await using (var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            await SlowCommit.AddAsync(unit.Connection, unit.Transaction, seconds: 1);
            unit.AddOutboxMessage(message);
            var pid = unit.Connection.ProcessID;
            var commit = unit.CommitAsync(cancel.Token).AsTask();
            await SlowCommit.WaitForSleepAsync(source, pid);
            await cancel.CancelAsync();
            await commit;
        }

        Assert.Equal((1L, 1), (await CountAsync(layout, message.OutboxMessageId), notifier.Calls));
    }

    // The first commit on a new physical connection prepares its statements first, in a round trip without a COMMIT. With
    // Command Timeout=0 and a silent server that round trip waited without end; it has the commit's own limit now.
    [Fact]
    public async Task UnitWithoutEvents_SilentServerBeforeThePreparation_WithoutACommandTimeout_FailsAfterTheOwnTimeLimit()
    {
        const OutboxStorageLayout layout = OutboxStorageLayout.SingleTable;
        await using var proxy = TransactionOutboxTests.Proxy(layout, databases);
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Cs(layout))
        {
            Host = "127.0.0.1", Port = proxy.Port, MaxPoolSize = 1, CommandTimeout = 0,
        }.ConnectionString);
        var provider = Provider(source, layout, OutboxWriterMode.Array, commitWithInsert: false, new CountingNotifier());

        await using var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync();
        await TransactionOutboxTests.SilenceAsync(proxy, unit.Connection, unit.Transaction);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var commit = unit.CommitAsync().AsTask();
        var ended = await Task.WhenAny(commit, Task.Delay(TimeSpan.FromSeconds(50)));

        Assert.Same(commit, ended);
        var ex = await Assert.ThrowsAsync<NpgsqlException>(() => commit);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(40));
    }

    private static async Task WaitForLockAsync(NpgsqlDataSource source, int pid, Task run)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (run.IsCompleted) await run;
            await using var inspect = source.CreateCommand("SELECT count(*) FROM pg_stat_activity WHERE pid = $1 AND wait_event_type = 'Lock'");
            inspect.Parameters.AddWithValue(pid);
            if ((long)(await inspect.ExecuteScalarAsync())! == 1) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("The insert did not wait for the lock.");
    }
}
