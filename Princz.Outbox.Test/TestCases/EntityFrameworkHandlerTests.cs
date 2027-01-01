using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Princz.Messaging;
using Princz.Messaging.EntityFrameworkCore;
using Princz.Messaging.RabbitMq;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// A context of EF Core in the transaction of <see cref="IHandleInTransaction{T}"/>, without a broker. Each case ends with the settlement and
/// with what is committed: the entity, the marker and the event together, or nothing.
/// </summary>
public sealed class EntityFrameworkHandlerTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    [Message("ef.job.v1")]
    public sealed record Job(int Number);

    public sealed record EfDone(Guid Message);

    public sealed record EfPending(Guid OutboxMessageId, Guid Message) : IOutboxEvent;

    public sealed class Effect
    {
        public Guid Id { get; init; } = Guid.NewGuid();

        public Guid MessageId { get; init; }

        public int Number { get; set; }
    }

    public sealed class Counter
    {
        public Guid Id { get; init; }

        public int Value { get; set; }
    }

    public sealed class JobsDb : DbContext, IOutboxDbContext
    {
        public const int Timeout = 77;

        public JobsDb(DbContextOptions<JobsDb> options) : base(options) => Database.SetCommandTimeout(Timeout);

        public DbSet<Effect> Effects { get; set; }

        public DbSet<Counter> Counters { get; set; }

        public DbSet<OutboxMessageEntity> OutboxMessages { get; set; }

        public DbSet<OutboxMessageEntityType> OutboxMessageTypes { get; set; }

        public DbSet<InboxMessageEntity> InboxMessages { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddOutboxEntities(TestLayout.Current, TestSchema.Current);
            modelBuilder.Entity<Effect>().ToTable("ef_effects");
            modelBuilder.Entity<Counter>().ToTable("ef_counters");
        }

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) => configurationBuilder.AddOutboxConventions();
    }

    public sealed class OtherDb(DbContextOptions<OtherDb> options) : DbContext(options);

    public sealed class Repository(JobsDb db)
    {
        public void Add(Guid message, int number) => db.Add(new Effect { MessageId = message, Number = number });
    }

    private const int ConsumerId = 7_914, DoneTypeId = 9880, PendingTypeId = 9881;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly SystemTextJsonOutboxSerializer Serializer = new(new());
    private readonly Notifier _notifier = new();
    private HandlerRoute _route = null!;

    // Why a message failed, for the text of a test that fails.
    private readonly ConcurrentQueue<string> _log = new();

    private sealed class Log(ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue($"{formatter(state, exception)} {exception}");
    }

    private sealed class Notifier : IOutboxNotifier
    {
        private int _signals;

        public int Signals => Volatile.Read(ref _signals);

        public void SignalNewMessages() => Interlocked.Increment(ref _signals);

        public ValueTask WaitAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(DoneTypeId, typeof(EfDone));
        MessageTypeHelper.Add(PendingTypeId, typeof(EfPending));
        await using var source = Source();
        await using var command = source.CreateCommand("""
            CREATE TABLE IF NOT EXISTS ef_effects ("Id" uuid PRIMARY KEY, "MessageId" uuid NOT NULL, "Number" int NOT NULL CHECK ("Number" >= 0));
            CREATE TABLE IF NOT EXISTS ef_counters ("Id" uuid PRIMARY KEY, "Value" int NOT NULL);
            """);
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private string ConnectionString => TestDbContextFactory.ConnectionString;

    /// <summary>How an application can register its context.</summary>
    public static TheoryData<string> Registrations() => ["pool", "scoped", "pool with a source", "retrying pool", "pool without a connection", "factory"];

    private ServiceProvider Services(string registration = "pool", IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => NpgsqlDataSource.Create(ConnectionString));
        services.AddScoped<Repository>();
        // A pool resets what the constructor of the context sets, so there it comes from the options.
        void Timeout(NpgsqlDbContextOptionsBuilder npgsql)
        {
            if (registration != "scoped") npgsql.CommandTimeout(JobsDb.Timeout);
        }
        void Configure(IServiceProvider sp, DbContextOptionsBuilder options)
        {
            if (registration == "pool with a source") NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(options, sp.GetRequiredService<NpgsqlDataSource>(), Timeout);
            else if (registration == "pool without a connection") NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(options, Timeout);
            else NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(options, ConnectionString, npgsql =>
            {
                if (registration == "retrying pool") npgsql.EnableRetryOnFailure();
                Timeout(npgsql);
            });
            options.AddInterceptors(new OutboxSaveChangesInterceptor(Serializer, TimeProvider.System, notifier: registration == "pool without a notifier" ? null : _notifier));
            if (interceptor is not null) options.AddInterceptors(interceptor);
        }
        if (registration == "scoped") services.AddDbContext<JobsDb>(Configure);
        else if (registration == "factory") services.AddPooledDbContextFactory<JobsDb>(Configure).AddScoped(static sp => sp.GetRequiredService<IDbContextFactory<JobsDb>>().CreateDbContext());
        // One instance, so that each message gets the context of the one before.
        else services.AddDbContextPool<JobsDb>(Configure, poolSize: 1);
        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>The handler has no scope unless <paramref name="scoped"/>, which makes it from one.</summary>
    private GroupProcessor Processor(NpgsqlDataSource source, IServiceProvider services, Func<Job, TransactionContext, CancellationToken, ValueTask> handle,
        GroupLimits? limits = null, IsolationLevel level = IsolationLevel.ReadCommitted, Type? scoped = null, params TransactionEnlistment[] others)
    {
        var json = (JsonTypeInfo<Job>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Job));
        _route = scoped is null ? new TransactionRoute<Job>(new Handler(handle), json, level) : new ScopedTransactionRoute<Job>(scoped, json, level);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        TransactionEnlistment[] enlistments = [new DbContextEnlistment<JobsDb>(), .. others];
        // As the start of the host.
        using (IServiceScope one = scopes.CreateScope(), other = scopes.CreateScope())
            foreach (var enlistment in enlistments) enlistment.Check(one.ServiceProvider, other.ServiceProvider, source);
        return new(source, new NpgsqlOutboxWriter(Serializer, TimeProvider.System, _notifier, TestLayout.Current, schema: TestSchema.Current),
            ConsumerId, limits, TimeProvider.System, new Log(_log), scoped is null ? null : scopes,
            new(enlistments, scopes));
    }

    private sealed class Handler(Func<Job, TransactionContext, CancellationToken, ValueTask> handle) : IHandleInTransaction<Job>
    {
        public ValueTask HandleAsync(Job message, TransactionContext context, CancellationToken ct) => handle(message, context, ct);
    }

    private List<Delivery> Group(int count = 1, int first = 0) => [.. Enumerable.Range(first, count).Select(number => new Delivery
    {
        MessageId = OutboxMessageIds.New(), Route = _route, Body = JsonSerializer.SerializeToUtf8Bytes(new Job(number)),
    })];

    private NpgsqlDataSource Source() =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(ConnectionString) { IncludeFailedBatchedCommand = true });

    private void AssertSettled(List<Delivery> group, params Settlement[] expected) =>
        Assert.True(expected.SequenceEqual(group.Select(delivery => delivery.Settlement)), string.Join('\n', group.Select(delivery => $"{delivery.Settlement}").Concat(_log)));

    private async Task<(int Rows, int Markers, int Events)> StoredAsync(Delivery delivery)
    {
        var id = delivery.MessageId;
        return (await ScalarAsync($"SELECT count(*)::int FROM ef_effects WHERE \"MessageId\" = '{id}'"),
            await ScalarAsync(TestSchema.In($"SELECT count(*)::int FROM outbox.inbox_messages WHERE message_id = '{id}' AND consumer_id = {ConsumerId}")),
            await ScalarAsync($"SELECT count(*)::int FROM {TestLayout.Tables.FirstInsert} WHERE type_id IN ({DoneTypeId}, {PendingTypeId}) AND convert_from(content, 'UTF8') LIKE '%{id}%'"));
    }

    private async Task<int> ScalarAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(ConnectionString);
        await using var command = source.CreateCommand(sql);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static void Change(Job job, TransactionContext context)
    {
        context.Db<JobsDb>().Add(new Effect { MessageId = context.MessageId, Number = job.Number });
        context.Publish(new EfDone(context.MessageId));
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task ChangedEntity_IsSavedAndCommittedWithTheMarkerAndTheEvent_AndTheContextStaysUsable(string registration)
    {
        await using var services = Services(registration);
        await using var source = Source();
        var seen = new List<(bool Same, int? Timeout)>();
        using var processor = Processor(source, services, async (job, context, ct) =>
        {
            var db = context.Db<JobsDb>();
            // A read of its own, and SQL beside it.
            Assert.Empty(await db.Effects.Where(effect => effect.MessageId == context.MessageId).ToListAsync(ct));
            seen.Add((ReferenceEquals(db.Database.GetDbConnection(), context.Connection) && ReferenceEquals(db, context.Db<JobsDb>()), db.Database.GetCommandTimeout()));
            Change(job, context);
        });
        for (var round = 0; round < 3; round++)
        {
            var group = Group(2, round * 2);
            await processor.ProcessAsync(group, default);
            AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
            await processor.ProcessAsync(group, default);
            Assert.All(group, delivery => Assert.True(delivery.Duplicate));
            foreach (var delivery in group) Assert.Equal((1, 1, 1), await StoredAsync(delivery));

            if (registration == "pool without a connection") continue;
            // The rest of the application gets the same context, on a connection of its own.
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<JobsDb>();
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Empty(db.ChangeTracker.Entries());
            Assert.Equal(1, await db.Effects.CountAsync(effect => effect.MessageId == group[0].MessageId));
        }
        Assert.Equal(6, seen.Count);
        Assert.All(seen, item => Assert.Equal((true, JobsDb.Timeout), item));
    }

    public sealed class Injected(Repository repository) : IHandleInTransaction<Job>
    {
        public ValueTask HandleAsync(Job message, TransactionContext context, CancellationToken ct)
        {
            repository.Add(context.MessageId, message.Number);
            context.Publish(new EfDone(context.MessageId));
            return message.Number == 1 ? throw new InvalidOperationException("Not today.") : ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ContextInsideARepository_IsInTheTransaction_WithoutACallOfTheHandler()
    {
        var registered = new ServiceCollection();
        registered.AddDbContextPool<JobsDb>(options => NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(options, ConnectionString), poolSize: 1);
        registered.AddScoped<Repository>().AddScoped<Injected>();
        await using var services = registered.BuildServiceProvider(validateScopes: true);
        await using var source = Source();
        using var processor = Processor(source, services, null!, scoped: typeof(Injected));
        // The one in the middle fails, and what it added must not come with the third.
        var group = Group(3);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Reject, Settlement.Acknowledge);
        Assert.Equal([(1, 1, 1), (0, 0, 0), (1, 1, 1)], new[] { await StoredAsync(group[0]), await StoredAsync(group[1]), await StoredAsync(group[2]) });
    }

    [Theory]
    [InlineData("stage", 1)]
    [InlineData("pending", 1)]
    [InlineData("stage, without a notifier", 1)]
    [InlineData("stage, own save", 1)]
    [InlineData("pending, own save", 1)]
    [InlineData("stage and publish", 2)]
    [InlineData("none", 0)]
    public async Task EventsOfTheContext_AreStored_AndTheDispatcherIsWokenOnce(string how, int events)
    {
        // An interceptor without one still tells the library, whose writer has one.
        await using var services = Services(how == "stage, without a notifier" ? "pool without a notifier" : "pool");
        await using var source = Source();
        using var processor = Processor(source, services, async (job, context, ct) =>
        {
            var db = context.Db<JobsDb>();
            db.Add(new Effect { MessageId = context.MessageId, Number = job.Number });
            if (how.StartsWith("stage", StringComparison.Ordinal)) new OutboxService().For(db).Stage(new EfDone(context.MessageId));
            if (how.StartsWith("pending", StringComparison.Ordinal)) OutboxSaveChangesInterceptor.AddPendingMessage(db, new EfPending(OutboxMessageIds.New(), context.MessageId));
            if (how.EndsWith("publish", StringComparison.Ordinal)) context.Publish(new EfDone(context.MessageId));
            if (how.EndsWith("own save", StringComparison.Ordinal)) await db.SaveChangesAsync(ct);
            Assert.Equal(0, _notifier.Signals);
        });
        var group = Group();
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        Assert.Equal((1, 1, events), await StoredAsync(group[0]));
        Assert.Equal(events == 0 ? 0 : 1, _notifier.Signals);
    }

    private sealed class AnswersTheSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("constraint")]
    [InlineData("caught constraint")]
    [InlineData("answered save")]
    [InlineData("disposed context")]
    [InlineData("over its time")]
    [InlineData("retrying constraint")]
    public async Task HandlerOrSaveThatFails_IsRejected_NothingStays_AndTheNextMessageIsClean(string how)
    {
        await using var services = Services(how switch
        {
            "retrying constraint" => "retrying pool",
            // A pool keeps its context usable when a handler disposes it.
            "disposed context" => "scoped",
            _ => "pool",
        }, how == "answered save" ? new AnswersTheSave() : null);
        await using var source = Source();
        using var processor = Processor(source, services, async (job, context, ct) =>
        {
            Change(job, context);
            if (job.Number != 0) return;
            var db = context.Db<JobsDb>();
            if (how.EndsWith("constraint", StringComparison.Ordinal)) db.Add(new Effect { MessageId = context.MessageId, Number = -1 });
            if (how == "throws") throw new InvalidOperationException("Not today.");
            if (how == "disposed context") await db.DisposeAsync();
            if (how == "over its time") await Task.Delay(Patience, ct).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            if (how != "caught constraint") return;
            // EF rolls back to its savepoint, and still holds the row that is refused.
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        }, how == "over its time" ? new() { HandlerTimeout = TimeSpan.FromMilliseconds(300) } : null);
        var group = Group();
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Reject);
        Assert.Equal((0, 0, 0), await StoredAsync(group[0]));
        if (how == "answered save") return;

        group = Group(1, 5);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        Assert.Equal((1, 1, 1), await StoredAsync(group[0]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandlerThatEndsTheTransaction_MakesADeadLetter_AndNothingIsSavedOutsideIt(bool commit)
    {
        await using var services = Services();
        await using var source = Source();
        using var processor = Processor(source, services, async (job, context, ct) =>
        {
            var db = context.Db<JobsDb>();
            if (commit) await db.Database.CommitTransactionAsync(ct);
            else await context.Transaction.RollbackAsync(ct);
            // Without a transaction this row would be committed alone.
            Change(job, context);
        });
        var group = Group();
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.DeadLetter);
        var (rows, _, events) = await StoredAsync(group[0]);
        Assert.Equal((0, 0), (rows, events));
    }

    // The second attempt must read again: a context that has the entity would answer with the old one.
    [Theory]
    [InlineData("pool")]
    [InlineData("retrying pool")]
    public async Task TwoHandlersOfOneEntity_LoseNoUpdate_AndNoAttemptCounts(string registration)
    {
        var id = Guid.NewGuid();
        await using var services = Services(registration);
        await using var source = Source();
        await using (var insert = source.CreateCommand($"INSERT INTO ef_counters VALUES ('{id}', 0)")) await insert.ExecuteNonQueryAsync();
        var (reads, bothRead) = (0, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        async ValueTask Increment(Job job, TransactionContext context, CancellationToken ct)
        {
            var counter = await context.Db<JobsDb>().Counters.SingleAsync(row => row.Id == id, ct);
            if (Interlocked.Increment(ref reads) == 2) bothRead.SetResult();
            await bothRead.Task.WaitAsync(Patience, ct);
            counter.Value++;
        }
        using var one = Processor(source, services, Increment, level: IsolationLevel.RepeatableRead);
        using var other = Processor(source, services, Increment, level: IsolationLevel.RepeatableRead);
        List<Delivery> first = Group(), second = Group();
        await Task.WhenAll(one.ProcessAsync(first, default).AsTask(), other.ProcessAsync(second, default).AsTask());
        AssertSettled([.. first, .. second], Settlement.Acknowledge, Settlement.Acknowledge);
        Assert.Equal((2, 3), (await ScalarAsync($"SELECT \"Value\" FROM ef_counters WHERE \"Id\" = '{id}'"), reads));
    }

    // EF keeps what is current for the flow of a method, and that of a helper ends before the handler goes on.
    [Fact]
    public async Task RetryingContext_FromAHelperOfTheHandler_WorksInTheWholeHandler()
    {
        await using var services = Services("retrying pool");
        await using var source = Source();
        static async Task<JobsDb> HelperAsync(TransactionContext context)
        {
            await Task.Yield();
            return context.Db<JobsDb>();
        }
        using var processor = Processor(source, services, async (job, context, ct) =>
        {
            var db = await HelperAsync(context);
            Assert.Empty(await db.Effects.Where(effect => effect.MessageId == context.MessageId).ToListAsync(ct));
            Change(job, context);
            await db.SaveChangesAsync(ct);
        });
        var group = Group();
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge);
        Assert.Equal((1, 1, 1), await StoredAsync(group[0]));
    }

    [Fact]
    public async Task TwoRetryingContexts_WorkTogether_AndThenTheSecondAlone()
    {
        void Retrying(DbContextOptionsBuilder options) =>
            NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(options, ConnectionString, static npgsql => npgsql.EnableRetryOnFailure());
        await using var services = new ServiceCollection().AddDbContext<JobsDb>(Retrying).AddDbContext<OtherDb>(Retrying).BuildServiceProvider(validateScopes: true);
        await using var source = Source();
        using var processor = Processor(source, services, async (job, context, ct) =>
        {
            if (job.Number == 0) Change(job, context);
            Assert.Equal(1, await context.Db<OtherDb>().Database.SqlQuery<int>($"SELECT 1 AS \"Value\"").SingleAsync(ct));
        }, others: new DbContextEnlistment<OtherDb>());
        var group = Group(2);
        await processor.ProcessAsync(group, default);
        AssertSettled(group, Settlement.Acknowledge, Settlement.Acknowledge);
    }

    [Fact]
    public async Task CommandTimeoutOfTheApplication_ComesBackAfterTheMessage()
    {
        await using var services = Services("scoped");
        await using var source = Source();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<JobsDb>();
        db.Database.SetCommandTimeout(33);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        new DbContextEnlistment<JobsDb>().Enlist(scope.ServiceProvider, connection, transaction).End();
        Assert.Equal(33, db.Database.GetCommandTimeout());
    }

    [Fact]
    public async Task ContextThatIsNotKnown_OrAskedForTooLate_IsRefused()
    {
        await using var services = Services();
        await using var source = Source();
        TransactionContext? kept = null;
        Exception? unknown = null;
        using var processor = Processor(source, services, (_, context, _) =>
        {
            kept = context;
            unknown = Record.Exception(() => context.Db<OutboxDbContext>());
            return ValueTask.CompletedTask;
        });
        await processor.ProcessAsync(Group(), default);
        Assert.Contains("UseEntityFramework<OutboxDbContext>()", Assert.IsType<InvalidOperationException>(unknown).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => kept!.Db<JobsDb>());
    }

    public sealed class Nothing : IHandleInTransaction<Job>
    {
        public ValueTask HandleAsync(Job message, TransactionContext context, CancellationToken ct) => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("healthy", null)]
    [InlineData("missing", "AddDbContextPool<JobsDb>")]
    [InlineData("transient", "scoped")]
    [InlineData("singleton", "scoped")]
    [InlineData("database", "'elsewhere'")]
    public async Task RegistrationThatCannotWork_FailsTheStart(string how, string? expected)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (how != "missing")
        {
            var own = how == "database" ? new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "elsewhere" }.ConnectionString : ConnectionString;
            services.AddDbContext<JobsDb>(options => NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(options, own), how switch { "transient" => ServiceLifetime.Transient, "singleton" => ServiceLifetime.Singleton, _ => ServiceLifetime.Scoped });
        }
        services.AddTestSchema().AddOutboxStorageLayout(TestLayout.Current);
        // Twice is the same as once.
        services.AddMessaging(m => m.UseNpgsql(ConnectionString).UseRabbitMq("amqp://nowhere").ForService("ef").UseEntityFramework<JobsDb>().UseEntityFramework<JobsDb>().AddHandler<Nothing>());
        Assert.Single(services, service => service.ServiceType == typeof(TransactionEnlistment));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var error = await Record.ExceptionAsync(() => provider.GetRequiredService<HandlerEndpoints>().CheckHandlersAsync());
        if (expected is null) Assert.Null(error);
        else Assert.Contains(expected, Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }
}
