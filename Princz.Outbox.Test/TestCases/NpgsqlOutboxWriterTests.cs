using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Serialization.MessagePack;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// <see cref="NpgsqlOutboxWriter"/> inserts events in a transaction the caller owns and never ends it: the events commit or
/// roll back with the caller's own writes. Runs on the layout OUTBOX_TEST_LAYOUT selects.
/// </summary>
public sealed class NpgsqlOutboxWriterTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture), IAsyncLifetime
{
    public sealed record WriterEvent(Guid OutboxMessageId, Guid? CorrelationId, string Text) : IOutboxEvent, IOutboxCorrelated;

    public sealed record UnregisteredEvent(Guid OutboxMessageId) : IOutboxEvent;

    private const int ConsumerId = 7_801;
    private static OutboxTestTables Tables => TestLayout.Tables;

    internal static readonly IOutboxSerializer Serializer = new OutboxSerializers(new SystemTextJsonOutboxSerializer(new()),
        s => s.For<OutboxWriterPerformanceContractTests.SelectorEvent>(MessagePackOutboxSerializer.CreateRabbitMqDefault(useLz4: false)));

    public async Task InitializeAsync()
    {
        MessageTypeHelper.Add(9871, typeof(WriterEvent));
        MessageTypeHelper.Add(9601, typeof(OutboxWriterPerformanceContractTests.SelectorEvent));
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var create = source.CreateCommand("CREATE TABLE IF NOT EXISTS writer_orders (id uuid PRIMARY KEY)");
        await create.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task CallerCommits_StoresTheBusinessRowAndTheEvents_AsTheArrayUnitWritesThem()
    {
        var order = Guid.CreateVersion7();
        var correlation = Guid.CreateVersion7();
        var correlated = new WriterEvent(OutboxMessageIds.New(), correlation, "first");
        var plain = new WriterEvent(OutboxMessageIds.New(), null, "second");
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        string traceParent;
        using var enqueued = new OutboxContentColumnsTests.MeasuredCounter("outbox.messages_enqueued");

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertOrderAsync(connection, transaction, order);
            using (var activity = new Activity("own-transaction").SetIdFormat(ActivityIdFormat.W3C))
            {
                activity.ActivityTraceFlags = ActivityTraceFlags.Recorded;
                activity.Start();
                traceParent = activity.Id!;
                await Writer().InsertAsync(connection, transaction, [correlated, plain]);
            }
            await transaction.CommitAsync();
        }

        Assert.Equal(2, enqueued.Total);
        Assert.True(await OrderExistsAsync(order));
        foreach (var message in new[] { correlated, plain })
        {
            var row = await ReadRowAsync(message.OutboxMessageId);
            var serializer = Serializer.For(typeof(WriterEvent));
            var (content, encoding) = serializer.Serialize(message, typeof(WriterEvent));
            Assert.Equal(9871, row.TypeId);
            Assert.Equal((short)serializer.Format, row.Format);
            Assert.Equal((short)encoding, row.Encoding);
            Assert.Equal(content, row.Content);
            Assert.Equal(traceParent, row.TraceParent);
            Assert.Equal(message.CorrelationId, row.Correlation);
        }
    }

    [Fact]
    public async Task CallerRollsBack_StoresNeitherTheBusinessRowNorTheEvent()
    {
        var order = Guid.CreateVersion7();
        var message = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertOrderAsync(connection, transaction, order);
            await Writer().InsertAsync(connection, transaction, [message]);
            await transaction.RollbackAsync();
        }

        Assert.False(await OrderExistsAsync(order));
        Assert.Equal(0L, await CountEventsAsync(message.OutboxMessageId));
    }

    [Fact]
    public async Task AfterAnInsert_TheConnectionStaysOpen_AndASecondInsertCommitsWithTheFirst()
    {
        var (first, second) = (Event(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await writer.InsertAsync(connection, transaction, [first]);
            Assert.Equal(System.Data.ConnectionState.Open, connection.State);
            Assert.Same(connection, transaction.Connection);
            Assert.Equal(1L, await ScalarAsync<long>(connection, transaction, "SELECT 1::bigint"));
            await writer.InsertAsync(connection, transaction, [second]);
            await transaction.CommitAsync();
        }

        Assert.Equal(2L, await CountEventsAsync(first.OutboxMessageId, second.OutboxMessageId));
    }

    // Npgsql starts one activity per command it executes; the statement is prepared on the connection first, so only the
    // second call is counted.
    [Fact]
    public async Task TwoTypesWithTwoFormats_TakeOneStatement()
    {
        var json = Event();
        var messagePack = new OutboxWriterPerformanceContractTests.SelectorEvent(OutboxMessageIds.New(), 7);
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await writer.InsertAsync(connection, transaction, [Event(), new OutboxWriterPerformanceContractTests.SelectorEvent(OutboxMessageIds.New(), 1)]);
            Assert.Equal(1, await CountCommandsAsync(() => writer.InsertAsync(connection, transaction, [json, messagePack]).AsTask()));
            await transaction.CommitAsync();
        }

        Assert.Equal((short)OutboxContentFormat.Json, (await ReadRowAsync(json.OutboxMessageId)).Format);
        Assert.Equal((short)OutboxContentFormat.MessagePack, (await ReadRowAsync(messagePack.OutboxMessageId)).Format);
    }

    public static TheoryData<string> Refused => ["empty", "null", "null element", "unregistered", "empty id", "canceled"];

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task RefusedOrEmptyCall_SendsNothing_AndTheTransactionStaysUsable(string call)
    {
        var order = Guid.CreateVersion7();
        var valid = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertOrderAsync(connection, transaction, order);
            Func<Task> insert = call switch
            {
                "empty" => () => writer.InsertAsync(connection, transaction, []).AsTask(),
                "null" => () => writer.InsertAsync(connection, transaction, null!).AsTask(),
                "null element" => () => writer.InsertAsync(connection, transaction, [valid, null!]).AsTask(),
                "unregistered" => () => writer.InsertAsync(connection, transaction, [valid, new UnregisteredEvent(OutboxMessageIds.New())]).AsTask(),
                "empty id" => () => writer.InsertAsync(connection, transaction, [valid, new WriterEvent(Guid.Empty, null, "no id")]).AsTask(),
                _ => () => writer.InsertAsync(connection, transaction, [valid], new CancellationToken(canceled: true)).AsTask(),
            };
            var commands = await CountCommandsAsync(async () =>
            {
                switch (call)
                {
                    case "empty": await insert(); break;
                    case "null" or "null element": await Assert.ThrowsAsync<ArgumentNullException>(insert); break;
                    case "unregistered": await Assert.ThrowsAsync<InvalidOperationException>(insert); break;
                    case "empty id": await Assert.ThrowsAsync<ArgumentException>(insert); break;
                    default: await Assert.ThrowsAnyAsync<OperationCanceledException>(insert); break;
                }
            });
            Assert.Equal(0, commands);
            await transaction.CommitAsync();
        }

        Assert.True(await OrderExistsAsync(order));
        Assert.Equal(0L, await CountEventsAsync(valid.OutboxMessageId));
    }

    [Fact]
    public async Task FinishedTransaction_Throws_AndSendsNothing()
    {
        var message = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var connection = await source.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        await transaction.CommitAsync();

        Assert.Equal(0, await CountCommandsAsync(() =>
            Assert.ThrowsAsync<InvalidOperationException>(() => Writer().InsertAsync(connection, transaction, [message]).AsTask())));
        await transaction.DisposeAsync();
        Assert.Equal(1L, await ScalarAsync<long>(connection, null, "SELECT 1::bigint"));
        Assert.Equal(0L, await CountEventsAsync(message.OutboxMessageId));
    }

    // Npgsql hands one transaction object per physical connection to every BeginTransaction on it, so a reference kept after
    // disposal is another caller's transaction once the pool gives the connection out again.
    [Fact]
    public async Task DisposedTransactionReusedByAnotherCaller_IsRefused()
    {
        var message = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=1");
        var stale = await source.OpenConnectionAsync();
        var staleTransaction = await stale.BeginTransactionAsync();
        await staleTransaction.CommitAsync();
        await staleTransaction.DisposeAsync();
        await stale.DisposeAsync();

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.Same(transaction, staleTransaction);
            await Assert.ThrowsAsync<ArgumentException>(() => Writer().InsertAsync(stale, staleTransaction, [message]).AsTask());
            await transaction.CommitAsync();
        }

        Assert.Equal(0L, await CountEventsAsync(message.OutboxMessageId));
    }

    // The insert waits on the unique index behind another transaction's uncommitted row with the same id, and the token is
    // canceled while it waits: the server cancels the statement, which aborts the caller's transaction.
    [Fact]
    public async Task CanceledWhileTheInsertRuns_AbortsTheTransaction_AndASavepointBeforeItKeepsIt()
    {
        var order = Guid.CreateVersion7();
        var (contended, after) = (Event(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();
        await using var holder = await source.OpenConnectionAsync();
        await using var held = await holder.BeginTransactionAsync();
        await writer.InsertAsync(holder, held, [contended]);

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertOrderAsync(connection, transaction, order);
            await transaction.SaveAsync("events");
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.InsertAsync(connection, transaction, [contended], cancel.Token).AsTask());
            var aborted = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<long>(connection, transaction, "SELECT 1::bigint"));
            Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, aborted.SqlState);
            await transaction.RollbackAsync("events");
            await writer.InsertAsync(connection, transaction, [after]);
            await transaction.CommitAsync();
        }
        await held.RollbackAsync();

        Assert.True(await OrderExistsAsync(order));
        Assert.Equal(1L, await CountEventsAsync(contended.OutboxMessageId, after.OutboxMessageId));
        Assert.Equal(1L, await CountEventsAsync(after.OutboxMessageId));
    }

    [Fact]
    public async Task FailedInsert_Throws_AndASavepointBeforeItKeepsTheTransaction()
    {
        var order = Guid.CreateVersion7();
        var (duplicate, after) = (Event(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await writer.InsertAsync(connection, transaction, [duplicate]);
            await transaction.CommitAsync();
        }

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertOrderAsync(connection, transaction, order);
            await transaction.SaveAsync("events");
            var error = await Assert.ThrowsAsync<PostgresException>(() => writer.InsertAsync(connection, transaction, [duplicate]).AsTask());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
            await transaction.RollbackAsync("events");
            await writer.InsertAsync(connection, transaction, [after]);
            await transaction.CommitAsync();
        }

        Assert.True(await OrderExistsAsync(order));
        Assert.Equal(2L, await CountEventsAsync(duplicate.OutboxMessageId, after.OutboxMessageId));
    }

    // The guide warns against this: Npgsql's CommitAsync on an aborted transaction rolls back without throwing.
    [Fact]
    public async Task FailedInsert_ThenCommit_DoesNotThrow_AndLosesTheBusinessRow()
    {
        var order = Guid.CreateVersion7();
        var duplicate = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var writer = Writer();
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await writer.InsertAsync(connection, transaction, [duplicate]);
            await transaction.CommitAsync();
        }

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertOrderAsync(connection, transaction, order);
            var error = await Assert.ThrowsAsync<PostgresException>(() => writer.InsertAsync(connection, transaction, [duplicate]).AsTask());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
            await transaction.CommitAsync();
        }

        Assert.False(await OrderExistsAsync(order));
    }

    // Each task writes payloads of its own, so a pooled buffer shared by two calls would store one task's payload under
    // another task's id.
    [Fact]
    public async Task ManyTasksAtOnce_EachInItsOwnTransaction_StoreTheirOwnPayloads()
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString + ";Maximum Pool Size=16");
        var writer = Writer();
        var tasks = Enumerable.Range(0, 16).Select(task => Task.Run(async () =>
        {
            var written = new List<WriterEvent>();
            for (var round = 0; round < 10; round++)
            {
                WriterEvent[] messages = [.. Enumerable.Range(0, 1 + round % 3)
                    .Select(i => new WriterEvent(OutboxMessageIds.New(), null, $"task {task} round {round} event {i} " + new string('x', task * 50)))];
                await using var connection = await source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await writer.InsertAsync(connection, transaction, messages);
                await transaction.CommitAsync();
                written.AddRange(messages);
            }
            return written;
        })).ToArray();

        foreach (var message in (await Task.WhenAll(tasks)).SelectMany(m => m))
        {
            var (content, _) = Serializer.For(typeof(WriterEvent)).Serialize(message, typeof(WriterEvent));
            Assert.Equal(content, (await ReadRowAsync(message.OutboxMessageId)).Content);
        }
    }

    [Fact]
    public void NotifyCommitted_SignalsTheNotifier_AndSwallowsItsException()
    {
        var notifier = new CountingNotifier();
        new NpgsqlOutboxWriter(Serializer, TimeProvider.System, notifier, schema: TestSchema.Current).NotifyCommitted();
        Assert.Equal(1, notifier.Calls);

        var throwing = new CountingNotifier { Throw = true };
        new NpgsqlOutboxWriter(Serializer, TimeProvider.System, throwing, schema: TestSchema.Current).NotifyCommitted();
        Assert.Equal(1, throwing.Calls);

        new NpgsqlOutboxWriter(Serializer, TimeProvider.System, schema: TestSchema.Current).NotifyCommitted();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InboxClaimBusinessRowAndEvent_CommitOrRollBackTogether(bool commit)
    {
        var (messageId, order, message) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Event());
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await NpgsqlInbox.TryClaimAsync(connection, transaction, messageId, ConsumerId, TestSchema.Current));
            await InsertOrderAsync(connection, transaction, order);
            await Writer().InsertAsync(connection, transaction, [message]);
            if (commit) await transaction.CommitAsync();
            else await transaction.RollbackAsync();
        }

        await using var db = TestDbContextFactory.CreateDbContext();
        var markers = await db.InboxMessages.CountAsync(x => x.MessageId == messageId && x.ConsumerId == ConsumerId);
        var expected = commit ? 1 : 0;
        Assert.Equal(expected, markers);
        Assert.Equal(commit, await OrderExistsAsync(order));
        Assert.Equal(expected, await CountEventsAsync(message.OutboxMessageId));
    }

    // The layout comes from the registration: under Split, a writer with the SingleTable statement would find no table.
    [Fact]
    public async Task Registration_ResolvesOneWriter_ThatWritesTheRegisteredLayout()
    {
        var message = Event();
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        var notifier = new CountingNotifier();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Serializer);
        services.AddSingleton<IOutboxNotifier>(notifier);
        services.Configure<OutboxOptions>(o => o.MaxIdAge = TimeSpan.FromDays(1));
        services.AddTestSchema().AddNpgsqlOutboxServices(source);
        services.AddOutboxStorageLayout(TestLayout.Current);
        await using var provider = services.BuildServiceProvider();
        var writer = provider.GetRequiredService<NpgsqlOutboxWriter>();
        Assert.Same(writer, provider.GetRequiredService<NpgsqlOutboxWriter>());

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var old = new WriterEvent(Guid.CreateVersion7(DateTimeOffset.UtcNow.AddDays(-2)), null, "too old");
            await Assert.ThrowsAsync<ArgumentException>(() => writer.InsertAsync(connection, transaction, [old]).AsTask());
            await writer.InsertAsync(connection, transaction, [message]);
            await transaction.CommitAsync();
        }
        writer.NotifyCommitted();

        Assert.Equal(1, notifier.Calls);
        Assert.Equal(1L, await CountEventsAsync(message.OutboxMessageId));
    }

    private static NpgsqlOutboxWriter Writer() => new(Serializer, TimeProvider.System, layout: TestLayout.Current, schema: TestSchema.Current);

    private static WriterEvent Event() => new(OutboxMessageIds.New(), null, "event");

    internal static async Task InsertOrderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid order)
    {
        await using var insert = new NpgsqlCommand("INSERT INTO writer_orders (id) VALUES ($1)", connection, transaction)
            { Parameters = { new NpgsqlParameter<Guid> { TypedValue = order } } };
        await insert.ExecuteNonQueryAsync();
    }

    private async Task<bool> OrderExistsAsync(Guid order)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var select = source.CreateCommand("SELECT count(*) FROM writer_orders WHERE id = $1");
        select.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = order });
        return (long)(await select.ExecuteScalarAsync())! == 1;
    }

    private async Task<long> CountEventsAsync(params Guid[] ids)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var count = source.CreateCommand($"SELECT count(*) FROM {Tables.State} WHERE id = ANY($1)");
        count.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private async Task<(int TypeId, short Format, short Encoding, byte[] Content, string? TraceParent, Guid? Correlation)> ReadRowAsync(Guid id)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var select = source.CreateCommand(
            $"SELECT type_id, content_format, content_encoding, content, traceparent, correlation_id FROM {Tables.FirstInsert} WHERE id = $1");
        select.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await select.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), $"No row for {id}.");
        return (reader.GetInt32(0), reader.GetInt16(1), reader.GetInt16(2), (byte[])reader[3],
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetGuid(5));
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    internal static async Task<int> CountCommandsAsync(Func<Task> action)
    {
        var commands = 0;
        using var root = new Activity(nameof(CountCommandsAsync)).SetIdFormat(ActivityIdFormat.W3C).Start();
        var trace = root.TraceId;
        // The listener is process-wide, so only this trace's activities count.
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Npgsql",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity => { if (activity.TraceId == trace) Interlocked.Increment(ref commands); },
        };
        ActivitySource.AddActivityListener(listener);
        await action();
        return commands;
    }

    internal sealed class CountingNotifier : IOutboxNotifier
    {
        public bool Throw { get; init; }
        public int Calls { get; private set; }
        public ValueTask WaitAsync(CancellationToken ct) => throw new NotSupportedException();

        public void SignalNewMessages()
        {
            Calls++;
            if (Throw) throw new InvalidOperationException("The notifier failed.");
        }
    }
}
