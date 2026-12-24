using System.Buffers;
using System.Data.Common;
using System.Diagnostics;
using DotNext.Buffers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using Princz.Outbox.Persistence.EFCore;
using Princz.Outbox.Persistence.Npgsql;

namespace Princz.Outbox.Test.TestCases;

public abstract class OutboxWriterPerformanceContractTests(LayoutDatabases databases, OutboxStorageLayout layout) : LayoutDbTestBase(databases, layout)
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
                TimeProvider.System, notifier, writerMode: mode, commitWithInsert: true, layout: Layout).CreateUnitOfWorkAsync();
        }
        if (writer == "copy")
        {
            var provider = new NpgsqlOutboxUnitOfWorkProvider(dataSource, TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System, notifier, OutboxWriterMode.Copy, layout: Layout);
            return await provider.CreateUnitOfWorkAsync();
        }
        if (writer == "array")
        {
            var provider = new NpgsqlOutboxUnitOfWorkProvider(dataSource, TestDataFactory.JsonOutboxSerializer,
                TimeProvider.System, notifier, OutboxWriterMode.Array, layout: Layout);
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
            buffer, TimeProvider.System, notifier) { Sql = OutboxLayoutSql.For(Layout) };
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
        new(source, TestDataFactory.JsonOutboxSerializer, TimeProvider.System, notifier, writerMode: mode, layout: Layout);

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
        await using var listener = new NpgsqlOutboxNotifier(source, channel);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await listener.WaitAsync(patience.Token);
        Assert.Equal(1, listener.Connections);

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
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, serializers, TimeProvider.System, writerMode: OutboxWriterMode.Array, layout: Layout);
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
            $"SELECT DISTINCT content_format FROM {(Layout == OutboxStorageLayout.Split ? "outbox.outbox_message_records" : "outbox.outbox_messages")} ORDER BY 1");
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
        await using var one = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        await using var two = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=2");
        // Two idle connections, which the pool hands out in turn: each unit of `two` gets the other one (asserted below).
        await using (await two.OpenConnectionAsync())
        await using (await two.OpenConnectionAsync()) { }
        var staying = Provider(one, OutboxWriterMode.Array);
        var moving = Provider(two, OutboxWriterMode.Array);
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

        // Warm-up: each connection prepares the insert, and the JIT settles.
        for (var i = 0; i < 4; i++)
        {
            await CommitAsync(staying);
            await CommitAsync(moving);
        }
        const int Rounds = 9;
        var stay = new long[Rounds];
        var move = new long[Rounds];
        var backends = new int[Rounds];
        for (var round = 0; round < Rounds; round++)
        {
            stay[round] = (await CommitAsync(staying)).Bytes;
            (move[round], backends[round]) = await CommitAsync(moving);
        }
        for (var round = 1; round < Rounds; round++)
            Assert.NotEqual(backends[round - 1], backends[round]);
        Array.Sort(stay);
        Array.Sort(move);
        var extra = move[Rounds / 2] - stay[Rounds / 2];
        Assert.True(extra < 500, $"A commit on another connection allocated {extra} B more than one on the same ({stay[Rounds / 2]} B).");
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
            TimeProvider.System, writerMode: OutboxWriterMode.Array, layout: Layout);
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
    [InlineData("ef")]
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
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => commit);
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
            TimeProvider.System, null, writerMode: OutboxWriterMode.Array, commitWithInsert: true, layout: Layout);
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
            TimeProvider.System, null, writerMode: OutboxWriterMode.Copy, commitWithInsert: true));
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
    // says to create the unit inside the strategy; this test shows if EF's behaviour ever changes. The outbox insert runs
    // before the save, so the context maps this layout's tables.
    [Fact]
    public async Task EFProvider_RetryingStrategy_RejectsTheCommitAndSavesNothing()
    {
        await ResetAsync();
        var factory = new OutboxContentColumnsTests.Factory<FirstMicroserviceDbContext>(() =>
            TestDbContextFactory.CreateDbContext(static options => options.UseNpgsql(static postgres => postgres.EnableRetryOnFailure())));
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

    // The messages wait in the unit's buffer, not in the change tracker, until the commit inserts them: a save that the
    // caller makes during the unit writes the business rows only, and the context reads none of the unit's outbox rows.
    [Fact]
    public async Task EFUnitOfWork_Messages_StayUntracked_UntilTheCommitInsertsThem()
    {
        await ResetAsync();
        var name = $"caller-save-{OutboxMessageIds.New()}";
        var context = TestDbContextFactory.CreateDbContext();
        await using (var unit = await UnitAsync(context))
        {
            context.Products.Add(new Product { Name = name });
            unit.AddOutboxMessage(Message(1));
            Assert.Empty(context.ChangeTracker.Entries<OutboxMessageEntity>());

            await context.SaveChangesAsync();
            Assert.Equal(1, await context.Products.CountAsync(x => x.Name == name));
            Assert.Equal(0, await context.OutboxMessages.CountAsync());

            unit.AddOutboxMessage(Message(2));
            await unit.CommitAsync();
        }

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(new[] { 1, 2 }, (await observer.OutboxMessages.ToListAsync()).Select(row => Stored(row).Id).Order());
        Assert.Equal(1, await observer.Products.CountAsync(x => x.Name == name));
    }

    // The commit saves even when nothing is tracked: an OutboxSaveChangesInterceptor on the context adds its pending
    // messages in that save, beside the unit's insert. One signal, after both are committed.
    [Fact]
    public async Task EFUnitOfWork_InterceptorMessagesWithoutTrackedChanges_AreSavedWithTheUnitsMessages()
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

    // A serializer that throws part way adds no row, and the bytes it wrote do not shift the payloads of later messages.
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

    // A failed outbox insert throws what a failed save of tracked rows threw, and the business rows saved before it roll back.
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

    // The insert runs before the save, so a failed insert never reaches OutboxSaveChangesInterceptor: its pending message
    // stays pending, and the next unit in the same flow writes it once.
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

    // A message added to the unit is sent when the unit commits, also when the caller saved it with business rows and then
    // rolled those back to a savepoint: the rollback cannot reach the unit's buffer.
    [Fact]
    public async Task EFUnitOfWork_RollbackToSavepoint_StillSendsTheUnitsMessage()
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
            await unit.CommitAsync();
        }

        await using var observer = TestDbContextFactory.CreateDbContext();
        Assert.Equal(0, await observer.Products.CountAsync(x => x.Name == name));
        Assert.Equal(new[] { 1 }, (await observer.OutboxMessages.ToListAsync()).Select(row => Stored(row).Id));
    }

    // The outbox insert is an Npgsql command, so it takes the context's command timeout by hand, as EF's own commands do.
    // SHARE mode blocks the insert but not its prepare.
    [Fact]
    public async Task EFUnitOfWork_BlockedOutboxInsert_TimesOutAfterTheContextsCommandTimeout()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var blocker = await source.OpenConnectionAsync();
        await using var blockTransaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"LOCK TABLE {Tables.FirstInsert} IN SHARE MODE", blocker, blockTransaction))
            await command.ExecuteNonQueryAsync();
        var context = TestDbContextFactory.CreateDbContext();
        context.Database.SetCommandTimeout(1);
        var watch = Stopwatch.StartNew();
        await using (var unit = await UnitAsync(context))
        {
            unit.AddOutboxMessage(Message(1));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => unit.CommitAsync().AsTask());
            Assert.IsAssignableFrom<NpgsqlException>(error.InnerException);
        }
        // The connection's default is 30 s.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"The insert waited {watch.Elapsed}.");
    }

    // Tracked rows cost several KB each (B18). The array insert writes the payloads into the pooled buffer, so past warm-up a
    // message more costs next to nothing.
    [Fact]
    public async Task EFUnitOfWork_SteadyState_AllocatesLittlePerMessage()
    {
        await ResetAsync();
        const int Small = 1, Large = 65, Rounds = 6, Limit = 300;
        var next = 0;
        var messages = new Queue<ProductAddedEvent>();

        async Task<long> CommitAsync(int count)
        {
            var context = TestDbContextFactory.CreateDbContext();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await using (var unit = await UnitAsync(context))
            {
                context.Products.Add(new Product { Name = "steady" });
                for (var i = 0; i < count; i++) unit.AddOutboxMessage(messages.Dequeue());
                await unit.CommitAsync();
            }
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        var perMessage = await WarmAllocation.MeasureAsync(async () =>
        {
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
        Assert.True(perMessage < Limit, $"Each message beyond the first allocated {perMessage:F0} bytes.");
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
public sealed class SingleTableOutboxWriterPerformanceContractTests(LayoutDatabases databases) : OutboxWriterPerformanceContractTests(databases, OutboxStorageLayout.SingleTable)
{
    internal const string Name = "OutboxWriterPerformanceContractTests";
}

[Collection(SingleTableOutboxWriterPerformanceContractTests.Name)]
public sealed class SplitOutboxWriterPerformanceContractTests(LayoutDatabases databases) : OutboxWriterPerformanceContractTests(databases, OutboxStorageLayout.Split);

[CollectionDefinition(SingleTableOutboxWriterPerformanceContractTests.Name)]
public sealed class OutboxWriterPerformanceContractTestsCollection : ICollectionFixture<LayoutDatabases>;
