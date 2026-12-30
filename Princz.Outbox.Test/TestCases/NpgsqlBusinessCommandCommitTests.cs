using System.Data;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Princz.Outbox.Serialization.MessagePack;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The Array unit's commit that sends one business command in the insert's batch. It must commit only when the command
/// affected the expected rows, and roll the business write back with a failed insert. Runs on the layout
/// OUTBOX_TEST_LAYOUT selects.
/// </summary>
public sealed class NpgsqlBusinessCommandCommitTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    private static OutboxTestTables Tables => TestLayout.Tables;

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(9601, typeof(OutboxWriterPerformanceContractTests.SelectorEvent));
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var create = source.CreateCommand(
            "CREATE TABLE IF NOT EXISTS accounts (id uuid PRIMARY KEY, balance int NOT NULL, version int NOT NULL)");
        await create.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // A stale version matches no row, where one is expected; an up-to-date one matches one row, where none is expected.
    [Theory]
    [InlineData(1, false, true)]
    [InlineData(0, false, false)]
    [InlineData(1, true, true)]
    public async Task RowCountMismatch_ThrowsAndStoresNothing(int messages, bool commitWithInsert, bool stale)
    {
        var account = await AccountAsync();
        var ids = Enumerable.Range(0, messages).Select(_ => OutboxMessageIds.New()).ToArray();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new CountingNotifier();
        var provider = Provider(source, notifier, commitWithInsert);
        var (version, expected) = stale ? (5, 1) : (0, 0);

        await using (var unit = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            foreach (var id in ids) unit.AddOutboxMessage(Product(id));
            var error = await Assert.ThrowsAsync<DBConcurrencyException>(
                () => unit.CommitAsync(Deposit(account, 10, version), expected).AsTask());
            Assert.Contains($"affected {(stale ? 0 : 1)} row(s), not the {expected} expected", error.Message);
        }

        Assert.Equal((0, 0), await AccountStateAsync(account));
        Assert.Equal(0L, await CountEventsAsync(ids));
        Assert.Equal(0, notifier.Calls);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("one")]
    [InlineData("two formats")]
    public async Task RowCountMatches_CommitsTheUpdateAndTheEvents(string events)
    {
        var account = await AccountAsync();
        IOutboxEvent[] messages = events switch
        {
            "none" => [],
            "one" => [Product(OutboxMessageIds.New())],
            _ => [Product(OutboxMessageIds.New()), new OutboxWriterPerformanceContractTests.SelectorEvent(OutboxMessageIds.New(), 1)],
        };
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new CountingNotifier();
        var provider = Provider(source, notifier);

        await using (var unit = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            foreach (var message in messages)
            {
                if (message is ProductAddedEvent product) unit.AddOutboxMessage(product);
                else unit.AddOutboxMessage((OutboxWriterPerformanceContractTests.SelectorEvent)message);
            }
            await unit.CommitAsync(Deposit(account, 10, 0), 1);
        }

        var ids = messages.Select(m => m.OutboxMessageId).ToArray();
        Assert.Equal((10, 1), await AccountStateAsync(account));
        Assert.Equal(messages.Length, await CountEventsAsync(ids));
        Assert.Equal(messages.Length == 0 ? 0 : 1, notifier.Calls);
        await using var formats = source.CreateCommand($"SELECT DISTINCT content_format FROM {Tables.FirstInsert} WHERE id = ANY($1) ORDER BY 1");
        formats.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        await using var reader = await formats.ExecuteReaderAsync();
        var stored = new List<short>();
        while (await reader.ReadAsync()) stored.Add(reader.GetInt16(0));
        short[] expected = events switch
        {
            "none" => [],
            "one" => [(short)OutboxContentFormat.Json],
            _ => [(short)OutboxContentFormat.Json, (short)OutboxContentFormat.MessagePack],
        };
        Assert.Equal(expected, stored);
    }

    [Fact]
    public async Task InsertFails_RollsBackTheBusinessWrite()
    {
        var account = await AccountAsync();
        var id = OutboxMessageIds.New();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var provider = Provider(source);
        await using (var first = await provider.CreateUnitOfWorkAsync())
        {
            first.AddOutboxMessage(Product(id));
            await first.CommitAsync();
        }

        await using (var unit = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            unit.AddOutboxMessage(Product(id));
            var error = await Assert.ThrowsAsync<PostgresException>(() => unit.CommitAsync(Deposit(account, 10, 0), 1).AsTask());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        }

        Assert.Equal((0, 0), await AccountStateAsync(account));
    }

    /// <summary>
    /// A command that returns rows ends the first read before the insert's result arrives. A timeout of the insert must
    /// still fail the commit: PostgreSQL answers COMMIT on the aborted transaction with a rollback that Npgsql does not report.
    /// </summary>
    [Fact]
    public async Task InsertTimesOutAfterACommandWithRows_ThrowsAndStoresNothing()
    {
        var account = await AccountAsync();
        var ids = new[] { OutboxMessageIds.New(), OutboxMessageIds.New() };
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1;Command Timeout=1");
        var notifier = new CountingNotifier();
        var provider = Provider(source, notifier);
        const string returning = "UPDATE accounts SET balance = balance + $2 WHERE id = $1 RETURNING balance";
        // Prepares both statements on the only connection: preparing the insert would wait for the lock below by itself.
        await using (var first = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            first.AddOutboxMessage(Product(ids[0]));
            await first.CommitAsync(Add(account, returning), 1);
        }

        await using (var locking = new NpgsqlConnection(TestDbContextFactory.ConnectionString))
        {
            await locking.OpenAsync();
            await using var transaction = await locking.BeginTransactionAsync();
            await using var share = new NpgsqlCommand($"LOCK TABLE {Tables.FirstInsert} IN SHARE MODE", locking, transaction);
            await share.ExecuteNonQueryAsync();
            await using var unit = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync();
            unit.AddOutboxMessage(Product(ids[1]));
            var error = await Assert.ThrowsAsync<NpgsqlException>(() => unit.CommitAsync(Add(account, returning), 1).AsTask());
            Assert.IsType<TimeoutException>(error.InnerException);
        }

        Assert.Equal((1, 0), await AccountStateAsync(account));
        Assert.Equal(1L, await CountEventsAsync(ids));
        Assert.Equal(1, notifier.Calls);
    }

    /// <summary>
    /// A caller may keep its command object across units, as in a retry loop. Prepared on one physical connection, a batch
    /// command keeps that connection's statement name, which names another statement on the next connection (here the
    /// bonus). The pooled insert buffer moves between the same two connections.
    /// </summary>
    [Fact]
    public async Task ReusedCommand_OnAnotherConnection_RunsItsOwnStatement()
    {
        var (account, other) = (await AccountAsync(), await AccountAsync());
        var ids = new[] { OutboxMessageIds.New(), OutboxMessageIds.New(), OutboxMessageIds.New() };
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=2");
        var provider = Provider(source);
        var deposit = Add(account, "UPDATE accounts SET balance = balance + $2 WHERE id = $1");
        var bonus = Add(other, "UPDATE accounts SET balance = balance + 100 * $2 WHERE id = $1");

        // Two units open at once hold the two physical connections. Each prepares its command first, as statement _p1.
        int second;
        await using (var a = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        await using (var b = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            Assert.NotEqual(a.Connection.ProcessID, b.Connection.ProcessID);
            second = b.Connection.ProcessID;
            b.AddOutboxMessage(Product(ids[0]));
            await b.CommitAsync(bonus, 1);
            a.AddOutboxMessage(Product(ids[1]));
            await a.CommitAsync(deposit, 1);
        }

        // The deposit again, on the second connection.
        await using (var c = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        await using (var d = (NpgsqlArrayOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync())
        {
            var unit = c.Connection.ProcessID == second ? c : d;
            unit.AddOutboxMessage(Product(ids[2]));
            await unit.CommitAsync(deposit, 1);
        }

        Assert.Equal((2, 0), await AccountStateAsync(account));
        Assert.Equal((100, 0), await AccountStateAsync(other));
        Assert.Equal(3L, await CountEventsAsync(ids));
    }

    private static NpgsqlOutboxUnitOfWorkProvider Provider(NpgsqlDataSource source, IOutboxNotifier? notifier = null,
        bool commitWithInsert = false) =>
        new(source, new OutboxSerializers(TestDataFactory.JsonOutboxSerializer,
                s => s.For<OutboxWriterPerformanceContractTests.SelectorEvent>(MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: false))),
            TimeProvider.System, notifier, commitWithInsert: commitWithInsert, layout: TestLayout.Current,
            schema: TestSchema.Current);

    // The optimistic update of the guide: adds the amount and moves the version on when the version still matches.
    private static NpgsqlBatchCommand Deposit(Guid account, int amount, int version) =>
        new("UPDATE accounts SET balance = balance + $2, version = version + 1 WHERE id = $1 AND version = $3")
        {
            Parameters =
            {
                new NpgsqlParameter<Guid> { TypedValue = account },
                new NpgsqlParameter<int> { TypedValue = amount },
                new NpgsqlParameter<int> { TypedValue = version },
            },
        };

    private static NpgsqlBatchCommand Add(Guid account, string sql) =>
        new(sql) { Parameters = { new NpgsqlParameter<Guid> { TypedValue = account }, new NpgsqlParameter<int> { TypedValue = 1 } } };

    private async Task<Guid> AccountAsync()
    {
        var id = Guid.CreateVersion7();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var insert = source.CreateCommand("INSERT INTO accounts (id, balance, version) VALUES ($1, 0, 0)");
        insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await insert.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<(int Balance, int Version)> AccountStateAsync(Guid account)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var select = source.CreateCommand("SELECT balance, version FROM accounts WHERE id = $1");
        select.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = account });
        await using var reader = await select.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private async Task<long> CountEventsAsync(Guid[] ids)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var count = source.CreateCommand($"SELECT count(*) FROM {Tables.State} WHERE id = ANY($1)");
        count.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private static ProductAddedEvent Product(Guid id) =>
        new() { Id = 1, Name = "deposit", CreationDate = DateTime.UtcNow, OutboxMessageId = id };

    private sealed class CountingNotifier : IOutboxNotifier
    {
        public int Calls { get; private set; }
        public ValueTask WaitAsync(CancellationToken ct) => throw new NotSupportedException();
        public void SignalNewMessages() => Calls++;
    }
}
