using System.Collections;
using Npgsql;
using Princz.Messaging;
using Princz.Outbox.Persistence.Npgsql;
using Princz.Outbox.Test.TestUtils;
using Princz.Outbox.Test.TestUtils.PostgreSql;
using Xunit;
using SelectorEvent = Princz.Outbox.Test.TestCases.OutboxWriterPerformanceContractTests.SelectorEvent;

namespace Princz.Outbox.Test.TestCases;

/// <summary>
/// The commands that store one message, schedule one and cancel one are used again: every row is what a new command or the Array
/// statement stores, also after an error and on another connection, and a warm call allocates little.
/// </summary>
public sealed class WriterReuseTests(TestDbInDockerFixture fixture) : TestDbTestBase(fixture)
{
    public sealed record Reminder(int Number, string Text);

    private const string Queue = "schedule-reuse.reminders", Trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private static readonly string Scheduled = TestSchema.In("outbox.scheduled_messages");
    private static readonly DateTimeOffset Due = new(2099, 1, 2, 3, 4, 5, TimeSpan.Zero);

    static WriterReuseTests()
    {
        MessageTypeHelper.Add(9988, typeof(Reminder));
        MessageTypeHelper.Add(9601, typeof(SelectorEvent));
        OutboxQueues.Add(Queue);
    }

    private sealed record Call(object Message, DateTimeOffset DueAt, OutboxPublishOptions? Options, string? Trace, Guid? Correlation)
    {
        internal Guid Id { get; } = Options?.EventId ?? ((SelectorEvent)Message).OutboxMessageId;
    }

    // Each has something that the next one does not, and the other way round: nothing of a message may stay for the next.
    private static Call[] Calls()
    {
        static OutboxPublishOptions Options(string? queue = null, Guid? correlation = null, params KeyValuePair<string, object>[] headers) =>
            new() { EventId = OutboxMessageIds.New(), Queue = queue, CorrelationId = correlation, Headers = headers };
        return
        [
            new(new Reminder(1, new string('a', 3_000)), Due, Options(Queue, Guid.NewGuid(), new("tenant", "north"), new("attempt", 7L)), Trace, null),
            new(new Reminder(2, "b"), Due.AddSeconds(1), Options(), null, null),
            new(new SelectorEvent(OutboxMessageIds.New(), 3), Due.AddSeconds(2), null, Trace, Guid.NewGuid()),
            new(new Reminder(4, ""), Due.AddSeconds(3), Options(headers: new KeyValuePair<string, object>("tenant", "south")), null, null),
            new(new SelectorEvent(OutboxMessageIds.New(), 5), Due.AddSeconds(4), null, null, null),
            new(new Reminder(6, "f"), Due.AddSeconds(5), Options(Queue), Trace, Guid.NewGuid()),
        ];
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task ARecordingThatIsUsedAgain_StoresWhatANewOneStores(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        using var reused = Batch();
        for (var round = 0; round < 4; round++)
        {
            var calls = Calls();
            foreach (var call in calls)
            {
                using var once = Batch();
                Assert.Equal(call.Id, Record(once, call));
                await SendAsync(once);
            }
            var expected = await TakeAsync(calls);

            // Groups of other sizes than in the last round, and a cancel of a message that no row may lose.
            foreach (var group in calls.Chunk(round + 1))
            {
                foreach (var call in group) Record(reused, call);
                var dropped = Record(reused, Calls()[round]);
                reused.CancelScheduled(dropped);
                reused.CancelScheduled(Guid.NewGuid());
                await SendAsync(reused);
                Assert.Equal(0, await CountAsync(dropped));
            }
            Assert.Equal(expected, await TakeAsync(calls));

            // An error of the server keeps the commands, and one of Npgsql takes them away.
            Record(reused, calls[round]);
            reused.CancelScheduled(Guid.NewGuid());
            reused.Execute(round % 2 == 0 ? new NpgsqlBatchCommand("SELECT 1 / 0") : new("SELECT $1") { Parameters = { new NpgsqlParameter() } });
            reused.Keep(OutboxMessageIds.New());
            var error = await Xunit.Record.ExceptionAsync(() => reused.SendAsync(source, default).AsTask());
            Assert.Equal(round % 2 == 0, error is PostgresException);
            reused.Clear();
        }

        async Task SendAsync(NpgsqlRecordedBatch batch)
        {
            batch.Keep(OutboxMessageIds.New());
            await batch.SendAsync(source, default);
            batch.Clear();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task AWriterThatIsUsedAgain_StoresWhatANewOneStores(int maxAutoPrepare)
    {
        await using var source = Source(maxAutoPrepare);
        await using var elsewhere = Source(maxAutoPrepare);
        // Another statement has the first name there, so a command that kept the name of its last connection would run it.
        await using (var other = await elsewhere.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand("SELECT 1", other)) await command.ExecuteNonQueryAsync();
        var reused = Writer();
        for (var round = 0; round < 4; round++)
        {
            var calls = Calls();
            foreach (var call in calls) await InTransactionAsync(source, (c, t) => ScheduleAsync(Writer(), c, t, call));
            var expected = await TakeAsync(calls);

            for (var i = 0; i < calls.Length; i++)
            {
                await InTransactionAsync(i % 2 == 0 ? source : elsewhere, async (connection, transaction) =>
                {
                    await ScheduleAsync(reused, connection, transaction, calls[i]);
                    var dropped = await ScheduleAsync(reused, connection, transaction, Calls()[round]);
                    Assert.True(await reused.CancelScheduledAsync(connection, transaction, dropped, default));
                    Assert.False(await reused.CancelScheduledAsync(connection, transaction, dropped, default));
                });
                if (i == 1) await FailAsync(calls[0]);
            }
            Assert.Equal(expected, await TakeAsync(calls));
        }

        // A mistake in the call, an error of the server, and a call that is cancelled while the statement waits for a lock.
        async Task FailAsync(Call stored)
        {
            await using var connection = await source.OpenConnectionAsync();
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Throws<InvalidOperationException>(() => { _ = reused.ScheduleAsync(connection, transaction, new Version(1, 2), Due, null, default); });
                await Assert.ThrowsAsync<PostgresException>(() => ScheduleAsync(reused, connection, transaction, stored));
            }
            await using var holder = await elsewhere.OpenConnectionAsync();
            await using var held = await holder.BeginTransactionAsync();
            Assert.True(await reused.CancelScheduledAsync(holder, held, stored.Id, default));
            await using var waits = await connection.BeginTransactionAsync();
            using var soon = new CancellationTokenSource(200);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reused.CancelScheduledAsync(connection, waits, stored.Id, soon.Token).AsTask());
        }
    }

    // Without the change: 2,384 B and 456 B. What is left of the first is the copy of the content, the metadata and its message id.
    [Theory]
    [InlineData(false, 300)]
    [InlineData(true, 24)]
    public async Task WarmRecording_AllocatesLittle(bool cancel, int limit)
    {
        using var batch = Batch();
        var message = new Reminder(1, "a");
        var id = Guid.NewGuid();
        await AssertAllocatesLessAsync(limit, () =>
        {
            if (cancel) batch.CancelScheduled(id);
            else batch.Schedule(message, Due, null, null, null);
            batch.Clear();
            return Task.CompletedTask;
        });
    }

    // One row has a statement of its own. Every column is what the Array statement stores, with each column filled and empty.
    [Fact]
    public async Task OneRow_IsStoredAsInAGroup()
    {
        await using var source = Source(0);
        await using var elsewhere = Source(0);
        await using var first = await source.OpenConnectionAsync();
        await using var second = await elsewhere.OpenConnectionAsync();
        var content = "abcdefgh"u8.ToArray();
        using var one = new NpgsqlArrayWriteBuffer(Writer().Sql);
        for (var round = 0; round < 4; round++)
        {
            Action<NpgsqlArrayWriteBuffer>[] rows =
            [
                Row(OutboxContentEncoding.ZstdDictionary, 0, 5, Trace, Guid.NewGuid(), "{\"v\":2,\"headers\":{\"a\":\"\u00e9\"}}"),
                Row(OutboxContentEncoding.None, 5, 0, null, null, null),
                Row(OutboxContentEncoding.None, 5, 3, Trace, null, null),
            ];
            // The time that the database writes is that of the transaction.
            var connection = round % 2 == 0 ? first : second;
            await using var transaction = await connection.BeginTransactionAsync();
            using var group = new NpgsqlArrayWriteBuffer(Writer().Sql);
            foreach (var row in rows) row(group);
            await SendAsync(group);
            var expected = await TakeRowsAsync();
            foreach (var row in rows)
            {
                row(one);
                await SendAsync(one);
                Assert.True(one.TryReset());
            }
            Assert.Equal(expected, await TakeRowsAsync());

            async Task SendAsync(NpgsqlArrayWriteBuffer buffer)
            {
                var command = buffer.Bind(connection, transaction, content, end: false);
                await command.EnsurePreparedAsync(default);
                await command.ExecuteNonQueryAsync();
            }

            async Task<List<string>> TakeRowsAsync()
            {
                var found = new List<string>();
                foreach (var table in new[] { TestLayout.Tables.FirstInsert, TestLayout.Tables.State }.Distinct())
                {
                    await using (var read = new NpgsqlCommand($"SELECT t::text FROM {table} t ORDER BY id", connection, transaction))
                    await using (var reader = await read.ExecuteReaderAsync())
                        while (await reader.ReadAsync()) found.Add(reader.GetString(0));
                }
                await using (var delete = new NpgsqlCommand(TestLayout.Tables.Truncate, connection, transaction)) await delete.ExecuteNonQueryAsync();
                Assert.Equal(rows.Length * new[] { TestLayout.Tables.FirstInsert, TestLayout.Tables.State }.Distinct().Count(), found.Count);
                return found;
            }
        }

        static Action<NpgsqlArrayWriteBuffer> Row(OutboxContentEncoding encoding, int offset, int length, string? trace, Guid? correlation, string? metadata)
        {
            var id = OutboxMessageIds.New();
            return buffer => buffer.Add(id, 9988, offset, length, encoding, OutboxContentFormat.Json, trace, correlation, metadata);
        }
    }

    // Without the change: about 2,800 B, 950 B and 590 B more than what Npgsql takes for a statement with a command that is kept.
    [Theory]
    [InlineData("schedule", 300)]
    [InlineData("cancel", 150)]
    [InlineData("insert", 150)]
    public async Task WarmCallInATransaction_AllocatesLittleMoreThanNpgsql(string call, int limit)
    {
        await using var source = Source(20);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var writer = Writer();
        var message = new Reminder(1, "a");
        var id = Guid.NewGuid();
        await using var kept = new NpgsqlCommand($"DELETE FROM {Scheduled} WHERE id = $1", connection, transaction);
        kept.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await AssertAllocatesLessAsync(limit, async () =>
        {
            if (call == "cancel") await writer.CancelScheduledAsync(connection, transaction, id, default);
            else if (call == "insert") await writer.InsertOneAsync(connection, transaction, null, message, null, null, default);
            else await writer.ScheduleAsync(connection, transaction, message, Due, null, default);
        }, async () => await kept.ExecuteNonQueryAsync());
    }

    // The context watches the statement for an error. Without the change that took 136 B.
    [Fact]
    public async Task WarmCancelOfAHandler_AllocatesNoMoreThanTheWriter()
    {
        await using var source = Source(20);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var writer = Writer();
        var id = Guid.NewGuid();
        var context = new TransactionContext(writer, [], null);
        context.Open(id, connection, transaction);
        await AssertAllocatesLessAsync(48, async () => await context.CancelScheduledAsync(id),
            async () => await writer.CancelScheduledAsync(connection, transaction, id, default));
    }

    // Without the change a move of 500 took 8,840 B.
    [Fact]
    public async Task AMove_UsesTheListOfItsIdsAgain_WithExactlyItsNumberInOrder()
    {
        await using var source = Source(0);
        await using var connection = source.CreateConnection();
        using var store = new NpgsqlPooledOutboxStore(source) { Schema = TestSchema.Current, Layout = TestLayout.Current };
        var mover = new OutboxScheduleMover(store);
        var before = new HashSet<Guid>();
        foreach (var limit in new[] { OutboxScheduleMover.Cap, 60, 100, 1 })
        {
            using var move = mover.CreateMove(connection, null!, limit);
            var ids = ((IEnumerable)move.Parameters[1].Value!).Cast<Guid>().ToArray();
            Assert.Equal(limit, ids.Length);
            Assert.Equal(ids.Order(), ids);
            Assert.All(ids, id => Assert.True(before.Add(id)));
        }
        await AssertAllocatesLessAsync(1_500, () =>
        {
            mover.CreateMove(connection, null!, OutboxScheduleMover.Cap).Dispose();
            return Task.CompletedTask;
        });
    }

    private static async Task AssertAllocatesLessAsync(int limit, Func<Task> call, Func<Task>? without = null)
    {
        // The highest of three, because one round in which the other call is still cold would let every difference pass.
        var allocated = await WarmAllocation.MeasureAsync(async () =>
        {
            var highest = double.MinValue;
            for (var i = 0; i < 3; i++) highest = Math.Max(highest, await MeasureAsync(call) - (without is null ? 0 : await MeasureAsync(without)));
            return highest;
        }, limit);
        Assert.True(allocated < limit, $"A warm call allocated {allocated:F0} B, and the limit is {limit} B.");
    }

    // The median, because a single sample of a call that waits for the server can be hundreds of bytes too low or too high.
    private static async Task<double> MeasureAsync(Func<Task> call)
    {
        const int Calls = 100;
        for (var i = 0; i < Calls; i++) await call();
        var samples = new double[7];
        for (var sample = 0; sample < samples.Length; sample++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < Calls; i++) await call();
            samples[sample] = (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)Calls;
        }
        Array.Sort(samples);
        return samples[samples.Length / 2];
    }

    private static NpgsqlOutboxWriter Writer() =>
        new(NpgsqlOutboxWriterTests.Serializer, TimeProvider.System, layout: TestLayout.Current, schema: TestSchema.Current);

    private static NpgsqlRecordedBatch Batch() => new(Writer(), 7_902);

    private static Guid Record(NpgsqlRecordedBatch batch, Call call) =>
        batch.Schedule(call.Message, call.DueAt, call.Options, call.Trace, call.Correlation);

    private static async Task<Guid> ScheduleAsync(NpgsqlOutboxWriter writer, NpgsqlConnection connection, NpgsqlTransaction transaction, Call call) =>
        await writer.ScheduleAsync(connection, transaction, call.Message, call.DueAt, call.Options, call.Trace, call.Correlation, default);

    private static async Task InTransactionAsync(NpgsqlDataSource source, Func<NpgsqlConnection, NpgsqlTransaction, Task> work)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await work(connection, transaction);
        await transaction.CommitAsync();
    }

    private NpgsqlDataSource Source(int maxAutoPrepare) => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(TestDbContextFactory.ConnectionString)
    {
        IncludeFailedBatchedCommand = true, MaxAutoPrepare = maxAutoPrepare, AutoPrepareMinUsages = 1,
    }.ConnectionString);

    /// <summary>Every column of the rows, which it deletes.</summary>
    private async Task<List<string>> TakeAsync(Call[] calls)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand($"WITH taken AS (DELETE FROM {Scheduled} s WHERE id = ANY($1) RETURNING s.due_at, s::text AS row) SELECT row FROM taken ORDER BY due_at");
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. calls.Select(static call => call.Id)] });
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        Assert.Equal(calls.Length, rows.Count);
        return rows;
    }

    private async Task<long> CountAsync(Guid id)
    {
        await using var source = NpgsqlDataSource.Create(TestDbContextFactory.ConnectionString);
        await using var command = source.CreateCommand($"SELECT count(*) FROM {Scheduled} WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
