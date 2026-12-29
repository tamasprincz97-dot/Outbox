using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Testcontainers.PostgreSql;
using Xunit;
using CountingNotifier = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.CountingNotifier;
using WriterEvent = Princz.Outbox.Test.TestCases.NpgsqlOutboxWriterTests.WriterEvent;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A server that waits 100 ms inside each COMMIT, after the commit record is written and before it is flushed. A cancellation
/// in that moment waits for the end of the COMMIT and then arrives as 57014, beside a stored transaction. PostgreSQL 17 shows
/// no wait event for that wait, so the test cannot see it and cancels after a fixed time. fsync and
/// synchronous_commit are given because the container's default turns them off, and commit_delay needs fsync. The logged
/// statement duration makes the server look at the pending cancellation after the COMMIT; without it the cancellation only
/// shortened the wait, and every COMMIT succeeded.
/// </summary>
public sealed class CommitDelayDatabases : LayoutDatabases
{
    protected override PostgreSqlBuilder Configure(PostgreSqlBuilder builder) => builder.WithCommand(
        "-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "commit_delay=100000", "-c", "commit_siblings=0",
        "-c", "log_min_duration_statement=0");
}

// The late 57014 of Q10: PostgreSQL has stored the COMMIT and then answers 57014. The outcome is unknown, and here the event is
// stored.
public sealed class LateQueryCanceledTests(CommitDelayDatabases databases) : IClassFixture<CommitDelayDatabases>
{
    static LateQueryCanceledTests() => MessageTypeHelper.Add(9871, typeof(WriterEvent));

    public static TheoryData<OutboxStorageLayout, string> Cases() => new()
    {
        { OutboxStorageLayout.SingleTable, "array" }, { OutboxStorageLayout.SingleTable, "batch" },
        { OutboxStorageLayout.SingleTable, "outbox" },
        { OutboxStorageLayout.Split, "array" }, { OutboxStorageLayout.Split, "batch" }, { OutboxStorageLayout.Split, "outbox" },
    };

    // array and batch: a unit of work with CommitWithInsert, so the insert and the COMMIT travel together. outbox: the separate
    // COMMIT of outbox.CommitAsync.
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CanceledAfterTheCommitWasStored_IsUnknown_AndTheEventIsStored(OutboxStorageLayout layout, string commit)
    {
        await using var source = NpgsqlDataSource.Create(databases.Factory(layout).ConnectionString);
        var notifier = new CountingNotifier();
        await using var canceler = await source.OpenConnectionAsync();
        await using (var settings = new NpgsqlCommand(
            "SELECT current_setting('fsync') || current_setting('synchronous_commit') || current_setting('commit_delay')", canceler))
        {
            Assert.Equal("onon100000", await settings.ExecuteScalarAsync());
        }
        // The cancellation is sent 40 ms after the commit started. Under load it can miss the 100 ms window: too early, it
        // is a certain failure that stored nothing, too late, the COMMIT succeeds. The test then tries again.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var message = new WriterEvent(OutboxMessageIds.New(), null, "late");
            var (run, pid, end) = await StartAsync(source, layout, commit, message, notifier);
            try
            {
                await Task.Delay(40);
                await using (var cancel = new NpgsqlCommand("SELECT pg_cancel_backend($1)", canceler))
                {
                    cancel.Parameters.AddWithValue(pid);
                    await cancel.ExecuteNonQueryAsync();
                }
                await run;
            }
            catch (OutboxCommitUnknownException ex)
            {
                var postgres = Assert.IsType<PostgresException>(ex.InnerException as PostgresException ?? ex.InnerException?.InnerException);
                Assert.Equal(PostgresErrorCodes.QueryCanceled, postgres.SqlState);
                Assert.Equal(1L, await CountAsync(source, layout, message.OutboxMessageId));
                return;
            }
            catch (Exception ex) when (ex is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled }
                                           or OperationCanceledException)
            {
                // Canceled before the COMMIT ran.
                Assert.Equal(0L, await CountAsync(source, layout, message.OutboxMessageId));
            }
            finally { await end.DisposeAsync(); }
        }
        Assert.Fail("No cancellation arrived while the COMMIT was being stored.");
    }

    private static async Task<(Task Run, int Pid, IAsyncDisposable End)> StartAsync(NpgsqlDataSource source, OutboxStorageLayout layout,
        string commit, WriterEvent message, CountingNotifier notifier)
    {
        if (commit == "outbox")
        {
            var outbox = new OutboxService(new NpgsqlOutboxWriter(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, notifier, layout, schema: TestSchema.Current));
            var connection = await source.OpenConnectionAsync();
            var transaction = await connection.BeginTransactionAsync();
            await outbox.For(connection, transaction).InsertAsync(message);
            return (outbox.CommitAsync(connection, transaction).AsTask(), connection.ProcessID, connection);
        }
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, notifier,
            writerMode: commit == "array" ? OutboxWriterMode.Array : OutboxWriterMode.Batch, commitWithInsert: true, layout: layout, schema: TestSchema.Current);
        var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync();
        unit.AddOutboxMessage(message);
        var pid = unit.Connection.ProcessID;
        return (unit.CommitAsync().AsTask(), pid, unit);
    }

    private static async Task<long> CountAsync(NpgsqlDataSource source, OutboxStorageLayout layout, Guid id)
    {
        await using var count = source.CreateCommand($"SELECT count(*) FROM {OutboxTestTables.For(layout).State} WHERE id = $1");
        count.Parameters.AddWithValue(id);
        return (long)(await count.ExecuteScalarAsync())!;
    }
}
