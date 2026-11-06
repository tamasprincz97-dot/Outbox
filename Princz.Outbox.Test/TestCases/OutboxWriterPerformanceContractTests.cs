using System.Buffers;
using System.Data.Common;
using DotNext.Buffers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NpgsqlTypes;
using Princz.Outbox.Outbox.UnitOfWork;
using Princz.Outbox.Outbox.UnitOfWork.EFCore;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql;
using Princz.Outbox.Outbox.UnitOfWork.Npgsql.Pooling;
using Princz.Outbox.Outbox.BackgroundService;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Test.ExampleServices.FirstMicroservice.Entities;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

public sealed class OutboxWriterPerformanceContractTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    private static ProductAddedEvent Message(int index) => new()
    {
        Id = index, Name = $"message-{index}", CreationDate = DateTime.UtcNow, OutboxMessageId = Guid.NewGuid(),
    };

    private async Task ResetAsync()
    {
        using var context = TestDbContextFactory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync("TRUNCATE outbox.outbox_messages CASCADE");
    }

    private async Task<IOutboxUnitOfWork> CreateAsync(string writer, NpgsqlDataSource dataSource,
        IOutboxMessageIdGenerator? generator = null, IOutboxNotifier? notifier = null)
    {
        generator ??= new CysharpUlidMessageIdGenerator();
        if (writer.EndsWith("-onetrip", StringComparison.Ordinal))
        {
            var mode = writer[0] == 'a' ? OutboxWriterMode.Array : writer == "v2-onetrip" ? OutboxWriterMode.Prepared : OutboxWriterMode.Compatibility;
            return await new NpgsqlOutboxUnitOfWorkProvider(dataSource, TestDataFactory.JsonOutboxSerializer, generator,
                TimeProvider.System, notifier, writerMode: mode, commitWithInsert: true).CreateUnitOfWork();
        }
        if (writer == "copy")
        {
            var provider = new NpgsqlOutboxUnitOfWorkProvider(dataSource, TestDataFactory.JsonOutboxSerializer,
                generator, TimeProvider.System, notifier, useBinaryCopy: true);
            return await provider.CreateUnitOfWork();
        }
        if (writer == "array")
        {
            var provider = new NpgsqlOutboxUnitOfWorkProvider(dataSource, TestDataFactory.JsonOutboxSerializer,
                generator, TimeProvider.System, notifier, useArrayInsert: true);
            return await provider.CreateUnitOfWork();
        }
        if (writer == "ef")
            return await new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(TestDbContextFactory,
                TestDataFactory.JsonOutboxSerializer, generator, TimeProvider.System, notifier).CreateUnitOfWork();

        var connection = await dataSource.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        var buffer = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
        return writer == "v2"
            ? new NpgsqlOutboxUnitOfWorkV2(connection, transaction, TestDataFactory.JsonOutboxSerializer,
                generator, buffer, TimeProvider.System, notifier)
            : new NpgsqlOutboxUnitOfWork(connection, transaction, TestDataFactory.JsonOutboxSerializer,
                generator, buffer, TimeProvider.System, notifier);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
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
    [InlineData("v2")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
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
            .Deserialize(row.Content, typeof(ProductAddedEvent))!).OrderBy(message => message.Id).ToArray();
        Assert.Equal(130, messages.Length);
        for (var i = 0; i < messages.Length; i++)
            Assert.Equal($"message-{i}", messages[i].Name);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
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
    [InlineData("v2")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_FailedCommit_RollsBackAndRejectsMoreWork(string writer)
    {
        await ResetAsync();
        var id = Guid.NewGuid();
        using (var context = TestDbContextFactory.CreateDbContext())
        {
            context.OutboxMessages.Add(new() { Id = id, OccurredOnUtc = DateTime.UtcNow,
                TypeId = TestDataFactory.ProductAddedEventTypeId, Content = "existing"u8.ToArray() });
            await context.SaveChangesAsync();
        }
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source);
        await using var unit = await CreateAsync(writer, source, new FixedIdGenerator(id), notifier);
        unit.AddOutboxMessage(Message(1));

        var error = await Record.ExceptionAsync(() => unit.CommitAsync());
        var databaseError = error as PostgresException ?? error?.InnerException as PostgresException;
        Assert.Equal(PostgresErrorCodes.UniqueViolation, databaseError?.SqlState);
        Assert.Equal(0, notifier.Calls);
        Assert.Throws<InvalidOperationException>(() => unit.AddOutboxMessage(Message(2)));
    }

    [Fact]
    public void BatchCommandPool_Return_ClearsPayloadReferences()
    {
        var policy = new NpgsqlBatchCommandPoolingPolicy();
        var command = policy.Create();
        ((NpgsqlParameter<ReadOnlyMemory<byte>>)command.Parameters[3]).TypedValue = new byte[8192];

        Assert.True(policy.Return(command));

        Assert.True(((NpgsqlParameter<ReadOnlyMemory<byte>>)command.Parameters[3]).TypedValue.IsEmpty);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_Notifier_ObservesOnlyCommittedRows(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source);
        await using var unit = await CreateAsync(writer, source, notifier: notifier);
        unit.AddOutboxMessage(Message(1));
        Assert.Equal(0, notifier.Calls);

        await unit.CommitAsync();

        Assert.Equal(1, notifier.Calls);
        Assert.Equal(1, notifier.VisibleRows);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_CanceledCommit_DoesNotNotify(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source);
        await using var unit = await CreateAsync(writer, source, notifier: notifier);
        unit.AddOutboxMessage(Message(1));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unit.CommitAsync(cancellation.Token));
        await unit.DisposeAsync();

        Assert.Equal(0, notifier.Calls);
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Empty(await context.OutboxMessages.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V2_Commit_ReturnsEveryRentedCommandWithoutPayloadReferences(bool fail)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var pool = new TrackingCommandPool();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var unit = new NpgsqlOutboxUnitOfWorkV2(connection, transaction, TestDataFactory.JsonOutboxSerializer,
            fail ? new FixedIdGenerator(Guid.NewGuid()) : new CysharpUlidMessageIdGenerator(),
            new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared),
            TimeProvider.System, commandPool: pool);
        for (var i = 0; i < 40; i++) unit.AddOutboxMessage(Message(i));

        if (fail)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => unit.CommitAsync());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        }
        else await unit.CommitAsync();

        Assert.Equal(40, pool.Gets);
        Assert.Equal(pool.Gets, pool.Returns);
    }

    [Fact]
    public async Task ArrayWriter_ReusedProvider_DoesNotRetainPreviousPayloads()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer,
            new CysharpUlidMessageIdGenerator(), TimeProvider.System, useArrayInsert: true);
        for (var batch = 1; batch <= 8; batch++)
        {
            await using var unit = await provider.CreateUnitOfWork();
            for (var i = 0; i < batch; i++)
                unit.AddOutboxMessage(Message(batch * 10 + i));
            if (batch % 2 == 0) await unit.CommitAsync();
        }

        using var context = TestDbContextFactory.CreateDbContext();
        var rows = await context.OutboxMessages.ToListAsync();
        var ids = rows.Select(row => ((ProductAddedEvent)TestDataFactory.JsonOutboxSerializer
            .Deserialize(row.Content, typeof(ProductAddedEvent))!).Id).Order().ToArray();
        Assert.Equal(new[] { 20, 21, 40, 41, 42, 43, 60, 61, 62, 63, 64, 65, 80, 81, 82, 83, 84, 85, 86, 87 }, ids);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("ef")]
    [InlineData("array")]
    [InlineData("copy")]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
    [InlineData("array-onetrip")]
    public async Task Writer_DisposeDuringBlockedCommit_WaitsUntilPayloadIsWritten(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var blocker = await source.OpenConnectionAsync();
        await using var blockTransaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("LOCK TABLE outbox.outbox_messages IN ACCESS EXCLUSIVE MODE", blocker, blockTransaction))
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
            .Deserialize(row.Content, typeof(ProductAddedEvent))!).Name);
    }

    [Theory]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
    [InlineData("array-onetrip")]
    public async Task OneTrip_DeferredConstraintFailingAtCommit_SavesNothing(string writer)
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new RecordingNotifier(source);
        await using var unit = await CreateAsync(writer, source, notifier: notifier);
        var npgsql = (INpgsqlOutboxUnitOfWork)unit;
        await using (var command = new NpgsqlCommand("""
            CREATE TEMP TABLE deferred_parent (id int PRIMARY KEY) ON COMMIT DROP;
            CREATE TEMP TABLE deferred_child (parent int REFERENCES deferred_parent DEFERRABLE INITIALLY DEFERRED) ON COMMIT DROP;
            INSERT INTO deferred_child VALUES (1);
            """, npgsql.Connection, npgsql.Transaction))
            await command.ExecuteNonQueryAsync();
        unit.AddOutboxMessage(Message(1));

        var error = await Assert.ThrowsAsync<PostgresException>(() => unit.CommitAsync());

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        await unit.DisposeAsync();
        Assert.Equal(0, notifier.Calls);
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Empty(await context.OutboxMessages.ToListAsync());
    }

    [Theory]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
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

        var error = await Assert.ThrowsAsync<PostgresException>(() => unit.CommitAsync());

        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, error.SqlState);
        await unit.DisposeAsync();
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Empty(await context.OutboxMessages.ToListAsync());
    }

    [Theory]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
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

        await using var count = source.CreateCommand("SELECT count(*) FROM outbox.outbox_messages");
        Assert.Equal(4L, await count.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("v1-onetrip")]
    [InlineData("v2-onetrip")]
    [InlineData("array-onetrip")]
    public async Task OneTrip_TokenCancelledDuringBlockedInsert_SavesNothing(string writer)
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
        await using (var command = new NpgsqlCommand("LOCK TABLE outbox.outbox_messages IN ACCESS EXCLUSIVE MODE", blocker, blockTransaction))
            await command.ExecuteNonQueryAsync();
        await using var unit = await CreateAsync(writer, writers);
        unit.AddOutboxMessage(Message(1));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unit.CommitAsync(cancellation.Token));

        await blockTransaction.RollbackAsync();
        await unit.DisposeAsync();
        using var context = TestDbContextFactory.CreateDbContext();
        Assert.Single(await context.OutboxMessages.ToListAsync());
    }

    [Fact]
    public async Task OneTrip_ArrayWriter_SavesOnlyOnSuccess_AndLeavesRowsUnowned()
    {
        await ResetAsync();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var id = Guid.NewGuid();
        NpgsqlOutboxUnitOfWorkProvider Provider() => new(source, TestDataFactory.JsonOutboxSerializer, new FixedIdGenerator(id),
            TimeProvider.System, null, writerMode: OutboxWriterMode.Array, commitWithInsert: true);
        await using (var saved = await Provider().CreateUnitOfWork())
        {
            saved.AddOutboxMessage(Message(1));
            await saved.CommitAsync();
        }
        await using (var duplicate = await Provider().CreateUnitOfWork())
        {
            duplicate.AddOutboxMessage(Message(2));
            await Assert.ThrowsAsync<PostgresException>(() => duplicate.CommitAsync());
        }

        await using var rows = source.CreateCommand("SELECT count(*) FROM outbox.outbox_messages");
        Assert.Equal(1L, await rows.ExecuteScalarAsync());
        // A writer takes no ownership, so the committed row is free for any dispatcher to read.
        await using var owned = source.CreateCommand("SELECT count(*) FROM outbox.outbox_messages WHERE locked_by IS NOT NULL OR leased_until IS NOT NULL");
        Assert.Equal(0L, await owned.ExecuteScalarAsync());
    }

    [Fact]
    public async Task PublishAfterCommitProvider_IsRejected()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
#pragma warning disable CS0618 // The retired mode is what this rejects.
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, new CysharpUlidMessageIdGenerator(),
            TimeProvider.System, null, writerMode: OutboxWriterMode.PublishAfterCommit);
#pragma warning restore CS0618

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CreateUnitOfWork().AsTask());
    }

    [Fact]
    public async Task OneTrip_WithBinaryCopy_IsRejected()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var provider = new NpgsqlOutboxUnitOfWorkProvider(source, TestDataFactory.JsonOutboxSerializer, new CysharpUlidMessageIdGenerator(),
            TimeProvider.System, null, writerMode: OutboxWriterMode.Copy, commitWithInsert: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CreateUnitOfWork().AsTask());
    }

    [Fact]
    public async Task EFProvider_FailedTransactionStartup_DisposesCreatedContext()
    {
        var factory = new FailingTransactionFactory(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString).AddInterceptors(new FailTransactionStart()).Options);
        var provider = new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(factory,
            TestDataFactory.JsonOutboxSerializer, new CysharpUlidMessageIdGenerator(), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CreateUnitOfWork().AsTask());

        Assert.NotNull(factory.Context);
        Assert.Throws<ObjectDisposedException>(() => factory.Context.Products.Add(new() { Name = "after-failure" }));
    }

    // The caller owns this transaction's lifetime, so the provider can't run it as one retriable
    // unit. The README states this limit; this test shows if EF's behaviour ever changes.
    [Fact]
    public async Task EFProvider_RetryingStrategy_RejectsTheCommitAndSavesNothing()
    {
        await ResetAsync();
        var factory = new FailingTransactionFactory(new DbContextOptionsBuilder<FirstMicroserviceDbContext>()
            .UseNpgsql(TestDbContextFactory.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()).Options);
        var provider = new EFCoreOutboxUnitOfWorkProvider<FirstMicroserviceDbContext>(factory,
            TestDataFactory.JsonOutboxSerializer, new CysharpUlidMessageIdGenerator(), TimeProvider.System);
        await using var unitOfWork = await provider.CreateUnitOfWork();
        unitOfWork.AddOutboxMessage(new ProductAddedEvent { Id = 1, Name = "retrying", CreationDate = DateTime.UtcNow, OutboxMessageId = Guid.NewGuid() });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.CommitAsync());

        Assert.Contains("does not support user-initiated transactions", failure.Message);
        await using var context = TestDbContextFactory.CreateDbContext();
        Assert.False(await context.OutboxMessages.AnyAsync());
    }

    [Fact]
    public async Task V2_SeparateDataSources_DoNotReuseAnotherConnectorsPreparedStatement()
    {
        await ResetAsync();
        await using var first = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Application Name=writer-first;Maximum Pool Size=1");
        await using var second = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Application Name=writer-second;Maximum Pool Size=1");
        for (var operation = 0; operation < 6; operation++)
        {
            await using var unit = await CreateAsync("v2", operation % 2 == 0 ? first : second);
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

    private sealed class RecordingNotifier(NpgsqlDataSource source) : IOutboxNotifier
    {
        public int Calls { get; private set; }
        public long VisibleRows { get; private set; }
        public void SignalNewMessages()
        {
            Calls++;
            using var command = source.CreateCommand("SELECT count(*) FROM outbox.outbox_messages");
            VisibleRows = (long)command.ExecuteScalar()!;
        }
    }

    private sealed class TrackingCommandPool : ObjectPool<NpgsqlBatchCommand>
    {
        private readonly ObjectPool<NpgsqlBatchCommand> _inner = new DefaultObjectPool<NpgsqlBatchCommand>(new NpgsqlBatchCommandPoolingPolicy());
        public int Gets { get; private set; }
        public int Returns { get; private set; }
        public override NpgsqlBatchCommand Get() { Gets++; return _inner.Get(); }
        public override void Return(NpgsqlBatchCommand item)
        {
            Assert.True(((NpgsqlParameter<ReadOnlyMemory<byte>>)item.Parameters[3]).TypedValue.IsEmpty);
            Returns++;
            _inner.Return(item);
        }
    }

    private sealed class FixedIdGenerator(Guid id) : IOutboxMessageIdGenerator
    {
        public Guid GenerateNewMessageId() => id;
        public Guid GenerateNewMessageId(DateTimeOffset idTimestamp) => id;
    }
}
