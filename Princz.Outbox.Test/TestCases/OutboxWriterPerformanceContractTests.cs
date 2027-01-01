using System.Buffers;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using DotNext.Buffers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Xunit.Abstractions;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

public abstract class OutboxWriterPerformanceContractTests(LayoutDatabases databases, OutboxStorageLayout layout, ITestOutputHelper output) : LayoutDbTestBase(databases, layout)
{
    private static ProductAddedEvent Message(int index) => new()
    {
        Id = index, Name = $"message-{index}", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New(),
    };

    private async Task ResetAsync()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(Tables.Truncate);
    }

    private async Task<IOutboxUnitOfWork> CreateAsync(string writer, NpgsqlDataSource dataSource, IOutboxNotifier? notifier = null)
    {
        if (writer.EndsWith("-onetrip", StringComparison.Ordinal))
        {
            var mode = writer[0] == 'a' ? OutboxWriterMode.Array : OutboxWriterMode.Batch;
            return await new NpgsqlOutboxUnitOfWorkProvider(dataSource, TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System, notifier, writerMode: mode, commitWithInsert: true, layout: Layout, schema: TestSchema.Current).CreateUnitOfWorkAsync();
        }
        if (writer == "copy")
        {
            var provider = new NpgsqlOutboxUnitOfWorkProvider(dataSource, TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System, notifier, OutboxWriterMode.Copy, layout: Layout, schema: TestSchema.Current);
            return await provider.CreateUnitOfWorkAsync();
        }
        if (writer == "array")
        {
            var provider = new NpgsqlOutboxUnitOfWorkProvider(dataSource, TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System, notifier, OutboxWriterMode.Array, layout: Layout, schema: TestSchema.Current);
            return await provider.CreateUnitOfWorkAsync();
        }
        if (writer == "ef")
        {
            return await new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(TestDbContextFactory,
                TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier).CreateUnitOfWorkAsync();
        }

        var connection = await dataSource.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        var buffer = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
        return new NpgsqlOutboxUnitOfWork(connection, transaction, TestDataFactory.JsonOutboxSerializer,
            buffer, TimeProvider.System, notifier) { Sql = OutboxLayoutSql.For(Layout, TestSchema.Current) };
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_AfterCommit_RejectsNewMessages(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var unit = await CreateAsync(writer, source);
        unit.AddOutboxMessage(Message(1));
        await unit.CommitAsync();

        Assert.Throws<InvalidOperationException>(() => unit.AddOutboxMessage(Message(2)));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_LargeBatch_RoundTripsEveryPayload(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using (var unit = await CreateAsync(writer, source))
        {
            for (var i = 0; i < 130; i++)
                unit.AddOutboxMessage(Message(i));
            await unit.CommitAsync();
        }

        using var context = TestDbContextFactory.CreateDbContext();
        var rows = await context.OutboxMessages.ToListAsync();
        var messages = rows.Select(row => (ProductAddedEvent)TestDataFactory.JsonOutboxSerializer
            .Deserialize(row.Content, typeof(ProductAddedEvent), row.ContentFormat, row.ContentEncoding)!).OrderBy(message => message.Id).ToArray();
        Assert.Equal(130, messages.Length);
        for (var i = 0; i < messages.Length; i++)
            Assert.Equal($"message-{i}", messages[i].Name);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_DisposeWithoutCommit_RollsBackAndCanBeRepeated(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var unit = await CreateAsync(writer, source);
        unit.AddOutboxMessage(Message(1));
        await unit.DisposeAsync();
        await unit.DisposeAsync();

        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Empty(await context.OutboxMessages.ToListAsync());
        Assert.Throws<ObjectDisposedException>(() => unit.AddOutboxMessage(Message(2)));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_FailedCommit_RollsBackAndRejectsMoreWork(string writer)
    {
        await ResetAsync();
        var id = OutboxMessageIds.New();
        using (var context = TestDbContextFactory.CreateDbContext())
        {
            context.OutboxMessages.Add(new() { Id = id,
                TypeId = TestDataFactory.ProductAddedEventTypeId, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = "existing"u8.ToArray() });
            await context.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source, Tables);
        await using var unit = await CreateAsync(writer, source, notifier);
        // The event's id is its row id, so reusing a saved id makes the insert fail.
        unit.AddOutboxMessage(Message(1) with { OutboxMessageId = id });

        var error = await Record.ExceptionAsync(() => unit.CommitAsync().AsTask());
        var databaseError = error as PostgresException ?? error?.InnerException as PostgresException;
        Assert.Equal(PostgresErrorCodes.UniqueViolation, databaseError?.SqlState);
        Assert.Equal(0, notifier.Calls);
        Assert.Throws<InvalidOperationException>(() => unit.AddOutboxMessage(Message(2)));
    }

    private NpgsqlOutboxUnitOfWorkProvider Provider(NpgsqlDataSource source, OutboxWriterMode mode, IOutboxNotifier? notifier = null) =>
        new(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier, writerMode: mode, layout: Layout, schema: TestSchema.Current);

    [Theory]
    [InlineData("batch")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("ef")]
    public async Task Writer_WithListenNotify_WakesAListenerInAnotherProcess_OnlyAfterCommit(string writer)
    {
        await ResetAsync();
        var channel = "outbox_" + Guid.NewGuid().ToString("N");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var listener = new NpgsqlOutboxNotifier(source, channel);
        // The producers' process has its own notifier; it never waits, so it never listens.
        await using var producers = new NpgsqlOutboxNotifier(source, channel);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // The first wait opens the LISTEN connection, which signals once it listens.
        await listener.WaitAsync(patience.Token);
        IOutboxUnitOfWorkProvider provider = writer == "ef"
            ? new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(TestDbContextFactory, TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System, producers)
            : Provider(source, writer switch { "batch" => OutboxWriterMode.Batch, "array" => OutboxWriterMode.Array, _ => OutboxWriterMode.Copy }, producers);
        var woken = listener.WaitAsync(patience.Token).AsTask();

        await using (var rolledBack = await provider.CreateUnitOfWorkAsync())
            rolledBack.AddOutboxMessage(Message(0));
        await Task.Delay(300);
        Assert.False(woken.IsCompleted);

        await using (var unit = await provider.CreateUnitOfWorkAsync())
        {
            unit.AddOutboxMessage(Message(1));
            await unit.CommitAsync();
        }
        await woken.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interceptor_WithNotifier_WakesAListenerInAnotherProcess_OnlyAfterCommit(bool explicitTransaction)
    {
        await ResetAsync();
        var channel = "outbox_" + Guid.NewGuid().ToString("N");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var listener = new NpgsqlOutboxNotifier(source, channel);
        await using var producers = new NpgsqlOutboxNotifier(source, channel);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await listener.WaitAsync(patience.Token);
        var interceptor = new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier: producers);
        await using var context = TestDbContextFactory.CreateDbContext(o => o.AddInterceptors(interceptor));
        var woken = listener.WaitAsync(patience.Token).AsTask();

        // Nothing added: no NOTIFY.
        await context.SaveChangesAsync();
        if (explicitTransaction)
        {
            await using var rolledBack = await context.Database.BeginTransactionAsync();
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(0));
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
        }
        await Task.Delay(300);
        Assert.False(woken.IsCompleted);

        await using (var transaction = explicitTransaction ? await context.Database.BeginTransactionAsync() : null)
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(1));
            await context.SaveChangesAsync();
            if (transaction is not null)
            {
                await Task.Delay(300);
                Assert.False(woken.IsCompleted);
                await transaction.CommitAsync();
            }
        }
        await woken.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // The loops of the notifier outlive their first caller, so they must not join its TransactionScope. A NOTIFY in it would be
    // sent only at its commit, and a second connection in it makes that commit fail (no prepared transactions).
    [Fact]
    public async Task ListenNotify_FirstSignalInsideATransactionScope_IsSentAtOnce_AndTheScopeCommits()
    {
        var channel = "outbox_" + Guid.NewGuid().ToString("N");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var notifier = new NpgsqlOutboxNotifier(source, channel);
        await using var listen = await source.OpenConnectionAsync();
        await using (var command = new NpgsqlCommand($"LISTEN {channel}", listen))
            await command.ExecuteNonQueryAsync();
        using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            await using (await source.OpenConnectionAsync())
            {
                notifier.SignalNewMessages();
                Assert.True(await listen.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            scope.Complete();
        }
    }

    [Fact]
    public async Task ListenNotify_FirstWaitInsideATransactionScope_StaysOutOfIt()
    {
        var channel = "outbox_" + Guid.NewGuid().ToString("N");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var notifier = new NpgsqlOutboxNotifier(source, channel);
        using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            // The first wait returns once the LISTEN connection listens.
            await using (await source.OpenConnectionAsync())
                await notifier.WaitAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            scope.Complete();
        }

        // The LISTEN was not undone with the caller's transaction.
        var woken = notifier.WaitAsync(CancellationToken.None).AsTask();
        await using (var command = source.CreateCommand($"SELECT pg_notify('{channel}', '')"))
            await command.ExecuteNonQueryAsync();
        await woken.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // The loop keeps nothing of the first caller's async flow.
    [Fact]
    public async Task ListenNotify_FirstSignal_DoesNotKeepTheCallersAsyncLocals()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var notifier = new NpgsqlOutboxNotifier(source, "outbox_" + Guid.NewGuid().ToString("N"));
        var value = await Task.Run(() =>
        {
            var held = new object();
            CallerValue.Value = held;
            notifier.SignalNewMessages();
            return new WeakReference(held);
        });

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(value.IsAlive);
    }

    private static readonly AsyncLocal<object?> CallerValue = new();

    [Fact]
    public async Task Notifier_SendsFewNotifiesForManySignals_AndNoneForAWake()
    {
        var channel = "outbox_" + Guid.NewGuid().ToString("N");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var raw = await source.OpenConnectionAsync();
        var heard = 0;
        raw.Notification += (_, _) => Interlocked.Increment(ref heard);
        await using (var listen = new NpgsqlCommand($"LISTEN \"{channel}\"", raw))
            await listen.ExecuteNonQueryAsync();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pump = Task.Run(async () =>
        {
            try { while (true) await raw.WaitAsync(patience.Token); }
            catch (OperationCanceledException) { }
        });
        try
        {
            await using var producers = new NpgsqlOutboxNotifier(source, channel);

            // The worker's own wake-ups (startup, poll, error retry) stay in the process.
            for (var i = 0; i < 100; i++) producers.Wake();
            await producers.WaitAsync(patience.Token);
            await Task.Delay(300);
            Assert.Equal(0, Volatile.Read(ref heard));

            for (var i = 0; i < 1000; i++) producers.SignalNewMessages();
            while (Volatile.Read(ref heard) == 0) await Task.Delay(20, patience.Token);
            await Task.Delay(300);
            // Signals that arrive while a NOTIFY is on its way share the next one.
            Assert.InRange(Volatile.Read(ref heard), 1, 3);
        }
        finally
        {
            await patience.CancelAsync();
            await pump;
        }
    }

    [Fact]
    public async Task Notifier_SendsEveryRound_AndRecoversAfterARoundFails()
    {
        var channel = "outbox_" + Guid.NewGuid().ToString("N");
        var application = "notify-" + Guid.NewGuid().ToString("N")[..16];
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
            { ApplicationName = application, MaxPoolSize = 1 }.ConnectionString);
        await using var other = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var raw = await other.OpenConnectionAsync();
        var heard = 0;
        raw.Notification += (_, _) => Interlocked.Increment(ref heard);
        await using (var listen = new NpgsqlCommand($"LISTEN \"{channel}\"", raw))
            await listen.ExecuteNonQueryAsync();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pump = Task.Run(async () =>
        {
            try { while (true) await raw.WaitAsync(patience.Token); }
            catch (OperationCanceledException) { }
        });
        try
        {
            var logger = new FailureCountingLogger();
            await using var producers = new NpgsqlOutboxNotifier(source, channel, logger);
            // A signal raised after the previous NOTIFY was heard is a round of its own.
            for (var round = 1; round <= 3; round++)
            {
                producers.SignalNewMessages();
                while (Volatile.Read(ref heard) < round) await Task.Delay(20, patience.Token);
            }

            // The sender's idle connection dies: the next round fails, and a later one is sent on a new connection.
            await using (var kill = other.CreateCommand($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = '{application}'"))
                await kill.ExecuteNonQueryAsync(patience.Token);
            await using (var gone = other.CreateCommand($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{application}'"))
                while ((long)(await gone.ExecuteScalarAsync(patience.Token))! > 0) await Task.Delay(10, patience.Token);
            // A failed round's signal is not retried (the listeners poll), so keep signalling.
            while (Volatile.Read(ref heard) < 4)
            {
                producers.SignalNewMessages();
                await Task.Delay(100, patience.Token);
            }
            Assert.True(logger.Failures > 0, "No NOTIFY round failed after its connection was terminated.");
        }
        finally
        {
            await patience.CancelAsync();
            await pump;
        }
    }

    private sealed class FailureCountingLogger : Microsoft.Extensions.Logging.ILogger
    {
        private int _failures;
        public int Failures => Volatile.Read(ref _failures);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) Interlocked.Increment(ref _failures);
        }
    }

    [Fact]
    public async Task Listener_KilledConnection_SignalsFallback_ReconnectsAndHearsTheNextNotify()
    {
        var channel = "outbox_" + Guid.NewGuid().ToString("N");
        var application = "listen-" + Guid.NewGuid().ToString("N")[..16];
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString) { ApplicationName = application }.ConnectionString);
        await using var other = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var log = new WakeConnectionLog();
        await using var listener = new NpgsqlOutboxNotifier(source, channel, log);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await listener.WaitAsync(patience.Token);
        Assert.Equal(1, listener.Connections);
        Assert.Empty(log.Reconnects);

        await using (var kill = other.CreateCommand($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = '{application}'"))
            await kill.ExecuteNonQueryAsync(patience.Token);
        // A notification may have been lost with the connection, so the failure itself wakes the worker.
        await listener.WaitAsync(patience.Token);
        while (listener.Connections < 2) await Task.Delay(50, patience.Token);
        await listener.WaitAsync(patience.Token); // the reconnect's own signal

        var woken = listener.WaitAsync(patience.Token).AsTask();
        await using (var notify = other.CreateCommand($"NOTIFY \"{channel}\""))
            await notify.ExecuteNonQueryAsync(patience.Token);
        await woken.WaitAsync(TimeSpan.FromSeconds(5));
        // The loss itself is no failed attempt.
        var reconnect = Assert.Single(log.Reconnects);
        Assert.Contains(channel, reconnect);
        Assert.Contains("after 0 failed attempts", reconnect);
        // Other tests listen too, so the gauge shows 1 only while all of them are connected.
        while (WakeConnectionLog.Gauge("listen_notify") != 1) await Task.Delay(20, patience.Token);
    }

    [Fact]
    public async Task BatchWriter_PooledBuffer_MovesBetweenConnections_WithAutoPrepare()
    {
        await ResetAsync();
        // Two units open at once hold two physical connections; their commits share one pooled buffer, so its batch
        // commands run on both. Auto-prepare must not pin them to either.
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
            { MaxAutoPrepare = 16, AutoPrepareMinUsages = 1 }.ConnectionString);
        var provider = Provider(source, OutboxWriterMode.Batch);
        for (var round = 0; round < 3; round++)
        {
            await using var a = await provider.CreateUnitOfWorkAsync();
            await using var b = await provider.CreateUnitOfWorkAsync();
            for (var i = 0; i < 3; i++)
            {
                a.AddOutboxMessage(Message(i));
                b.AddOutboxMessage(Message(i));
            }
            await a.CommitAsync();
            await b.CommitAsync();
        }
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Equal(18, await context.OutboxMessages.CountAsync());
    }

    /// <summary>
    /// The pooled Batch writer binds every message into its cached typed parameters and batch commands: past warm-up, a
    /// message more in a commit allocates nothing. Renewing each batch command per commit, as before, cost about 250 B per
    /// message; building the parameters per message too cost about 1 KB.
    /// </summary>
    [Fact]
    public async Task BatchWriter_SteadyState_AllocatesNoParameterPerMessage()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        var provider = Provider(source, OutboxWriterMode.Batch);
        // Many messages per large commit, so the process-wide count's noise is spread thin.
        const int Small = 1, Large = 129, Rounds = 6, Limit = 100;
        var next = 0;
        var messages = new Queue<ProductAddedEvent>();

        async Task<long> CommitAsync(int count)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await using (var unit = await provider.CreateUnitOfWorkAsync())
            {
                for (var i = 0; i < count; i++) unit.AddOutboxMessage(messages.Dequeue());
                await unit.CommitAsync();
            }
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        // One round: warm-up (the pool's buffer grows to Large cached inserts, and the JIT and connection settle), then the
        // medians of six small and six large commits. The count is process-wide, so tiered recompilation and other work
        // running at the time can land in a round; WarmAllocation repeats the round past the tier-up delay, and a real
        // per-message allocation stays in every round.
        var perMessage = await WarmAllocation.MeasureAsync(async () =>
        {
            // The round's messages are built before any measured commit, so their own allocations stay out of the count.
            for (var i = 0; i < (Small + Large) * (Rounds + 1); i++) messages.Enqueue(Message(next++));
            await CommitAsync(Large);
            await CommitAsync(Small);
            var small = new List<long>();
            var large = new List<long>();
            for (var round = 0; round < Rounds; round++)
            {
                small.Add(await CommitAsync(Small));
                large.Add(await CommitAsync(Large));
            }
            small.Sort();
            large.Sort();
            return (large[Rounds / 2] - small[Rounds / 2]) / (double)(Large - Small);
        }, Limit);
        // Renewed batch commands measured 360-660 B per message on the same test with 33 messages.
        Assert.True(perMessage < Limit, $"Each message beyond the first allocated {perMessage:F0} bytes.");
    }

    public sealed record SelectorEvent(Guid OutboxMessageId, int Number) : IOutboxEvent;

    /// <summary>
    /// Per-type serializers on the Array writer: with rows of two formats in every commit it sends the per-row statement,
    /// and past warm-up a message more still allocates next to nothing (the format list grows once, like the others).
    /// </summary>
    [Fact]
    public async Task ArrayWriter_WithPerTypeSerializers_SteadyState_AllocatesNoMorePerMessage()
    {
        MessageTypeHelper.Add(9601, typeof(SelectorEvent));
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        var serializers = new OutboxSerializers(TestDataFactory.JsonOutboxSerializer,
            s => s.For<SelectorEvent>(Serialization.MessagePack.MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: false)));
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, serializers, TimeProvider.System, writerMode: OutboxWriterMode.Array, layout: Layout, schema: TestSchema.Current);
        // Pairs of one row per format, so every commit, small or large, takes the per-row statement.
        const int Small = 1, Large = 65, Rounds = 6;
        var next = 0;

        async Task<long> CommitAsync(int pairs)
        {
            var batch = Enumerable.Range(0, pairs).Select(_ => (Message(next), new SelectorEvent(OutboxMessageIds.New(), next++))).ToArray();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await using (var unit = await provider.CreateUnitOfWorkAsync())
            {
                foreach (var (product, selected) in batch)
                {
                    unit.AddOutboxMessage(product);
                    unit.AddOutboxMessage(selected);
                }
                await unit.CommitAsync();
            }
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        await CommitAsync(Large);
        await CommitAsync(Small);
        var small = new List<long>();
        var large = new List<long>();
        for (var round = 0; round < Rounds; round++)
        {
            small.Add(await CommitAsync(Small));
            large.Add(await CommitAsync(Large));
        }
        small.Sort();
        large.Sort();
        var perMessage = (large[Rounds / 2] - small[Rounds / 2]) / (2.0 * (Large - Small));
        Assert.True(perMessage < 100, $"Each message beyond the first pair allocated {perMessage:F0} bytes.");

        await using var formats = source.CreateCommand(
            TestSchema.In($"SELECT DISTINCT content_format FROM {(Layout == OutboxStorageLayout.Split ? "outbox.outbox_message_records" : "outbox.outbox_messages")} ORDER BY 1"));
        await using var reader = await formats.ExecuteReaderAsync();
        var stored = new List<short>();
        while (await reader.ReadAsync()) stored.Add(reader.GetInt16(0));
        Assert.Equal(new short[] { (short)OutboxContentFormat.Json, (short)OutboxContentFormat.MessagePack }, stored);
    }

    /// <summary>
    /// The pooled Array command moves to whichever connection the next unit gets. With positional parameters a move costs a
    /// lookup of that connection's statement (50-250 B measured); with named ones Npgsql re-parsed the SQL into a new string
    /// on every move (1,064 B more than staying, 1,528 B under Split).
    /// </summary>
    [Fact]
    public async Task ArrayWriter_CommitOnAnotherConnection_AllocatesNoMoreThanOnTheSame()
    {
        await ResetAsync();
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["DOTNET_TieredCompilation"] = "0" },
        };
        foreach (var argument in new[] { "exec", typeof(OutboxWriterPerformanceContractTests).Assembly.Location,
            ArrayWriterMovementMode, TestDbContextFactory.ConnectionString, Layout.ToString() })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
        catch (TimeoutException)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            Assert.Fail("The Array writer allocation probe timed out: " + await stderr);
        }
        var measured = await stdout;
        output.WriteLine(measured);
        Assert.True(child.ExitCode == 0, measured + (await stderr));
    }

    internal const string ArrayWriterMovementMode = "array-writer-movement";

    internal static async Task<int> MeasureArrayWriterMovementAsync(string connectionString, OutboxStorageLayout layout)
    {
        MessageTypeHelper.Add(TestDataFactory.ProductAddedEventTypeId, typeof(ProductAddedEvent));
        await using var one = NpgsqlDataSource.Create(connectionString + ";Maximum Pool Size=1");
        await using var two = NpgsqlDataSource.Create(connectionString + ";Maximum Pool Size=2");
        // Two idle connections, which the pool hands out in turn: each unit of `two` gets the other one (asserted below).
        await using (await two.OpenConnectionAsync())
        await using (await two.OpenConnectionAsync()) { }
        NpgsqlOutboxUnitOfWorkProvider ProviderFor(NpgsqlDataSource source) => new(source, TestDataFactory.JsonOutboxSerializer,
            TimeProvider.System, writerMode: OutboxWriterMode.Array, layout: layout, schema: TestSchema.Current);
        var staying = ProviderFor(one);
        var moving = ProviderFor(two);
        var next = 0;

        async Task<(long Bytes, int Backend)> CommitAsync(NpgsqlOutboxUnitOfWorkProvider provider)
        {
            var message = Message(next++);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            int backend;
            await using (var unit = await provider.CreateUnitOfWorkAsync())
            {
                backend = ((INpgsqlOutboxUnitOfWork)unit).Connection.ProcessID;
                unit.AddOutboxMessage(message);
                await unit.CommitAsync();
            }
            return (GC.GetTotalAllocatedBytes(precise: true) - before, backend);
        }

        // Warm each path and connection in the isolated process. Tiered compilation is disabled before it starts.
        for (var i = 0; i < 200; i++)
        {
            await CommitAsync(staying);
            await CommitAsync(moving);
        }
        const int Rounds = 51;
        var stay = new long[Rounds];
        var control = new long[Rounds];
        var move = new long[Rounds];
        var backends = new int[Rounds];
        for (var round = 0; round < Rounds; round++)
        {
            if (round % 2 == 0)
            {
                stay[round] = (await CommitAsync(staying)).Bytes;
                (move[round], backends[round]) = await CommitAsync(moving);
                control[round] = (await CommitAsync(staying)).Bytes;
            }
            else
            {
                control[round] = (await CommitAsync(staying)).Bytes;
                (move[round], backends[round]) = await CommitAsync(moving);
                stay[round] = (await CommitAsync(staying)).Bytes;
            }
        }
        for (var round = 1; round < Rounds; round++)
            Assert.NotEqual(backends[round - 1], backends[round]);
        Array.Sort(stay);
        Array.Sort(control);
        Array.Sort(move);
        var extra = move[Rounds / 2] - stay[Rounds / 2];
        var controlDifference = control[Rounds / 2] - stay[Rounds / 2];
        Console.WriteLine($"Same connection: {string.Join(',', stay)} B; control: {string.Join(',', control)} B; moving: {string.Join(',', move)} B; median difference {extra} B, control difference {controlDifference} B.");
        Assert.True(Math.Abs(controlDifference) < 500, $"The same-connection control differed by {controlDifference} B.");
        Assert.True(extra < 500, $"A commit on another connection allocated {extra} B more than one on the same ({stay[Rounds / 2]} B).");
        return 0;
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_Notifier_ObservesOnlyCommittedRows(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source, Tables);
        await using var unit = await CreateAsync(writer, source, notifier);
        unit.AddOutboxMessage(Message(1));
        Assert.Equal(0, notifier.Calls);

        await unit.CommitAsync();

        Assert.Equal(1, notifier.Calls);
        Assert.Equal(1, notifier.VisibleRows);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_CanceledCommit_DoesNotNotify(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source, Tables);
        await using var unit = await CreateAsync(writer, source, notifier);
        unit.AddOutboxMessage(Message(1));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unit.CommitAsync(cancellation.Token).AsTask());
        await unit.DisposeAsync();

        Assert.Equal(0, notifier.Calls);
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Empty(await context.OutboxMessages.ToListAsync());
    }

    // §6 test 5, writer atomicity: a failure on the last table a writer inserts into (state under Split) must leave none of
    // the unit's rows in any table, including the record inserted before it and the unit's other message.
    [Theory]
    [InlineData("v1")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_FailureOnTheLastTable_LeavesNoRowInEitherTable(string writer)
    {
        await ResetAsync();
        var id = OutboxMessageIds.New();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        // A row only in the last table: under Split the record insert succeeds and the state insert fails.
        await using (var plant = source.CreateCommand(Layout == OutboxStorageLayout.Split
            ? $"INSERT INTO {Tables.State} (id) VALUES ($1)"
            : $"INSERT INTO {Tables.State} (id, type_id, content_format, content_encoding, content) VALUES ($1, 1, 4, 0, decode('00', 'hex'))"))
        {
            plant.Parameters.AddWithValue(id);
            await plant.ExecuteNonQueryAsync();
        }
        var notifier = new RecordingNotifier(source, Tables);
        await using (var unit = await CreateAsync(writer, source, notifier))
        {
            unit.AddOutboxMessage(Message(1));
            unit.AddOutboxMessage(Message(2) with { OutboxMessageId = id });
            var error = await Record.ExceptionAsync(() => unit.CommitAsync().AsTask());
            var databaseError = error as PostgresException ?? error?.InnerException as PostgresException;
            Assert.Equal(PostgresErrorCodes.UniqueViolation, databaseError?.SqlState);
        }
        Assert.Equal(0, notifier.Calls);
        await using var records = source.CreateCommand($"SELECT count(*) FROM {Tables.FirstInsert} WHERE id <> $1");
        records.Parameters.AddWithValue(id);
        Assert.Equal(0L, await records.ExecuteScalarAsync());
        await using var state = source.CreateCommand($"SELECT count(*) FROM {Tables.State}");
        Assert.Equal(1L, await state.ExecuteScalarAsync());
        if (Layout == OutboxStorageLayout.Split)
        {
            await using var planted = source.CreateCommand($"SELECT count(*) FROM {Tables.FirstInsert}");
            Assert.Equal(0L, await planted.ExecuteScalarAsync());
        }
    }

    [Fact]
    public async Task ArrayWriter_ReusedProvider_DoesNotRetainPreviousPayloads()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer,
            TimeProvider.System, writerMode: OutboxWriterMode.Array, layout: Layout, schema: TestSchema.Current);
        for (var batch = 1; batch <= 8; batch++)
        {
            await using var unit = await provider.CreateUnitOfWorkAsync();
            for (var i = 0; i < batch; i++)
                unit.AddOutboxMessage(Message(batch * 10 + i));
            if (batch % 2 == 0) await unit.CommitAsync();
        }

        using var context = TestDbContextFactory.CreateDbContext();
        var rows = await context.OutboxMessages.ToListAsync();
        var ids = rows.Select(row => ((ProductAddedEvent)TestDataFactory.JsonOutboxSerializer
            .Deserialize(row.Content, typeof(ProductAddedEvent), row.ContentFormat, row.ContentEncoding)!).Id).Order().ToArray();
        Assert.Equal(new[] { 20, 21, 40, 41, 42, 43, 60, 61, 62, 63, 64, 65, 80, 81, 82, 83, 84, 85, 86, 87 }, ids);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_DisposeDuringBlockedCommit_WaitsUntilPayloadIsWritten(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var blocker = await source.OpenConnectionAsync();
        await using var blockTransaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"LOCK TABLE {Tables.FirstInsert} IN ACCESS EXCLUSIVE MODE", blocker, blockTransaction))
            await command.ExecuteNonQueryAsync();
        await using var unit = await CreateAsync(writer, source);
        var payload = new string('x', 32_768);
        unit.AddOutboxMessage(Message(1) with { Name = payload });
        var commit = unit.CommitAsync();
        var waiting = false;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var inspect = source.CreateCommand("""
                SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname = current_database()
                    AND wait_event_type = 'Lock' AND pid <> pg_backend_pid())
                """);
            waiting = (bool)(await inspect.ExecuteScalarAsync())!;
            if (waiting) break;
            await Task.Delay(10);
        }
        var disposing = unit.DisposeAsync().AsTask();
        var disposalWaited = !disposing.IsCompleted;
        await blockTransaction.RollbackAsync();
        await commit;
        await disposing;
        Assert.True(waiting, "The writer did not reach the blocked database operation.");
        Assert.True(disposalWaited, "Disposal completed while the payload was still being written.");

        using var context = TestDbContextFactory.CreateDbContext();
        var row = Assert.Single(await context.OutboxMessages.ToListAsync());
        Assert.Equal(payload, ((ProductAddedEvent)TestDataFactory.JsonOutboxSerializer
            .Deserialize(row.Content, typeof(ProductAddedEvent), row.ContentFormat, row.ContentEncoding)!).Name);
    }

    [Theory]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task OneTrip_DeferredConstraintFailingAtCommit_SavesNothing(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source, Tables);
        await using var unit = await CreateAsync(writer, source, notifier);
        var npgsql = (INpgsqlOutboxUnitOfWork)unit;
        await using (var command = new NpgsqlCommand("""
            CREATE TEMP TABLE deferred_parent (id int PRIMARY KEY) ON COMMIT DROP;
            CREATE TEMP TABLE deferred_child (parent int REFERENCES deferred_parent DEFERRABLE INITIALLY DEFERRED) ON COMMIT DROP;
            INSERT INTO deferred_child VALUES (1);
            """, npgsql.Connection, npgsql.Transaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        unit.AddOutboxMessage(Message(1));

        var error = await Assert.ThrowsAsync<PostgresException>(() => unit.CommitAsync().AsTask());

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        await unit.DisposeAsync();
        Assert.Equal(0, notifier.Calls);
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Empty(await context.OutboxMessages.ToListAsync());
    }

    [Theory]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task OneTrip_SwallowedErrorBeforeCommit_NeverReportsSuccess(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var unit = await CreateAsync(writer, source);
        var npgsql = (INpgsqlOutboxUnitOfWork)unit;
        await using (var command = new NpgsqlCommand("SELECT 1/0", npgsql.Connection, npgsql.Transaction))
            await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        unit.AddOutboxMessage(Message(1));

        var error = await Assert.ThrowsAsync<PostgresException>(() => unit.CommitAsync().AsTask());

        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, error.SqlState);
        await unit.DisposeAsync();
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Empty(await context.OutboxMessages.ToListAsync());
    }

    [Theory]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task OneTrip_PooledConnection_StaysUsableAcrossCommitsAndRollbacks(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        for (var operation = 0; operation < 6; operation++)
        {
            await using var unit = await CreateAsync(writer, source);
            unit.AddOutboxMessage(Message(operation));
            if (operation % 3 != 2) await unit.CommitAsync();
        }
        await using (var empty = await CreateAsync(writer, source)) await empty.CommitAsync();

        await using var count = source.CreateCommand($"SELECT count(*) FROM {Tables.State}");
        Assert.Equal(4L, await count.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("array")]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_TokenCancelledDuringBlockedInsert_SavesNothing(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        // A cold connection blocks in PrepareAsync, before COMMIT is ever sent, so warm the writer's only connection first.
        await using var writers = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        await using (var warm = await CreateAsync(writer, writers))
        {
            warm.AddOutboxMessage(Message(0));
            await warm.CommitAsync();
        }
        await using var blocker = await source.OpenConnectionAsync();
        await using var blockTransaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"LOCK TABLE {Tables.FirstInsert} IN ACCESS EXCLUSIVE MODE", blocker, blockTransaction))
            await command.ExecuteNonQueryAsync();
        await using var unit = await CreateAsync(writer, writers);
        unit.AddOutboxMessage(Message(1));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unit.CommitAsync(cancellation.Token).AsTask());

        await blockTransaction.RollbackAsync();
        await unit.DisposeAsync();
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Single(await context.OutboxMessages.ToListAsync());
    }

    /// <summary>
    /// Documents the price of CommitWithInsert: COMMIT travels with the insert, so a connection lost while the insert waits
    /// for a lock leaves the server holding both. The caller sees a failure, and the row still commits once the lock goes.
    /// A retry of the caller would save it twice. The connection is cut by a proxy and not by pg_terminate_backend, which
    /// would roll the transaction back.
    /// </summary>
    [Theory]
    [InlineData("v1-onetrip")]
    [InlineData("array-onetrip")]
    public async Task OneTrip_ConnectionLostDuringBlockedInsert_CallerFailsButTheRowCommits(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var server = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString);
        await using var proxy = PausableTcpProxy.Start(server.Host!, server.Port);
        var throughProxy = new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
        {
            Host = "127.0.0.1", Port = proxy.Port, MaxPoolSize = 1,
        };
        // One connection, warmed first, so the insert is prepared and the blocked save sends insert and COMMIT together.
        await using var writers = NpgsqlDataSource.Create(throughProxy.ConnectionString);
        await using (var warm = await CreateAsync(writer, writers))
        {
            warm.AddOutboxMessage(Message(0));
            await warm.CommitAsync();
        }
        await using var blocker = await source.OpenConnectionAsync();
        await using var blockTransaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"LOCK TABLE {Tables.FirstInsert} IN ACCESS EXCLUSIVE MODE", blocker, blockTransaction))
            await command.ExecuteNonQueryAsync();
        await using var unit = await CreateAsync(writer, writers);
        var lost = Message(1);
        unit.AddOutboxMessage(lost);
        var commit = unit.CommitAsync().AsTask();
        var waiting = false;
        for (var attempt = 0; attempt < 500 && !waiting; attempt++)
        {
            await using var inspect = source.CreateCommand("""
                SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname = current_database()
                    AND wait_event_type = 'Lock' AND pid <> pg_backend_pid())
                """);
            waiting = (bool)(await inspect.ExecuteScalarAsync())!;
            if (!waiting) await Task.Delay(10);
        }
        Assert.True(waiting, "The insert did not reach the lock.");

        await proxy.DisposeAsync();
        // The caller cannot know that the row commits, so the outcome is unknown (A6), with Npgsql's error inside.
        var unknown = await Assert.ThrowsAsync<OutboxCommitUnknownException>(() => commit);
        Assert.IsAssignableFrom<NpgsqlException>(unknown.InnerException);
        await blockTransaction.RollbackAsync();

        await using var saved = source.CreateCommand($"SELECT count(*) FROM {Tables.State} WHERE id = $1");
        saved.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = lost.OutboxMessageId });
        var count = 0L;
        for (var attempt = 0; attempt < 500 && count == 0; attempt++)
        {
            count = (long)(await saved.ExecuteScalarAsync())!;
            if (count == 0) await Task.Delay(10);
        }
        Assert.Equal(1L, count);
    }

    [Fact]
    public async Task OneTrip_ArrayWriter_SavesOnlyOnSuccess_AndLeavesRowsUnowned()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var id = OutboxMessageIds.New();
        NpgsqlOutboxUnitOfWorkProvider Provider() => new(source, TestDataFactory.JsonOutboxSerializer,
            TimeProvider.System, null, writerMode: OutboxWriterMode.Array, commitWithInsert: true, layout: Layout, schema: TestSchema.Current);
        await using (var saved = await Provider().CreateUnitOfWorkAsync())
        {
            saved.AddOutboxMessage(Message(1) with { OutboxMessageId = id });
            await saved.CommitAsync();
        }
        await using (var duplicate = await Provider().CreateUnitOfWorkAsync())
        {
            duplicate.AddOutboxMessage(Message(2) with { OutboxMessageId = id });
            await Assert.ThrowsAsync<PostgresException>(() => duplicate.CommitAsync().AsTask());
        }

        await using var rows = source.CreateCommand($"SELECT count(*) FROM {Tables.State}");
        Assert.Equal(1L, await rows.ExecuteScalarAsync());
    }

    [Fact]
    public async Task OneTrip_WithBinaryCopy_IsRejected()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        Assert.Throws<InvalidOperationException>(() => new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer,
            TimeProvider.System, null, writerMode: OutboxWriterMode.Copy, commitWithInsert: true, schema: TestSchema.Current));
    }

    [Fact]
    public async Task EFProvider_FailedTransactionStartup_DisposesCreatedContext()
    {
        var factory = new FailingTransactionFactory(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString).AddInterceptors(new FailTransactionStart()).Options);
        var provider = new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(factory,
            TestDataFactory.JsonOutboxSerializer, TimeProvider.System);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CreateUnitOfWorkAsync().AsTask());

        Assert.NotNull(factory.Context);
        Assert.Throws<ObjectDisposedException>(() => factory.Context.Products.Add(new() { Name = "after-failure" }));
    }

    // A unit created outside the strategy began its transaction there, so EF cannot retry it as one unit. The guide
    // says to create the unit inside the strategy; this test shows if EF's behaviour ever changes.
    [Fact]
    public async Task EFProvider_RetryingStrategy_RejectsTheCommitAndSavesNothing()
    {
        await ResetAsync();
        var factory = new FailingTransactionFactory(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()).Options);
        var provider = new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(factory,
            TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        await using var unitOfWork = await provider.CreateUnitOfWorkAsync();
        unitOfWork.AddOutboxMessage(new ProductAddedEvent { Id = 1, Name = "retrying", CreationDate = DateTime.UtcNow, OutboxMessageId = OutboxMessageIds.New() });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.CommitAsync().AsTask());

        Assert.Contains("does not support user-initiated transactions", failure.Message);
        await using var context = TestDbContextFactory.CreateDbContext();
        Assert.False(await context.OutboxMessages.AnyAsync());
    }

    // A failed save ends the unit and rolls its transaction back, so EF Core's savepoint around that save would protect
    // nothing and cost two round trips.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EFUnitOfWork_Commit_SavesWithoutASavepoint(bool saveFails)
    {
        await ResetAsync();
        var name = $"no-savepoint-{OutboxMessageIds.New()}";
        var existing = new Product { Name = $"{name}-existing" };
        await using (var setup = TestDbContextFactory.CreateDbContext())
        {
            setup.Products.Add(existing);
            await setup.SaveChangesAsync();
        }
        var savepoints = new InboxProcessingTests.SavepointCounter();
        var context = TestDbContextFactory.CreateDbContext(options => options.AddInterceptors(savepoints));
        await using (var unit = new EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>(context,
            await context.Database.BeginTransactionAsync(), TestDataFactory.JsonOutboxSerializer, TimeProvider.System))
        {
            // The duplicate key fails the save.
            context.Products.Add(new Product { Id = saveFails ? existing.Id : 0, Name = name });
            unit.AddOutboxMessage(Message(1));

            if (saveFails)
                await Assert.ThrowsAsync<DbUpdateException>(() => unit.CommitAsync().AsTask());
            else
                await unit.CommitAsync();

            Assert.Equal(0, savepoints.Count);
            Assert.True(context.Database.AutoSavepointsEnabled);
        }

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(saveFails ? 0 : 1, await observer.OutboxMessages.CountAsync());
        Assert.Equal(saveFails ? 0 : 1, await observer.Products.CountAsync(x => x.Name == name));
    }

    private static async Task<EFCoreOutboxUnitOfWork<FirstMicroserviceDbContext>> UnitAsync(FirstMicroserviceDbContext context,
        IOutboxNotifier? notifier = null) =>
        new(context, await context.Database.BeginTransactionAsync(), TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier);

    private static ProductAddedEvent Stored(OutboxMessageEntity row) => (ProductAddedEvent)TestDataFactory.JsonOutboxSerializer
        .Deserialize(row.Content, typeof(ProductAddedEvent), row.ContentFormat, row.ContentEncoding)!;

    // An OutboxSaveChangesInterceptor on the context adds its pending messages in the unit's own save, beside the unit's
    // rows. One signal, after both are committed.
    [Fact]
    public async Task EFUnitOfWork_InterceptorMessages_AreSavedWithTheUnitsMessages()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source, Tables);
        var context = TestDbContextFactory.CreateDbContext(options => options.AddInterceptors(
            new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System)));
        await using (var unit = await UnitAsync(context, notifier))
        {
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(1));
            unit.AddOutboxMessage(Message(2));
            await unit.CommitAsync();
        }

        Assert.Equal(1, notifier.Calls);
        Assert.Equal(2, notifier.VisibleRows);
        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(new[] { 1, 2 }, (await observer.OutboxMessages.ToListAsync()).Select(row => Stored(row).Id).Order());
    }

    public sealed record UnserializableEvent(Guid OutboxMessageId) : IOutboxEvent
    {
        public string Value => throw new InvalidOperationException("Not serializable.");
    }

    // A serializer that throws part way adds no row and does not touch the payloads of later messages.
    [Fact]
    public async Task EFUnitOfWork_SerializerThrows_AddsNoRow_AndLaterPayloadsStayIntact()
    {
        await ResetAsync();
        await using (var unit = await UnitAsync(TestDbContextFactory.CreateDbContext()))
        {
            unit.AddOutboxMessage(Message(1) with { Name = new string('a', 300) });
            Assert.ThrowsAny<Exception>(() => unit.AddOutboxMessage(new UnserializableEvent(OutboxMessageIds.New())));
            unit.AddOutboxMessage(Message(2) with { Name = new string('b', 300) });
            await unit.CommitAsync();
        }

        await using var observer = TestDbContextFactory.CreateDbContext();
        var stored = (await observer.OutboxMessages.ToListAsync()).Select(Stored).OrderBy(message => message.Id).ToArray();
        Assert.Equal(new[] { new string('a', 300), new string('b', 300) }, stored.Select(message => message.Name));
    }

    // A refused outbox row fails the commit, and the business rows of the same save roll back.
    [Fact]
    public async Task EFUnitOfWork_FailedOutboxInsert_ThrowsDbUpdateException_AndRollsBackTheBusinessRows()
    {
        await ResetAsync();
        var id = OutboxMessageIds.New();
        var name = $"rolled-back-{id}";
        await using (var first = await UnitAsync(TestDbContextFactory.CreateDbContext()))
        {
            first.AddOutboxMessage(Message(1) with { OutboxMessageId = id });
            await first.CommitAsync();
        }
        var context = TestDbContextFactory.CreateDbContext();
        await using (var unit = await UnitAsync(context))
        {
            context.Products.Add(new Product { Name = name });
            unit.AddOutboxMessage(Message(2) with { OutboxMessageId = id });
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => unit.CommitAsync().AsTask());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, await observer.Products.CountAsync(x => x.Name == name));
        Assert.Equal(1, await observer.OutboxMessages.CountAsync());
    }

    // A refused outbox row fails the save, so OutboxSaveChangesInterceptor keeps its pending message, and the next unit in the
    // same flow writes it once.
    [Fact]
    public async Task EFUnitOfWork_FailedOutboxInsert_KeepsTheInterceptorsPendingMessageForTheNextUnit()
    {
        await ResetAsync();
        var id = OutboxMessageIds.New();
        await using (var first = await UnitAsync(TestDbContextFactory.CreateDbContext()))
        {
            first.AddOutboxMessage(Message(1) with { OutboxMessageId = id });
            await first.CommitAsync();
        }
        FirstMicroserviceDbContext Intercepted() => TestDbContextFactory.CreateDbContext(options => options.AddInterceptors(
            new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System)));
        OutboxSaveChangesInterceptor.AddPendingMessage(Message(2));
        await using (var failed = await UnitAsync(Intercepted()))
        {
            failed.AddOutboxMessage(Message(3) with { OutboxMessageId = id });
            await Assert.ThrowsAsync<DbUpdateException>(() => failed.CommitAsync().AsTask());
        }
        await using (var next = await UnitAsync(Intercepted())) await next.CommitAsync();

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(new[] { 1, 2 }, (await observer.OutboxMessages.ToListAsync()).Select(row => Stored(row).Id).Order());
    }

    // The unit's rows are tracked entities, so a save that the caller makes writes them, and a rollback to a savepoint before
    // that save undoes the message together with the business rows. The guide says to add the message again.
    [Fact]
    public async Task EFUnitOfWork_RollbackToSavepoint_AlsoUndoesTheMessageSavedAfterIt()
    {
        await ResetAsync();
        var name = $"savepoint-{OutboxMessageIds.New()}";
        var context = TestDbContextFactory.CreateDbContext();
        await using (var unit = await UnitAsync(context))
        {
            var transaction = context.Database.CurrentTransaction!;
            await transaction.CreateSavepointAsync("work");
            context.Products.Add(new Product { Name = name });
            unit.AddOutboxMessage(Message(1));
            await context.SaveChangesAsync();
            await transaction.RollbackToSavepointAsync("work");
            unit.AddOutboxMessage(Message(2));
            await unit.CommitAsync();
        }

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, await observer.Products.CountAsync(x => x.Name == name));
        Assert.Equal(new[] { 2 }, (await observer.OutboxMessages.ToListAsync()).Select(row => Stored(row).Id));
    }

    [Fact]
    public async Task V1_SeparateDataSources_DoNotReuseAnotherConnectorsPreparedStatement()
    {
        await ResetAsync();
        await using var first = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Application Name=writer-first;Maximum Pool Size=1");
        await using var second = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Application Name=writer-second;Maximum Pool Size=1");
        for (var operation = 0; operation < 6; operation++)
        {
            await using var unit = await CreateAsync("v1", operation % 2 == 0 ? first : second);
            unit.AddOutboxMessage(Message(operation));
            await unit.CommitAsync();
        }

        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Equal(6, await context.OutboxMessages.CountAsync());
    }

    // The meter is process-wide and other tests commit in parallel, so the commit-time tests keep only the values recorded
    // in their own async flow.
    private static readonly AsyncLocal<object?> CommitScope = new();

    /// <summary>
    /// Every writer, the business command overload and the interceptor's own save record one commit time per commit that
    /// saved messages, and that time covers a wait inside the commit: here another session holds a lock the insert needs.
    /// </summary>
    [Theory]
    [MemberData(nameof(CommitWriters))]
    public async Task CommitDuration_IsRecordedOncePerCommitWithMessages_AndCoversAWaitInsideTheCommit(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var durations = new ScopedDurations(CommitScope);

        await InCommitScope(() => CommitAsync(writer, source, [Message(1), Message(2)]));
        Assert.Single(durations.Values);

        await using var holder = await source.OpenConnectionAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using (var lockTable = new NpgsqlCommand($"LOCK TABLE {Tables.FirstInsert} IN SHARE MODE", holder, hold))
            await lockTable.ExecuteNonQueryAsync();
        var commit = InCommitScope(() => CommitAsync(writer, source, [Message(3)]));
        await WaitForLockWaiterAsync(source);
        var held = Stopwatch.StartNew();
        await Task.Delay(300);
        held.Stop();
        await hold.RollbackAsync();
        await commit.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(2, durations.Values.Count);
        Assert.InRange(durations.Values[1], held.Elapsed.TotalSeconds, 20);
    }

    [Theory]
    [MemberData(nameof(CommitWriters))]
    public async Task CommitDuration_IsNotRecorded_WithoutMessages_OrForAFailedCommit(string writer)
    {
        await ResetAsync();
        var id = OutboxMessageIds.New();
        using (var context = TestDbContextFactory.CreateDbContext())
        {
            context.OutboxMessages.Add(new() { Id = id,
                TypeId = TestDataFactory.ProductAddedEventTypeId, ContentFormat = OutboxContentFormat.Raw, ContentEncoding = OutboxContentEncoding.None, Content = "existing"u8.ToArray() });
            await context.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var durations = new ScopedDurations(CommitScope);

        await InCommitScope(() => CommitAsync(writer, source, []));
        // The event's id is its row id, so reusing a saved id makes the insert fail.
        var error = await Record.ExceptionAsync(() => InCommitScope(() => CommitAsync(writer, source, [Message(1) with { OutboxMessageId = id }])));

        Assert.NotNull(error);
        Assert.Empty(durations.Values);
    }

    [Theory]
    [MemberData(nameof(CommitWriters))]
    public async Task CommitDuration_IsNotRecorded_ForACanceledCommit(string writer)
    {
        // A synchronous save takes no token.
        if (writer == "interceptor-sync") return;
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var durations = new ScopedDurations(CommitScope);
        await using var holder = await source.OpenConnectionAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await using (var lockTable = new NpgsqlCommand($"LOCK TABLE {Tables.FirstInsert} IN SHARE MODE", holder, hold))
            await lockTable.ExecuteNonQueryAsync();
        using var cancel = new CancellationTokenSource();

        var commit = InCommitScope(() => CommitAsync(writer, source, [Message(1)], cancel.Token));
        await WaitForLockWaiterAsync(source);
        await cancel.CancelAsync();
        var error = await Record.ExceptionAsync(() => commit.WaitAsync(TimeSpan.FromSeconds(20)));
        await hold.RollbackAsync();

        Assert.NotNull(error);
        Assert.IsNotType<TimeoutException>(error);
        Assert.Empty(durations.Values);
    }

    /// <summary>
    /// A save inside the application's transaction is not durable yet, so the interceptor records nothing for it: an EF
    /// transaction, a TransactionScope, or a System.Transactions transaction the context was enlisted in (rolled back here).
    /// </summary>
    [Theory]
    [InlineData("begin", false)]
    [InlineData("begin", true)]
    [InlineData("scope", false)]
    [InlineData("scope", true)]
    [InlineData("enlist", false)]
    [InlineData("enlist", true)]
    [InlineData("blocking-scope", false)]
    public async Task CommitDuration_IsNotRecorded_ForAnInterceptorSaveInsideAnApplicationTransaction(string transaction, bool sync)
    {
        await ResetAsync();
        using var durations = new ScopedDurations(CommitScope);
        var interceptor = new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);

        await InCommitScope(async () =>
        {
            await using var context = TestDbContextFactory.CreateDbContext(o => o.AddInterceptors(interceptor, new EFCoreRetryTests.YieldAfterCommand()));
            async Task SaveAsync()
            {
                OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(1));
                if (sync) context.SaveChanges();
                else await context.SaveChangesAsync();
            }
            switch (transaction)
            {
                case "begin":
                    await using (var begun = await context.Database.BeginTransactionAsync())
                    {
                        await SaveAsync();
                        await begun.CommitAsync();
                    }
                    break;
                case "scope":
                    using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
                    {
                        await SaveAsync();
                        scope.Complete();
                    }
                    break;
                case "blocking-scope":
                    // Without async flow the scope is current only on this thread, and the save ends on another one.
                    await Task.Run(() =>
                    {
                        using var scope = new System.Transactions.TransactionScope();
                        OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(1));
                        context.SaveChangesAsync().GetAwaiter().GetResult();
                        scope.Complete();
                    });
                    break;
                default:
                    using (var enlisted = new System.Transactions.CommittableTransaction())
                    {
                        await context.Database.OpenConnectionAsync();
                        System.Transactions.TransactionsDatabaseFacadeExtensions.EnlistTransaction(context.Database, enlisted);
                        await SaveAsync();
                        enlisted.Rollback();
                    }
                    break;
            }
        });

        using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(transaction == "enlist" ? 0 : 1, await verify.OutboxMessages.CountAsync());
        Assert.Empty(durations.Values);
    }

    /// <summary>
    /// Each interceptor save starts its own clock: a failed save, its repeat and a later save on the same context record
    /// two values, neither of which covers the pauses between them.
    /// </summary>
    [Fact]
    public async Task CommitDuration_EachInterceptorSaveStartsItsOwnClock()
    {
        await ResetAsync();
        using var durations = new ScopedDurations(CommitScope);
        var interceptor = new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        var pause = TimeSpan.FromSeconds(2); // Far above what a save takes on a busy machine.

        await InCommitScope(async () =>
        {
            await using var context = TestDbContextFactory.CreateDbContext(o => o.AddInterceptors(interceptor, new FailFirstCommand()));
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(1));
            await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
            await Task.Delay(pause);
            await context.SaveChangesAsync();
            await Task.Delay(pause);
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(2));
            await context.SaveChangesAsync();
        });

        using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(2, await verify.OutboxMessages.CountAsync());
        Assert.Equal(2, durations.Values.Count);
        Assert.All(durations.Values, value => Assert.InRange(value, 0, pause.TotalSeconds));
    }

    /// <summary>
    /// A nested save that ends without writing gives the save around it back its transaction and its clock: that save records
    /// a value only when EF committed it itself, and the value covers its time before the nested save. A scope that rolls back
    /// gives none either. The cases are those of
    /// <see cref="EFCoreRetryTests.NestedSaves"/>.
    /// </summary>
    [Theory]
    [InlineData("scope/completed", false)]
    [InlineData("scope/completed", true)]
    [InlineData("scope/new-fail/completed", false)]
    [InlineData("none/fail", false)]
    [InlineData("none/fail", true)]
    [InlineData("none/new-fail/completed", false)]
    [InlineData("none/new-fail/completed", true)]
    [InlineData("scope/suppress-throw", false)]
    [InlineData("scope/suppress-throw", true)]
    [InlineData("rollback/suppress-throw", false)]
    [InlineData("rollback/suppress-throw", true)]
    [InlineData("rollback/completed-throw", false)]
    [InlineData("rollback/completed-throw", true)]
    [InlineData("rollback/new-throw", false)]
    [InlineData("none/new-throw", false)]
    [InlineData("none/new-throw", true)]
    public async Task CommitDuration_AfterANestedSaveThatEndsWithoutWriting_IsTheOuterSaves(string name, bool sync)
    {
        await ResetAsync();
        using var durations = new ScopedDurations(CommitScope);
        var interceptor = new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
        var pause = TimeSpan.FromMilliseconds(400);
        var nested = new EFCoreRetryTests.NestedSaves(name, pause: pause);

        await InCommitScope(async () =>
        {
            await using var context = TestDbContextFactory.CreateDbContext(o => o.AddInterceptors(interceptor, nested));
            using var scope = name.StartsWith("none/", StringComparison.Ordinal)
                ? null : new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
            OutboxSaveChangesInterceptor.AddPendingMessage(context, Message(1));
            if (sync) context.SaveChanges(); else await context.SaveChangesAsync();
            nested.AssertEachLevelEnded();
            if (name.StartsWith("scope/", StringComparison.Ordinal)) scope!.Complete();
        });

        using var verify = TestDbContextFactory.CreateDbContext();
        Assert.Equal(name.StartsWith("rollback/", StringComparison.Ordinal) ? 0 : 1, await verify.OutboxMessages.CountAsync());
        if (!name.StartsWith("none/", StringComparison.Ordinal))
            Assert.Empty(durations.Values);
        else
            // Half the pause: a timer may end it a little early, and a value from the nested save's start is a few ms.
            Assert.InRange(Assert.Single(durations.Values), pause.TotalSeconds / 2, double.MaxValue);
    }

    /// <summary>The value ends before the notifier runs, so a slow notifier is not part of it.</summary>
    [Theory]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("business")]
    [InlineData("ef")]
    public async Task CommitDuration_LeavesOutTheNotifier(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        using var durations = new ScopedDurations(CommitScope);
        var notifier = new SleepingNotifier(TimeSpan.FromMilliseconds(400));

        await InCommitScope(() => CommitAsync(writer, source, [Message(1)], notifier: notifier));
        await InCommitScope(() => CommitAsync(writer, source, [Message(2)], notifier: notifier));

        Assert.Equal(2, notifier.Calls);
        Assert.Equal(2, durations.Values.Count);
        // The first commit is cold; the second shows the notifier's wait is not included.
        Assert.InRange(durations.Values[1], 0, 0.4);
    }

    /// <summary>The bucket limits reach a listener (OpenTelemetry reads them there): they resolve 100 ms.</summary>
    [Fact]
    public void CommitDuration_AdvisesItsBucketLimitsInSeconds()
    {
        IReadOnlyList<double>? limits = null;
        string? unit = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, _) =>
        {
            if (published.Meter.Name != OutboxInstrumentation.MeterName || published.Name != "outbox.commit_duration") return;
            unit = published.Unit;
            limits = (published as Histogram<double>)?.Advice?.HistogramBucketBoundaries;
        };
        listener.Start();

        Assert.Equal("s", unit);
        Assert.Equal(new double[] { 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.15, 0.25, 0.5, 1, 2.5, 5, 10 }, limits);
    }

    /// <summary>
    /// A listener on the commit time adds no allocation to a commit: the median commit allocates as much with one as
    /// without. The listener itself allocates nothing per value.
    /// </summary>
    [Theory]
    [InlineData(OutboxWriterMode.Array)]
    [InlineData(OutboxWriterMode.Batch)]
    [InlineData(OutboxWriterMode.Copy)]
    public async Task CommitDuration_WithAListener_AddsNoAllocationToACommit(OutboxWriterMode mode)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        var provider = Provider(source, mode);
        var next = 0;

        async Task<long> CommitAsync()
        {
            var message = Message(next++);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await using (var unit = await provider.CreateUnitOfWorkAsync())
            {
                unit.AddOutboxMessage(message);
                await unit.CommitAsync();
            }
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        const int Rounds = 9;
        long recorded = 0, baseline = 0;
        // The count is process-wide and other tests allocate in parallel, so a noisy round is repeated.
        const int Limit = 24;
        var extra = await WarmAllocation.MeasureAsync(async () =>
        {
            for (var i = 0; i < 8; i++) await CommitAsync();
            var without = new long[Rounds];
            var with = new long[Rounds];
            for (var round = 0; round < Rounds; round++)
            {
                without[round] = await CommitAsync();
                using var listener = new MeterListener();
                listener.InstrumentPublished = (published, l) =>
                {
                    if (published.Meter.Name == OutboxInstrumentation.MeterName && published.Name == "outbox.commit_duration") l.EnableMeasurementEvents(published);
                };
                listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref recorded));
                listener.Start();
                with[round] = await CommitAsync();
            }
            Array.Sort(without);
            Array.Sort(with);
            baseline = without[Rounds / 2];
            return (double)(with[Rounds / 2] - without[Rounds / 2]);
        }, Limit);

        Assert.True(Interlocked.Read(ref recorded) >= Rounds, $"The listener heard {recorded} commit times.");
        // The smallest object is 24 B, so this allows none per commit.
        Assert.True(extra < Limit, $"A commit with a listener allocated {extra} B more than one without ({baseline} B).");
    }

    public static TheoryData<string> CommitWriters() =>
        new() { "v1", "array", "copy", "v1-onetrip", "array-onetrip", "business", "ef", "interceptor", "interceptor-sync" };

    private static Task InCommitScope(Func<Task> commit)
    {
        CommitScope.Value = new object();
        // Task.Run so that a synchronous save cannot block the caller, which releases the lock that save waits for.
        try { return Task.Run(commit); }
        finally { CommitScope.Value = null; }
    }

    /// <summary>One commit of <paramref name="messages"/> through the named writer.</summary>
    private async Task CommitAsync(string writer, NpgsqlDataSource source, IReadOnlyList<ProductAddedEvent> messages,
        CancellationToken ct = default, IOutboxNotifier? notifier = null)
    {
        if (writer.StartsWith("interceptor", StringComparison.Ordinal))
        {
            var interceptor = new OutboxSaveChangesInterceptor(TestDataFactory.JsonOutboxSerializer, TimeProvider.System);
            await using var context = TestDbContextFactory.CreateDbContext(o => o.AddInterceptors(interceptor));
            foreach (var message in messages) OutboxSaveChangesInterceptor.AddPendingMessage(context, message);
            if (writer == "interceptor-sync") context.SaveChanges();
            else await context.SaveChangesAsync(ct);
            return;
        }
        await using var unit = await CreateAsync(writer == "business" ? "array" : writer, source, notifier);
        foreach (var message in messages) unit.AddOutboxMessage(message);
        // A SELECT reports -1 affected rows.
        if (writer == "business") await ((NpgsqlArrayOutboxUnitOfWork)unit).CommitAsync(new NpgsqlBatchCommand("SELECT 1"), -1, ct);
        else await unit.CommitAsync(ct);
    }

    /// <summary>Waits until a session waits for a lock on the first table an insert writes.</summary>
    private async Task WaitForLockWaiterAsync(NpgsqlDataSource source)
    {
        await using var waiting = source.CreateCommand(
            $"SELECT count(*) FROM pg_locks WHERE NOT granted AND relation = '{Tables.FirstInsert}'::regclass "
            + "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
        var patience = Stopwatch.StartNew();
        while ((long)(await waiting.ExecuteScalarAsync())! == 0)
        {
            Assert.True(patience.Elapsed < TimeSpan.FromSeconds(20), "No commit waited for the lock.");
            await Task.Delay(10);
        }
    }

    /// <summary>The commit times recorded in a flow that has the scope set.</summary>
    private sealed class ScopedDurations : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<double> _values = [];

        internal IReadOnlyList<double> Values { get { lock (_values) return [.. _values]; } }

        internal ScopedDurations(AsyncLocal<object?> scope)
        {
            _listener.InstrumentPublished = (published, listener) =>
            {
                if (published.Meter.Name == OutboxInstrumentation.MeterName && published.Name == "outbox.commit_duration")
                    listener.EnableMeasurementEvents(published);
            };
            _listener.SetMeasurementEventCallback<double>((_, value, _, _) =>
            {
                if (scope.Value is null) return;
                lock (_values) _values.Add(value);
            });
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class FailingTransactionFactory(DbContextOptions<FirstMicroserviceDbContext> options)
        : IDbContextFactory<FirstMicroserviceDbContext>
    {
        public FirstMicroserviceDbContext? Context { get; private set; }
        public FirstMicroserviceDbContext CreateDbContext() => Context = new FirstMicroserviceDbContext(options);
    }

    private sealed class FailTransactionStart : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Injected transaction startup failure.");
    }

    /// <summary>Fails the first command it sees, once, inside EF's save.</summary>
    private sealed class FailFirstCommand : DbCommandInterceptor
    {
        private int _failed;

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result) =>
            Interlocked.Exchange(ref _failed, 1) == 0 ? throw new InvalidOperationException("Injected command failure.") : result;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            new(ReaderExecuting(command, eventData, result));
    }

    private sealed class SleepingNotifier(TimeSpan sleep) : IOutboxNotifier
    {
        public ValueTask WaitAsync(CancellationToken ct) => throw new NotSupportedException();
        public int Calls { get; private set; }
        public void SignalNewMessages()
        {
            Calls++;
            Thread.Sleep(sleep);
        }
    }

    private sealed class RecordingNotifier(NpgsqlDataSource source, OutboxTestTables tables) : IOutboxNotifier
    {
        public ValueTask WaitAsync(CancellationToken ct) => throw new NotSupportedException();
        public int Calls { get; private set; }
        public long VisibleRows { get; private set; }
        public void SignalNewMessages()
        {
            Calls++;
            using var command = source.CreateCommand($"SELECT count(*) FROM {tables.State}");
            VisibleRows = (long)command.ExecuteScalar()!;
        }
    }

}

[Collection(Name)]
public sealed class SingleTableOutboxWriterPerformanceContractTests(LayoutDatabases databases, ITestOutputHelper output) : OutboxWriterPerformanceContractTests(databases, OutboxStorageLayout.SingleTable, output)
{
    internal const string Name = "OutboxWriterPerformanceContractTests";
}

[Collection(SingleTableOutboxWriterPerformanceContractTests.Name)]
public sealed class SplitOutboxWriterPerformanceContractTests(LayoutDatabases databases, ITestOutputHelper output) : OutboxWriterPerformanceContractTests(databases, OutboxStorageLayout.Split, output);

[CollectionDefinition(SingleTableOutboxWriterPerformanceContractTests.Name)]
public sealed class OutboxWriterPerformanceContractTestsCollection : ICollectionFixture<LayoutDatabases>;
