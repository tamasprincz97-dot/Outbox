using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

// UseCommitWithInsert: an insert-only SaveChanges outside a transaction runs as one batch without BEGIN and COMMIT.
// Each test owns its container (TestDbTestBase), so the trigger test may change data.products.
public sealed class EFCoreCommitWithInsertTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private FirstMicroserviceDbContext CreateContext(bool commitWithInsert, TransactionCounter counter,
        Action<NpgsqlDbContextOptionsBuilder>? npgsql = null, string? connectionString = null, IOutboxNotifier? notifier = null,
        params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(connectionString ?? TestDbContextFactory.ConnectionString, npgsql)
            .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .AddInterceptors(new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System,
                notifier: notifier), counter)
            .AddInterceptors(interceptors);
        if (commitWithInsert) builder.UseCommitWithInsert();
        return new FirstMicroserviceDbContext(builder.Options);
    }

    private async Task ResetAsync()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(TestLayout.Tables.Truncate + ", data.products CASCADE");
    }

    private static ProductAddedEvent Message(string name) => new()
    {
        Id = 1, Name = name, CreationDate = new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc),
        OutboxMessageId = OutboxMessageIds.New(),
    };

    private async Task<(int[] Products, Guid[] Events)> ReadStoredAsync()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        return (await context.Products.Select(p => p.Id).OrderBy(id => id).ToArrayAsync(),
            await context.OutboxMessages.Select(m => m.Id).OrderBy(id => id).ToArrayAsync());
    }

    private async Task AssertStoredAsync(int[] products, Guid[] events)
    {
        var stored = await ReadStoredAsync();
        Assert.Equal(products, stored.Products);
        Assert.Equal(events, stored.Events);
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            if (await condition()) return true;
            await Task.Delay(10);
        }
        return false;
    }

    private static ProductAddedEvent[] AddProductAndEvents(FirstMicroserviceDbContext context, int productId, int events)
    {
        context.Products.Add(new Product { Id = productId, Name = $"product-{productId}" });
        var messages = Enumerable.Range(0, events).Select(i => Message($"event-{i}")).ToArray();
        foreach (var message in messages) OutboxSaveChangesInterceptor.AddPendingMessage(context, message);
        return messages;
    }

    private static Guid[] Ids(IEnumerable<ProductAddedEvent> messages) =>
        messages.Select(m => m.OutboxMessageId).Order().ToArray();

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 5)]
    public async Task InsertOnlySave_StartsATransactionOnlyWithoutTheOption(bool commitWithInsert, int events)
    {
        await ResetAsync();
        var counter = new TransactionCounter();
        using var context = CreateContext(commitWithInsert, counter);
        var messages = AddProductAndEvents(context, 10, events);

        await context.SaveChangesAsync();

        Assert.Equal(commitWithInsert ? 0 : 1, counter.Started);
        var (products, stored) = await ReadStoredAsync();
        Assert.Equal([10], products);
        Assert.Equal(Ids(messages), stored);
    }

    // EF writes the products after the first outbox rows (under SingleTable the refused product 19 is the batch's last
    // statement), so events have been inserted when PostgreSQL refuses it; the batch's one implicit transaction takes them back.
    [Fact]
    public async Task RefusedRow_StoresNothing_ThenACorrectedSaveOnTheSameContextStoresTheEventsOnce()
    {
        await ResetAsync();
        using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Id = 19, Name = "existing" });
            await seed.SaveChangesAsync();
        }
        var counter = new TransactionCounter();
        var log = new CommandLog();
        using var context = CreateContext(true, counter, interceptors: log);
        var messages = AddProductAndEvents(context, 18, 3);
        var duplicate = new Product { Id = 19, Name = "duplicate" };
        context.Products.Add(duplicate);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(0, counter.Started);
        var sql = Assert.Single(log.Texts);
        Assert.True(sql.IndexOf(TestSchema.In("INSERT INTO outbox."), StringComparison.Ordinal)
            < sql.IndexOf("INSERT INTO data.products", StringComparison.Ordinal), sql);
        await AssertStoredAsync([19], []);

        context.Entry(duplicate).State = EntityState.Detached;
        await context.SaveChangesAsync();
        Assert.Equal(0, await context.SaveChangesAsync());
        await AssertStoredAsync([18, 19], Ids(messages));
    }

    // An event id that is already stored: PostgreSQL refuses an outbox row.
    [Fact]
    public async Task DuplicateEventId_StoresNothingOfTheSave()
    {
        await ResetAsync();
        var taken = Message("taken");
        using (var seed = CreateContext(false, new TransactionCounter()))
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(seed, taken);
            await seed.SaveChangesAsync();
        }
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter);
        AddProductAndEvents(context, 20, 2);
        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message("again") with { OutboxMessageId = taken.OutboxMessageId });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Equal(0, counter.Started);
        await AssertStoredAsync([], [taken.OutboxMessageId]);
    }

    // EF checks the row count of an UPDATE or DELETE after the batch. Without the insert-only check the batch would run
    // without a transaction, so product 30 and the event would already be committed when the conflict is reported: with
    // RequiresTransaction forced to false this test fails on the stored rows ([30] instead of none).
    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public async Task UpdateOrDeleteBesideInserts_UsesATransaction_AndAConflictStoresNothing(EntityState state)
    {
        await ResetAsync();
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter);
        AddProductAndEvents(context, 30, 1);
        context.Entry(new Product { Id = 404, Name = "missing" }).State = state;

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        await AssertStoredAsync([], []);
        Assert.Equal(1, counter.Started);
    }

    // Product 45 conflicts with a stored row. With two commands per batch it is not in the first batch.
    [Fact]
    public async Task MoreCommandsThanOneBatch_ALaterBatchFails_StoresNothing()
    {
        await ResetAsync();
        using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Id = 45, Name = "existing" });
            await seed.SaveChangesAsync();
        }
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter, npgsql => npgsql.MaxBatchSize(2));
        AddProductAndEvents(context, 41, 2);
        foreach (var id in new[] { 42, 43, 44, 45 }) context.Products.Add(new Product { Id = id, Name = "batch" });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Equal(1, counter.Started);
        await AssertStoredAsync([45], []);
    }

    public enum Enclosing { ExplicitTransaction, TransactionScope, AlwaysAutoTransaction }

    // The save runs inside the caller's transaction, so a rollback takes it back; Always begins EF's own one.
    [Theory]
    [InlineData(Enclosing.ExplicitTransaction)]
    [InlineData(Enclosing.TransactionScope)]
    [InlineData(Enclosing.AlwaysAutoTransaction)]
    public async Task EnclosingTransaction_BehavesAsWithoutTheOption(Enclosing enclosing)
    {
        await ResetAsync();
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter);
        var messages = AddProductAndEvents(context, 50, 2);
        switch (enclosing)
        {
            case Enclosing.ExplicitTransaction:
                await using (var transaction = await context.Database.BeginTransactionAsync())
                {
                    await context.SaveChangesAsync();
                    await transaction.RollbackAsync();
                }
                Assert.Equal(1, counter.Started);
                await AssertStoredAsync([], []);
                break;
            case Enclosing.TransactionScope:
                using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                    await context.SaveChangesAsync();
                Assert.Equal(0, counter.Started);
                await AssertStoredAsync([], []);
                break;
            default:
                context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
                await context.SaveChangesAsync();
                Assert.Equal(1, counter.Started);
                await AssertStoredAsync([50], Ids(messages));
                break;
        }
    }

    // A retrying strategy would repeat a batch whose outcome a lost connection left unknown, so EF's transaction stays:
    // for the save's own strategy and for a caller's strategy around the save.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryingStrategy_KeepsEFsTransaction(bool callerStrategy)
    {
        await ResetAsync();
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter, npgsql => npgsql.EnableRetryOnFailure());
        var messages = AddProductAndEvents(context, 60, 1);

        if (callerStrategy)
            await context.Database.CreateExecutionStrategy().ExecuteAsync(() => context.SaveChangesAsync());
        else
            await context.SaveChangesAsync();

        Assert.Equal(1, counter.Started);
        await AssertStoredAsync([60], Ids(messages));
    }

    // A strategy that does not derive from EF's ExecutionStrategy never sets ExecutionStrategy.Current, so only the
    // context's own strategy tells the factory that it retries.
    [Fact]
    public async Task RetryingStrategyOfItsOwnType_KeepsEFsTransaction()
    {
        await ResetAsync();
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter,
            npgsql => npgsql.ExecutionStrategy(dependencies => new PassThroughRetryingStrategy(dependencies)));
        var messages = AddProductAndEvents(context, 61, 1);

        await context.SaveChangesAsync();

        Assert.Equal(1, counter.Started);
        await AssertStoredAsync([61], Ids(messages));
    }

    // A lone UPDATE or DELETE runs without a transaction today; the option leaves Npgsql's decision for it unchanged.
    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public async Task LoneUpdateOrDelete_StartsNoTransaction(EntityState state)
    {
        await ResetAsync();
        using (var seed = TestDbContextFactory.CreateDbContext())
        {
            seed.Products.Add(new Product { Id = 65, Name = "existing" });
            await seed.SaveChangesAsync();
        }
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter);
        context.Entry(new Product { Id = 65, Name = "changed" }).State = state;

        await context.SaveChangesAsync();

        Assert.Equal(0, counter.Started);
        await AssertStoredAsync(state == EntityState.Deleted ? [] : [65], []);
    }

    [Fact]
    public async Task Notifier_IsSignalledOnce_AfterTheRowsAreVisibleToAnotherConnection()
    {
        await ResetAsync();
        var notifier = new CountingNotifier(TestDbContextFactory.ConnectionString, TestLayout.Tables.FirstInsert);
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter, notifier: notifier);
        AddProductAndEvents(context, 70, 3);

        await context.SaveChangesAsync();

        Assert.Equal(0, counter.Started);
        Assert.Equal([3L], notifier.VisibleRowsAtSignal);
    }

    // The batch carries its own commit, so the server commits it when the lock is released although the client is gone;
    // with EF's transaction the server waits for COMMIT, finds the connection closed and rolls back. Under the option a
    // lost connection leaves the outcome unknown from the moment the batch is sent, not only while COMMIT is answered.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLostWhileTheBatchWaitsForALock_CallerFails_TheRowsCommitOnlyWithTheOption(bool commitWithInsert)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var server = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        // ! The container's connection string names its host.
        await using var proxy = PausableTcpProxy.Start(server.Host!, server.Port);
        const string application = "commit-with-insert-lost";
        var throughProxy = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
        {
            Host = "127.0.0.1", Port = proxy.Port, MaxPoolSize = 1, ApplicationName = application,
        }.ConnectionString;
        using var context = CreateContext(commitWithInsert, new TransactionCounter(), connectionString: throughProxy);
        context.Products.Add(new Product { Id = 80, Name = "warm" });
        await context.SaveChangesAsync();

        await using var blocker = await source.OpenConnectionAsync();
        await using var blockTransaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("LOCK TABLE data.products IN ACCESS EXCLUSIVE MODE", blocker, blockTransaction))
            await command.ExecuteNonQueryAsync();
        var messages = AddProductAndEvents(context, 81, 2);
        var save = context.SaveChangesAsync();
        Assert.True(await UntilAsync(() => ScalarAsync<bool>(source, $"""
            SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name = '{application}' AND wait_event_type = 'Lock')
            """)), "The insert did not reach the lock.");

        await proxy.DisposeAsync();
        // Npgsql's default strategy reports the lost connection as a likely transient failure.
        Assert.IsType<DbUpdateException>((await Assert.ThrowsAsync<InvalidOperationException>(() => save)).InnerException);
        await blockTransaction.RollbackAsync();
        Assert.True(await UntilAsync(async () => !await ScalarAsync<bool>(source, $"""
            SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name = '{application}')
            """)), "The proxied backend did not end.");

        var (products, events) = await ReadStoredAsync();
        Assert.Equal(commitWithInsert ? [80, 81] : [80], products);
        Assert.Equal(commitWithInsert ? Ids(messages) : [], events);
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        // ! The queries return one non-null value.
        return (T)(await command.ExecuteScalarAsync())!;
    }

    // A nested save whose event cannot be built (an id older than 2020) blocks the context; the application swallows the
    // failure. The outer save is still insert-only and runs without a transaction, and PostgreSQL refuses its empty row.
    [Fact]
    public async Task BlockedContext_OuterInsertOnlySave_StoresNothing()
    {
        await ResetAsync();
        var nested = new SaveInSavingChanges();
        var counter = new TransactionCounter();
        using var context = CreateContext(true, counter, interceptors: nested);
        Exception? nestedError = null;
        nested.Run = async () =>
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context,
                Message("bad") with { OutboxMessageId = new Guid("00000000-0000-7000-8000-000000000001") });
            try { await context.SaveChangesAsync(); }
            catch (Exception ex) { nestedError = ex; }
        };
        AddProductAndEvents(context, 90, 1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());

        Assert.Contains("without an outbox row", error.Message, StringComparison.Ordinal);
        Assert.IsType<ArgumentException>(nestedError);
        Assert.Equal(0, counter.Started);
        await AssertStoredAsync([], []);
    }

    // A known limit: EF reports an insert that a BEFORE INSERT trigger dropped as a concurrency error after the batch. With
    // EF's transaction that rolls the save back; under the option the other rows are already committed. The interceptor
    // still keeps the events, so the next save on the same context writes them once without the option and fails with a
    // unique violation with it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TriggerThatDropsARow_RollsBackOnlyWithoutTheOption(bool commitWithInsert)
    {
        await ResetAsync();
        using var admin = TestDbContextFactory.CreateDbContext();
        await admin.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION data.drop_product() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN IF NEW.name = 'dropped' THEN RETURN NULL; END IF; RETURN NEW; END $$;
            CREATE TRIGGER drop_product BEFORE INSERT ON data.products FOR EACH ROW EXECUTE FUNCTION data.drop_product();
            """);
        try
        {
            using var context = CreateContext(commitWithInsert, new TransactionCounter());
            var messages = AddProductAndEvents(context, 100, 1);
            var dropped = new Product { Id = 101, Name = "dropped" };
            context.Products.Add(dropped);

            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

            var (products, events) = await ReadStoredAsync();
            Assert.Equal(commitWithInsert ? [100] : [], products);
            Assert.Equal(commitWithInsert ? Ids(messages) : [], events);

            context.Entry(dropped).State = EntityState.Detached;
            if (commitWithInsert)
            {
                var again = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
                Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(again.InnerException).SqlState);
            }
            else
            {
                await context.SaveChangesAsync();
            }
            await AssertStoredAsync([100], Ids(messages));
        }
        finally
        {
            await admin.Database.ExecuteSqlRawAsync("DROP TRIGGER drop_product ON data.products; DROP FUNCTION data.drop_product()");
        }
    }

    // PostgreSQL has committed the batch at its Sync, before EF reads the results, so any error raised while EF reads them
    // fails the save after the commit; here an application command interceptor throws once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandInterceptorThrowsAfterTheBatch_TheRowsCommitOnlyWithTheOption(bool commitWithInsert)
    {
        await ResetAsync();
        using var context = CreateContext(commitWithInsert, new TransactionCounter(), interceptors: new ThrowAfterReader());
        var messages = AddProductAndEvents(context, 110, 1);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        await AssertStoredAsync(commitWithInsert ? [110] : [], commitWithInsert ? Ids(messages) : []);
    }

    public sealed class TransactionCounter : DbTransactionInterceptor
    {
        public int Started { get; private set; }

        public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData,
            DbTransaction result)
        {
            Started++;
            return result;
        }

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CommandLog : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ThrowAfterReader : DbCommandInterceptor
    {
        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Thrown after the batch ran.");
    }

    /// <summary>Retries on failure without deriving from EF's <see cref="ExecutionStrategy"/>; runs each operation once.</summary>
    private sealed class PassThroughRetryingStrategy(ExecutionStrategyDependencies dependencies) : IExecutionStrategy
    {
        public bool RetriesOnFailure => true;

        public TResult Execute<TState, TResult>(TState state, Func<DbContext, TState, TResult> operation,
            Func<DbContext, TState, ExecutionResult<TResult>>? verifySucceeded) =>
            operation(dependencies.CurrentContext.Context, state);

        public Task<TResult> ExecuteAsync<TState, TResult>(TState state,
            Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
            Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
            CancellationToken cancellationToken = default) =>
            operation(dependencies.CurrentContext.Context, state, cancellationToken);
    }

    /// <summary>Counts the outbox rows another connection sees at each signal.</summary>
    private sealed class CountingNotifier(string connectionString, string table) : IOutboxNotifier
    {
        public List<long> VisibleRowsAtSignal { get; } = [];

        public void SignalNewMessages()
        {
            using var connection = new NpgsqlConnection(connectionString);
            connection.Open();
            using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
            // ! count(*) is never null.
            VisibleRowsAtSignal.Add((long)command.ExecuteScalar()!);
        }

        public ValueTask WaitAsync(CancellationToken ct) => ValueTask.CompletedTask;
    }

    /// <summary>Runs <see cref="Run"/> once, in the first save that reaches it.</summary>
    private sealed class SaveInSavingChanges : SaveChangesInterceptor
    {
        private bool _invoked;
        public Func<Task> Run { get; set; } = () => Task.CompletedTask;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_invoked)
            {
                _invoked = true;
                await Run();
            }
            return result;
        }
    }
}
