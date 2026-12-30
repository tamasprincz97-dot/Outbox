using System.Runtime.ExceptionServices;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// The recipes of "Retrying with the Npgsql writer" in docs/guide.md, with CommitWithInsert. A proxy cuts the first
// attempt's connection while its insert waits for a table lock, so its COMMIT is already on the server. The first
// transaction then commits or is rolled back while the recipe checks or retries. Each case must end with the business
// write done once and one event row, and no exception.
public abstract class NpgsqlRetryTests(LayoutDatabases databases, OutboxStorageLayout layout)
    : LayoutDbTestBase(databases, layout), IAsyncLifetime
{
    public enum Outcome { CommitsLater, RolledBack }

    public static TheoryData<string, Outcome> Cases() => new()
    {
        { "array", Outcome.CommitsLater }, { "array", Outcome.RolledBack },
        { "batch", Outcome.CommitsLater }, { "batch", Outcome.RolledBack },
    };

    public async Task InitializeAsync()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var create = source.CreateCommand("""
            CREATE TABLE IF NOT EXISTS orders (id uuid PRIMARY KEY, customer text NOT NULL);
            CREATE TABLE IF NOT EXISTS stock (product text PRIMARY KEY, quantity int NOT NULL);
            """);
        await create.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task BusinessKey_SavesOnce(string writer, Outcome outcome)
    {
        var (orderId, messageId) = (Guid.CreateVersion7(), OutboxMessageIds.New());

        // The second attempt's insert waits for the first transaction, which holds the same order id.
        await await LoseTheFirstConnectionAsync(writer, outcome, "wait_event = 'transactionid'",
            (_, provider) => PlaceOrderAsync(provider, orderId, "retry", messageId, CancellationToken.None));

        Assert.Equal((1L, 1L), (await CountAsync("SELECT count(*) FROM orders WHERE id = $1", orderId),
            await CountAsync($"SELECT count(*) FROM {Tables.State} WHERE id = $1", messageId)));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TransactionStatus_SavesOnce(string writer, Outcome outcome)
    {
        var (product, messageId) = (await StockAsync(), OutboxMessageIds.New());

        // The check has asked while the first transaction could not end, so it read "in progress". A check that retried
        // instead would be seen waiting for the first transaction's row lock.
        await await LoseTheFirstConnectionAsync(writer, outcome,
            "(query LIKE '%pg_xact_status%' OR wait_event = 'transactionid')",
            (source, provider) => TakeFromStockAsync(source, provider, product, 1, messageId, CancellationToken.None));

        Assert.Equal((9L, 1L), (await CountAsync("SELECT quantity FROM stock WHERE product = $1", product),
            await CountAsync($"SELECT count(*) FROM {Tables.State} WHERE id = $1", messageId)));
    }

    // After the cut the proxy refuses connections for a moment, as during a restart or a failover. Both recipes must wait
    // and ask again instead of giving up while the first transaction can still commit.
    [Theory]
    [InlineData("array")]
    [InlineData("batch")]
    public async Task ServerUnreachableForAMoment_SavesOnce(string writer)
    {
        var refuseFor = TimeSpan.FromMilliseconds(500);
        var (orderId, orderMessageId) = (Guid.CreateVersion7(), OutboxMessageIds.New());
        await await LoseTheFirstConnectionAsync(writer, Outcome.CommitsLater, "wait_event = 'transactionid'",
            (_, provider) => PlaceOrderAsync(provider, orderId, "retry", orderMessageId, CancellationToken.None),
            refuseFor);
        var (product, stockMessageId) = (await StockAsync(), OutboxMessageIds.New());
        await await LoseTheFirstConnectionAsync(writer, Outcome.CommitsLater,
            "(query LIKE '%pg_xact_status%' OR wait_event = 'transactionid')",
            (source, provider) => TakeFromStockAsync(source, provider, product, 1, stockMessageId, CancellationToken.None),
            refuseFor);

        Assert.Equal((1L, 1L, 9L, 1L), (await CountAsync("SELECT count(*) FROM orders WHERE id = $1", orderId),
            await CountAsync($"SELECT count(*) FROM {Tables.State} WHERE id = $1", orderMessageId),
            await CountAsync("SELECT quantity FROM stock WHERE product = $1", product),
            await CountAsync($"SELECT count(*) FROM {Tables.State} WHERE id = $1", stockMessageId)));
    }

    // The first attempt ended with OutboxCommitUnknownException, and the token is canceled while the recipe retries or checks.
    // The caller must get the unknown outcome, not a cancellation, which would say that nothing is stored (Q10).
    [Theory]
    [InlineData("array")]
    [InlineData("batch")]
    public async Task CanceledAfterAnUnknownAttempt_ThrowsTheUnknownOutcome(string writer)
    {
        using var placeCancel = new CancellationTokenSource();
        var (orderId, orderMessageId) = (Guid.CreateVersion7(), OutboxMessageIds.New());
        var place = await LoseTheFirstConnectionAsync(writer, Outcome.CommitsLater, "wait_event = 'transactionid'",
            (_, provider) => PlaceOrderAsync(provider, orderId, "retry", orderMessageId, placeCancel.Token),
            afterRetry: placeCancel.Cancel);
        await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => place);

        using var takeCancel = new CancellationTokenSource();
        var (product, stockMessageId) = (await StockAsync(), OutboxMessageIds.New());
        var take = await LoseTheFirstConnectionAsync(writer, Outcome.CommitsLater, "query LIKE '%pg_xact_status%'",
            (source, provider) => TakeFromStockAsync(source, provider, product, 1, stockMessageId, takeCancel.Token),
            afterRetry: takeCancel.Cancel);
        await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => take);

        // Both first attempts commit once the lock is released, which can be after the recipes have thrown.
        Assert.Equal((1L, 1L), (await WaitForCountAsync($"SELECT count(*) FROM {Tables.State} WHERE id = $1", orderMessageId),
            await WaitForCountAsync($"SELECT count(*) FROM {Tables.State} WHERE id = $1", stockMessageId)));
        Assert.Equal((1L, 9L), (await CountAsync("SELECT count(*) FROM orders WHERE id = $1", orderId),
            await CountAsync("SELECT quantity FROM stock WHERE product = $1", product)));
    }

    private async Task<long> WaitForCountAsync(string sql, Guid key)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await CountAsync(sql, key) == 1) return 1;
            await Task.Delay(50);
        }
        return await CountAsync(sql, key);
    }

    // An UPDATE that matches no row must not commit an event.
    [Fact]
    public async Task TransactionStatus_UnknownProduct_ThrowsAndStoresNoEvent()
    {
        var messageId = OutboxMessageIds.New();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System,
            commitWithInsert: true, layout: Layout, schema: TestSchema.Current);

        await Assert.ThrowsAsync<InvalidOperationException>(() => TakeFromStockAsync(source, provider,
            $"product-{Guid.NewGuid()}", 1, messageId, CancellationToken.None));
        Assert.Equal(0L, await CountAsync($"SELECT count(*) FROM {Tables.State} WHERE id = $1", messageId));
    }

    // Without the check the second attempt takes the stock again. Only the event's reused id stops it here, and the caller
    // fails although the first attempt saved everything; under a completion mode that deletes published rows, that id
    // may be gone and both attempts would be saved.
    [Theory]
    [InlineData("array")]
    [InlineData("batch")]
    public async Task WithoutTheCheck_TheRetryRepeatsTheBusinessWrite(string writer)
    {
        var (product, messageId) = (await StockAsync(), OutboxMessageIds.New());

        var run = await LoseTheFirstConnectionAsync(writer, Outcome.CommitsLater, "wait_event = 'transactionid'",
            (_, provider) => TakeFromStockWithoutTheCheckAsync(provider, product, 1, messageId, CancellationToken.None));

        var error = await Assert.ThrowsAsync<PostgresException>(() => run);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.Equal(9L, await CountAsync("SELECT quantity FROM stock WHERE product = $1", product));
    }

    // The business key recipe of the guide.
    private static async Task PlaceOrderAsync(IOutboxUnitOfWorkProvider provider, Guid orderId, string customer,
        Guid messageId, CancellationToken ct)
    {
        OutboxCommitUnknownException? unknown = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // A restart or a failover takes a while; the next attempt is the check.
                if (attempt > 1)
                    await Task.Delay(TimeSpan.FromSeconds(attempt - 1), ct);
                await using var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync(ct);
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO orders (id, customer) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING",
                    unit.Connection, unit.Transaction);
                insert.Parameters.AddWithValue(orderId);
                insert.Parameters.AddWithValue(customer);
                // No row: an earlier attempt saved the order and its event. While that attempt still runs, the insert
                // waits for it.
                if (await insert.ExecuteNonQueryAsync(ct) == 0)
                    return;
                unknown = null; // A row: no earlier attempt saved anything.
                unit.AddOutboxMessage(Event(messageId, customer));
                await unit.CommitAsync(ct);
                return;
            }
            // A lost answer to the library's own COMMIT arrives as OutboxCommitUnknownException (A6).
            catch (OutboxCommitUnknownException e) when (attempt < 3) { unknown = e; }
            catch (NpgsqlException e) when (e.IsTransient && attempt < 3) { }
            // A later cancellation or error must not hide that an earlier attempt may have saved the order.
            catch (Exception e) when (unknown is not null && e is not OutboxCommitUnknownException)
            {
                ExceptionDispatchInfo.Throw(unknown);
            }
        }
    }

    // The transaction status recipe of the guide.
    private static async Task TakeFromStockAsync(NpgsqlDataSource dataSource, IOutboxUnitOfWorkProvider provider,
        string product, int quantity, Guid messageId, CancellationToken ct)
    {
        OutboxCommitUnknownException? unknown = null;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                string? transactionId = null;
                try
                {
                    // A restart or a failover takes a while.
                    if (attempt > 1)
                        await Task.Delay(TimeSpan.FromSeconds(attempt - 1), ct);
                    await using var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync(ct);
                    // RETURNING reads the transaction id in the business statement's round trip.
                    await using var take = new NpgsqlCommand(
                        "UPDATE stock SET quantity = quantity - $2 WHERE product = $1 RETURNING pg_current_xact_id()::text",
                        unit.Connection, unit.Transaction);
                    take.Parameters.AddWithValue(product);
                    take.Parameters.AddWithValue(quantity);
                    // No row: nothing was taken, so no event either.
                    transactionId = (string?)await take.ExecuteScalarAsync(ct)
                        ?? throw new InvalidOperationException($"No stock row for {product}.");
                    unit.AddOutboxMessage(Event(messageId, product));
                    await unit.CommitAsync(ct);
                    return;
                }
                catch (Exception e) when (e is OutboxCommitUnknownException or NpgsqlException { IsTransient: true })
                {
                    unknown = e as OutboxCommitUnknownException;
                    // Asked after the last attempt too: its COMMIT may have reached the server.
                    if (await CommittedAsync(dataSource, transactionId, ct))
                        return;
                    unknown = null; // "aborted", or the attempt failed before its COMMIT: it stored nothing.
                    if (attempt == 3)
                        throw;
                }
            }
        }
        // A cancellation or an error of the check must not hide that the attempt may have stored the event.
        catch (Exception e) when (unknown is not null && e != unknown)
        {
            ExceptionDispatchInfo.Throw(unknown);
        }
    }

    // The check of the guide: asks on a new connection how the attempt ended.
    private static async Task<bool> CommittedAsync(NpgsqlDataSource dataSource, string? transactionId, CancellationToken ct)
    {
        if (transactionId is null)
            return false; // The attempt failed before it read the id, so before its COMMIT was sent.
        for (var check = 0; check < 100; check++)
        {
            try
            {
                await using var status = dataSource.CreateCommand("SELECT pg_xact_status($1::xid8)");
                status.Parameters.AddWithValue(transactionId);
                switch (await status.ExecuteScalarAsync(ct) as string)
                {
                    case "committed":
                        return true;
                    case "aborted":
                        return false;
                    case null:
                        throw new InvalidOperationException($"The outcome of transaction {transactionId} is unknown.");
                }
                // "in progress": with CommitWithInsert the server can still be running it, waiting for a lock.
            }
            catch (NpgsqlException e) when (e.IsTransient)
            {
                // The server cannot be reached yet: ask again.
            }
            await Task.Delay(100, ct);
        }
        throw new TimeoutException($"The outcome of transaction {transactionId} was still unknown after 10 s.");
    }

    // TakeFromStockAsync with the check left out.
    private static async Task TakeFromStockWithoutTheCheckAsync(IOutboxUnitOfWorkProvider provider, string product,
        int quantity, Guid messageId, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var unit = (INpgsqlOutboxUnitOfWork)await provider.CreateUnitOfWorkAsync(ct);
                await using var take = new NpgsqlCommand("UPDATE stock SET quantity = quantity - $2 WHERE product = $1",
                    unit.Connection, unit.Transaction);
                take.Parameters.AddWithValue(product);
                take.Parameters.AddWithValue(quantity);
                await take.ExecuteNonQueryAsync(ct);
                unit.AddOutboxMessage(Event(messageId, product));
                await unit.CommitAsync(ct);
                return;
            }
            // A lost answer to the library's own COMMIT arrives as OutboxCommitUnknownException (A6).
            catch (Exception e) when (e is OutboxCommitUnknownException or NpgsqlException { IsTransient: true } && attempt < 3)
            {
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="recipe"/> through a proxy and cuts its first connection while the outbox insert waits for a
    /// table lock. Once a session matches <paramref name="retryWaits"/>, the first transaction is let commit or is
    /// rolled back. <paramref name="afterRetry"/> runs once the session matched. Returns the recipe's task.
    /// </summary>
    private async Task<Task> LoseTheFirstConnectionAsync(string writer, Outcome outcome, string retryWaits,
        Func<NpgsqlDataSource, IOutboxUnitOfWorkProvider, Task> recipe, TimeSpan refuseFor = default, Action? afterRetry = null)
    {
        var server = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(server.Host!, server.Port);
        var throughProxy = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
        {
            Host = "127.0.0.1", Port = proxy.Port, MaxPoolSize = 1,
        };
        await using var writers = NpgsqlDataSource.Create(throughProxy.ConnectionString);
        var provider = new NpgsqlOutboxUnitOfWorkProvider(writers, TestDataFactory.JsonOutboxSerializer, TimeProvider.System,
            writerMode: writer == "array" ? OutboxWriterMode.Array : OutboxWriterMode.Batch, commitWithInsert: true,
            layout: Layout, schema: TestSchema.Current);
        // One connection, warmed first, so the insert is prepared and the blocked save sends insert and COMMIT together.
        await using (var warm = await provider.CreateUnitOfWorkAsync())
        {
            warm.AddOutboxMessage(Event(OutboxMessageIds.New(), "warm"));
            await warm.CommitAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var blocker = await source.OpenConnectionAsync();
        await using var blockTransaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"LOCK TABLE {Tables.FirstInsert} IN ACCESS EXCLUSIVE MODE", blocker,
            blockTransaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        var run = recipe(writers, provider);
        var first = await WaitForSessionAsync(source, run, "wait_event_type = 'Lock' AND wait_event = 'relation'");
        proxy.Cut(refuseFor);
        await WaitForSessionAsync(source, run, retryWaits);
        afterRetry?.Invoke();
        if (outcome == Outcome.RolledBack)
        {
            await using var terminate = source.CreateCommand($"SELECT pg_terminate_backend({first}, 5000)");
            await terminate.ExecuteNonQueryAsync();
        }
        await blockTransaction.RollbackAsync();
        await run.ContinueWith(static _ => { }, TaskScheduler.Default);
        return run;
    }

    private static async Task<int> WaitForSessionAsync(NpgsqlDataSource source, Task run, string condition)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (run.IsCompleted) await run; // Shows an early failure of the recipe instead of a timeout.
            await using var inspect = source.CreateCommand($"""
                SELECT pid FROM pg_stat_activity
                WHERE datname = current_database() AND pid <> pg_backend_pid() AND {condition} LIMIT 1
                """);
            if (await inspect.ExecuteScalarAsync() is int pid) return pid;
            await Task.Delay(10);
        }
        throw new TimeoutException($"No session matched {condition}.");
    }

    private async Task<string> StockAsync()
    {
        var product = $"product-{Guid.NewGuid()}";
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var insert = source.CreateCommand("INSERT INTO stock (product, quantity) VALUES ($1, 10)");
        insert.Parameters.AddWithValue(product);
        await insert.ExecuteNonQueryAsync();
        return product;
    }

    private async Task<long> CountAsync<T>(string sql, T key)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var count = source.CreateCommand(sql);
        count.Parameters.Add(new NpgsqlParameter<T> { TypedValue = key });
        return Convert.ToInt64(await count.ExecuteScalarAsync());
    }

    private static ProductAddedEvent Event(Guid id, string name) =>
        new() { Id = 1, Name = name, CreationDate = DateTime.UtcNow, OutboxMessageId = id };
}

[Collection(Name)]
public sealed class SingleTableNpgsqlRetryTests(LayoutDatabases databases)
    : NpgsqlRetryTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "NpgsqlRetryTests";
}

[Collection(SingleTableNpgsqlRetryTests.Name)]
public sealed class SplitNpgsqlRetryTests(LayoutDatabases databases)
    : NpgsqlRetryTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableNpgsqlRetryTests.Name)]
public sealed class NpgsqlRetryTestsCollection : ICollectionFixture<LayoutDatabases>;
